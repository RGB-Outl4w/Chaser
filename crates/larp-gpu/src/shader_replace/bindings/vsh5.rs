//! Wire-format probe for the four compute replacements. Never writes a cache entry.
//! The VSH1 common fields are opaque here, not a way to promote old bytecode.
use super::{PACK, Plan};

struct Reader<'a>(&'a [u8]);
impl<'a> Reader<'a> {
    fn take(&mut self, n: usize) -> Option<&'a [u8]> {
        let (head, rest) = self.0.split_at_checked(n)?;
        self.0 = rest;
        Some(head)
    }
    fn word(&mut self) -> Option<u32> {
        Some(u32::from_le_bytes(self.take(4)?.try_into().ok()?))
    }
    fn list(&mut self, stride: usize) -> Option<&'a [u8]> {
        let size = (self.word()? as usize).checked_mul(stride)?;
        self.take(size)
    }
    fn common(&mut self) -> Option<&'a [u8]> {
        let start = self.0;
        if self.word()? != 7 {
            return None;
        } // HwStage::Cs
        let dxil = self.list(1)?;
        if !dxil.starts_with(b"DXBC") {
            return None;
        }
        // User data, samplers, static samplers, three root slot lists,
        // indexed views and half views, in shader_cache::encode order.
        for stride in [16, 16, 40, 1, 1, 1, 20, 8] {
            self.list(stride)?;
        }
        self.take(12)?; // half accesses and two LDS counters
        self.list(16)?; // constant reads
        self.list(8)?; // slot views
        Some(&start[..start.len() - self.0.len()])
    }
    fn rows<const N: usize>(&mut self) -> Option<Vec<[u32; N]>> {
        let count = self.word()?;
        if count > 64 {
            return None;
        }
        let mut rows = Vec::new();
        for _ in 0..count {
            let mut row = [0; N];
            for v in &mut row {
                *v = self.word()?;
            }
            rows.push(row);
        }
        Some(rows)
    }
}

fn legacy(bytes: &[u8]) -> Option<&[u8]> {
    let mut r = Reader(bytes.strip_prefix(b"VSH1")?);
    let common = r.common()?;
    r.0.is_empty().then_some(common)
}

// Same variant identifiers and converter version as upstream. Fixture inputs
// are intentionally independent of the installed translator and guest cache.
fn key(promoted: bool, input: &[u8]) -> blake3::Hash {
    let variant = if promoted {
        "shader.dxil"
    } else {
        "shader-replace-base.dxil"
    };
    let mut h = blake3::Hasher::new();
    h.update(variant.as_bytes())
        .update(&[0])
        .update(&2u32.to_le_bytes())
        .update(input)
        .finalize()
}
fn digest(key: blake3::Hash, body: &[u8]) -> blake3::Hash {
    blake3::Hasher::new()
        .update(key.as_bytes())
        .update(body)
        .finalize()
}
fn encode(key: blake3::Hash, common: &[u8], plan: &Plan) -> Vec<u8> {
    fn rows<const N: usize>(out: &mut Vec<u8>, values: &[[u32; N]]) {
        out.extend((values.len() as u32).to_le_bytes());
        for word in values.iter().flatten() {
            out.extend(word.to_le_bytes());
        }
    }
    let mut body = b"VSH5".to_vec();
    body.extend(common);
    rows(&mut body, &plan.cbvs);
    rows(&mut body, &plan.srvs);
    rows(&mut body, &plan.tables);
    body.extend([0; 8]); // no bundle or promoted sampler runs
    rows(&mut body, &plan.uavs);
    body.extend([0; 8]); // no packed shifts or raw UAV shifts
    body.extend_from_slice(digest(key, &body).as_bytes());
    body
}
fn decode<'a>(key: blake3::Hash, bytes: &'a [u8], expected: &Plan) -> Option<&'a [u8]> {
    let (body, check) = bytes.split_last_chunk::<32>()?;
    let mut r = Reader(body.strip_prefix(b"VSH5")?);
    if digest(key, body).as_bytes() != check {
        return None;
    }
    let common = r.common()?;
    let cbvs = r.rows()?;
    let srvs = r.rows()?;
    let tables = r.rows()?;
    if r.take(8)? != [0; 8] {
        return None;
    }
    let uavs = r.rows()?;
    if r.take(8)? != [0; 8] || !r.0.is_empty() {
        return None;
    }
    let plan = Plan {
        cbvs,
        srvs,
        tables,
        uavs,
    };
    (&plan == expected).then_some(common)
}

pub(super) fn exercise(dxil: &[u8], plan: &Plan) {
    // Structural fixture, with no executable sampler or guest binding data.
    let mut prefix = 7u32.to_le_bytes().to_vec();
    prefix.extend((dxil.len() as u32).to_le_bytes());
    prefix.extend(dxil);
    prefix.extend([0; 13 * 4]);
    let k = key(true, b"chaser 10c4");
    let bytes = encode(k, &prefix, plan);
    assert_eq!(decode(k, &bytes, plan), Some(prefix.as_slice()));
    assert!(legacy(&bytes).is_none());
    assert!(decode(key(false, b"chaser 10c4"), &bytes, plan).is_none());
    assert!(decode(k, &bytes, &Plan::default()).is_none());
    for pos in [0, 12, bytes.len() - 33, bytes.len() - 1] {
        let mut corrupt = bytes.clone();
        corrupt[pos] ^= 1;
        assert!(decode(k, &corrupt, plan).is_none());
    }
    // A valid digest alone cannot authorize an invalid length or extra fields.
    let mut invalid = prefix;
    invalid[8 + dxil.len()..][..4].copy_from_slice(&u32::MAX.to_le_bytes());
    assert!(decode(k, &encode(k, &invalid, plan), plan).is_none());
}

#[test]
fn vsh5_checks_variant_digest_and_layout() {
    for c in PACK {
        exercise(b"DXBC", &c.checked(c.text).unwrap());
    }
}

#[test]
#[ignore = "reads an existing isolated 063 VSH1 entry"]
fn vsh1_compute_stays_separate() {
    let base = std::path::PathBuf::from(std::env::var_os("LOCALAPPDATA").unwrap())
        .join("Chaser/test-063/cache/shaders");
    let key = key(false, b"chaser 10c4");
    for bucket in std::fs::read_dir(base).unwrap().flatten() {
        if !bucket.file_type().unwrap().is_dir() {
            continue;
        }
        for entry in std::fs::read_dir(bucket.path()).unwrap().flatten() {
            let bytes = std::fs::read(entry.path()).unwrap();
            if !bytes.starts_with(b"VSH1\x07\0\0\0") {
                continue;
            }
            let common = legacy(&bytes).expect("existing VSH1 compute payload");
            let empty = Plan::default();
            assert!(decode(key, &bytes, &empty).is_none());
            let v5 = encode(key, common, &empty);
            assert_eq!(decode(key, &v5, &empty), Some(common));
            assert!(legacy(&v5).is_none());
            assert_eq!(std::fs::read(entry.path()).unwrap(), bytes);
            eprintln!(
                "{} byte VSH1 compute entry unchanged, {} byte in-memory VSH5",
                bytes.len(),
                v5.len()
            );
            return;
        }
    }
    panic!("no VSH1 compute entry in test-063");
}
