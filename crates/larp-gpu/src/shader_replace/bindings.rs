//! Phase 10C.4 compatibility gate. An isolated compute PSO may borrow a
//! completed ordinary bind. Its interface is never stored in VSH1.
//! Register conventions and NVIDIA guard adapted from skuza-oss/vodka
//! 18b1fcf3b8c035ccab46975557cbe4fde0d71f6b (GPL-3.0-or-later).
use super::{Binding, File, load};
use std::path::Path;

mod compute;
#[cfg(test)]
mod hardware;
pub(crate) use compute::Companion;
#[cfg(test)]
mod vsh5;

const SUFFIXES: [&str; 4] = ["cbvs", "srvs", "tsrvs", "tuavs"];
const SUN: [&str; 2] = ["2f03a2df10503cef", "9991e29feaa26e3e"];
const USER_WORDS: u32 = 8;
const ROOT_LIMIT: u32 = 64;

struct Contract {
    hash: &'static str,
    samplers: u32,
    text: [&'static str; 4],
}

macro_rules! contract {
    ($hash:literal, $samplers:literal) => {
        Contract {
            hash: $hash,
            samplers: $samplers,
            text: [
                include_str!(concat!(
                    "../../../../shaders/chaser-bindings/",
                    $hash,
                    ".compute.cbvs"
                )),
                include_str!(concat!(
                    "../../../../shaders/chaser-bindings/",
                    $hash,
                    ".compute.srvs"
                )),
                include_str!(concat!(
                    "../../../../shaders/chaser-bindings/",
                    $hash,
                    ".compute.tsrvs"
                )),
                include_str!(concat!(
                    "../../../../shaders/chaser-bindings/",
                    $hash,
                    ".compute.tuavs"
                )),
            ],
        }
    };
}

const PACK: [Contract; 4] = [
    contract!("2dc364df5d3278b8", 2),
    contract!("34fb51b8a0312e82", 2),
    contract!("940c2635dc1312f4", 2),
    contract!("f0c91b4d2578f5bf", 1),
];

// Apply the guard before selecting a translation, a cache variant or a PSO.
fn eligible(enabled: bool, nvidia: bool, stage: &str, hash: &str) -> bool {
    enabled && !(nvidia && stage == "compute" && SUN.contains(&hash))
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub(crate) struct Plan {
    // All four programs use ud[1].w for 2-bit raw view alignment fields.
    pub(crate) cbvs: Vec<[u32; 3]>,
    pub(crate) srvs: Vec<[u32; 4]>,
    pub(crate) tables: Vec<[u32; 4]>,
    pub(crate) uavs: Vec<[u32; 4]>,
}

pub(crate) fn probe_plans() -> Result<[(&'static str, Plan); 4], String> {
    let [a, b, c, d] = PACK.map(|c| {
        if !eligible(true, true, "compute", c.hash) {
            return Err("guarded compute shader in probe".to_owned());
        }
        Ok((c.hash, Plan::parse(c.text)?))
    });
    Ok([a?, b?, c?, d?])
}

impl Plan {
    fn parse(text: [&str; 4]) -> Result<Self, String> {
        let mut plan = Plan::default();
        let mut shift = false;
        for (i, body) in text.into_iter().enumerate() {
            for (line_no, line) in body.lines().enumerate() {
                let row = line
                    .split('#')
                    .next()
                    .unwrap()
                    .split_whitespace()
                    .collect::<Vec<_>>();
                let bad = || {
                    format!(
                        "invalid {} declaration on line {}",
                        SUFFIXES[i],
                        line_no + 1
                    )
                };
                match (i, row.as_slice()) {
                    (_, []) => continue,
                    (1, ["shift", "7"]) if !shift => {
                        shift = true;
                        continue;
                    }
                    (0, [_, _, _]) | (1..=3, [_, _, _, _]) => (),
                    _ => return Err(bad()),
                }
                let number = |j: usize| row[j].parse::<u32>().map_err(|_| bad());
                let (reg, slot, entry) = (number(0)?, number(1)?, number(2)?);
                if slot > 1 || entry > 255 {
                    return Err(bad());
                }
                match i {
                    0 if reg == 128 + plan.cbvs.len() as u32 && reg < 142 => {
                        plan.cbvs.push([reg, slot, entry])
                    }
                    1 if reg == 128 + plan.srvs.len() as u32 && reg < 144 => {
                        let bytes = number(3)?;
                        if bytes == 0 || bytes > 65536 || !bytes.is_multiple_of(4) {
                            return Err(bad());
                        }
                        plan.srvs.push([reg, slot, entry, bytes]);
                    }
                    2 if reg == plan.tables.len() as u32 => {
                        let shape = match row[3] {
                            "tex2d" => 2,
                            "buf" => 10,
                            "raw" if reg + (plan.srvs.len() as u32) < 16 => 11,
                            _ => return Err(bad()),
                        };
                        plan.tables.push([reg, slot, entry, shape]);
                    }
                    3 if reg == plan.uavs.len() as u32 && row[3] == "tex2d" => {
                        plan.uavs.push([reg, slot, entry, 2])
                    }
                    _ => return Err(bad()),
                }
                if plan.cost() > ROOT_LIMIT {
                    return Err("root signature exceeds 64 DWORDs".into());
                }
            }
        }
        if !shift
            || plan.cbvs.is_empty()
            || plan.srvs.is_empty()
            || plan.tables.is_empty()
            || plan.uavs.is_empty()
        {
            return Err("incomplete promoted compute interface".into());
        }
        Ok(plan)
    }

    fn cost(&self) -> u32 {
        USER_WORDS
            + 2 * (self.cbvs.len() + self.srvs.len()) as u32
            + (self.tables.len() + self.uavs.len()) as u32
    }

    // The title uses words 4 and 5 for tables and may also use word 6 for
    // group base or a root constant. Only word 7 is available for these views.
    pub(crate) fn pack_shifts(
        &self,
        user: &mut [u32; 8],
        bias: impl Fn(u32, u32) -> Option<u32>,
    ) -> Option<()> {
        let mut word = 0;
        let mut insert = |index, slot, entry| {
            let bytes = bias(slot, entry)?;
            if !matches!(bytes, 0 | 4 | 8 | 12) {
                return None;
            }
            word |= (bytes >> 2) << (index * 2);
            Some(())
        };
        for &[reg, slot, entry, _] in &self.srvs {
            insert(reg - 128, slot, entry)?;
        }
        for &[reg, slot, entry, shape] in &self.tables {
            if shape == 11 {
                insert(15 - reg, slot, entry)?;
            }
        }
        user[7] = word;
        Some(())
    }

    // Compare in both directions. A stale sidecar on an older DXIL must not
    // cause a new table access, even if all the older registers still exist.
    fn validate(&self, bindings: &[Binding], samplers: u32) -> Result<(), String> {
        let mut expected = vec![(2, 0, 0, 13)];
        expected.extend((0..samplers).map(|s| (1, 0, s, 14)));
        expected.extend(self.cbvs.iter().map(|b| (2, 1, b[0], 13)));
        expected.extend(self.srvs.iter().map(|t| (4, 1, t[0], 11)));
        expected.extend(
            self.tables
                .iter()
                .map(|t| (if t[3] == 11 { 4 } else { 3 }, 2, t[0], t[3])),
        );
        expected.extend(self.uavs.iter().map(|u| (6, 2, u[0], u[3])));
        let mut actual = Vec::new();
        for b in bindings {
            if b.lower > b.upper || b.upper >= 256 {
                return Err("invalid PSV register span".into());
            }
            actual.extend((b.lower..=b.upper).map(|r| (b.kind, b.space, r, b.shape)));
        }
        actual.sort_unstable();
        expected.sort_unstable();
        if actual != expected {
            return Err("promoted declarations disagree with DXIL PSV bindings".into());
        }
        Ok(())
    }
}

impl Contract {
    #[cfg(test)]
    fn select(
        &self,
        enabled: bool,
        nvidia: bool,
        dir: &Path,
        original: &File,
    ) -> (Vec<u8>, Option<Plan>) {
        if eligible(enabled, nvidia, "compute", self.hash) {
            if let Ok((file, plan)) = self.load(dir) {
                return (file.bytes, Some(plan));
            }
        }
        (original.bytes.clone(), None)
    }
    fn checked(&self, text: [&str; 4]) -> Result<Plan, String> {
        let p = Plan::parse(text)?;
        // PSV identifies registers but cannot tell us their guest slot, entry
        // or required byte extent. Compare those with the pinned contract too.
        if p != Plan::parse(self.text)? {
            return Err("wrong table mapping for bundled shader".into());
        }
        Ok(p)
    }

    fn load(&self, dir: &Path) -> Result<(File, Plan), String> {
        let stem = dir.join(format!("{}.compute.dxil", self.hash));
        let mut text = Vec::new();
        for ext in SUFFIXES {
            let path = stem.with_extension(ext);
            let bytes =
                std::fs::read_to_string(&path).map_err(|e| format!("{}: {e}", path.display()))?;
            text.push(bytes);
        }
        let p = self.checked(std::array::from_fn(|i| text[i].as_str()))?;
        let (_, file) = load(&stem)?;
        p.validate(&file.bindings, self.samplers)?;
        Ok((file, p))
    }
}

#[test]
fn raw_alignment_round_trips_without_overwriting_guest_words() {
    for c in PACK {
        let plan = c.checked(c.text).unwrap();
        let initial = [1, 2, 3, 4, 0xabcd, 0x1234, 17, u32::MAX];
        let mut user = initial;
        for offset in 0..4 {
            let bias = |slot: u32, entry: u32| Some(((slot + entry + offset) % 4) * 4);
            plan.pack_shifts(&mut user, bias).unwrap();
            assert_eq!(user[..7], initial[..7]);
            // Decode using each HLSL accessor's bit order.
            for &[reg, slot, entry, _] in &plan.srvs {
                assert_eq!(
                    ((user[7] >> (2 * (reg - 128))) & 3) * 4,
                    bias(slot, entry).unwrap()
                );
            }
            for &[reg, slot, entry, shape] in &plan.tables {
                if shape == 11 {
                    assert_eq!(
                        ((user[7] >> (30 - 2 * reg)) & 3) * 4,
                        bias(slot, entry).unwrap()
                    );
                }
            }
        }
        for invalid in [None, Some(2), Some(16)] {
            let before = user;
            assert!(plan.pack_shifts(&mut user, |_, _| invalid).is_none());
            assert_eq!(user, before);
        }
    }
}

#[test]
fn guarded_abi_is_chosen_before_lookup() {
    for hash in SUN {
        assert!(!eligible(true, true, "compute", hash));
        assert!(eligible(true, false, "compute", hash));
        assert!(eligible(true, true, "pixel", hash));
    }
    for c in PACK {
        assert!(eligible(true, true, "compute", c.hash));
        assert!(!eligible(false, true, "compute", c.hash));
    }
}

#[test]
fn check_all_four_contracts_and_missing_fields() {
    for (c, cost) in PACK.iter().zip([46, 53, 52, 51]) {
        assert_eq!(c.checked(c.text).unwrap().cost(), cost);
        for i in 0..4 {
            let mut bad = c.text;
            bad[i] = "";
            assert!(c.checked(bad).is_err());
        }
    }
}

#[test]
fn reject_aliases_overflows_and_wrong_guest_mapping() {
    let c = &PACK[0];
    for (i, from, to) in [
        (0, "128 1 18", "128 1 19"),
        (1, "shift 7", "shift 6"),
        (1, " 96", " 95"),
        (2, "tex2d", "buf"),
        (3, "tex2d", "raw"),
    ] {
        let mut bad = c.text;
        let change = bad[i].replacen(from, to, 1);
        assert_ne!(change, bad[i]);
        bad[i] = &change;
        assert!(c.checked(bad).is_err());
    }
    let too_many = (0..60)
        .map(|r| format!("{r} 0 {r} tex2d\n"))
        .collect::<String>();
    let mut bad = c.text;
    bad[3] = &too_many;
    assert!(Plan::parse(bad).unwrap_err().contains("64 DWORDs"));
    let overlap = (0..=12)
        .map(|r| format!("{r} 0 {r} raw\n"))
        .collect::<String>();
    bad = c.text;
    bad[2] = &overlap;
    assert!(Plan::parse(bad).is_err());
}
