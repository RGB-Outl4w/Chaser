//! The Radeon descriptor change leaves NVIDIA translations and VSH1 intact.
//! Pin only the complete BLAKE3 build identities that have the same meaning.
//! Entries still include the converter, program, rules, effects and diagnostics.
//! Never try an older cache path after a miss.
//!
//! Each row is the final digest in super::build before this lookup, then the
//! digest at 8276092, with the same source line endings and heap size. Both use
//! NVIDIA, wave32, default switches, float bits and passes, and the title slot
//! limit for that heap. The next translator or encoding change misses these
//! keys automatically. Remove this module then instead of updating the rows.

use blake3::Hash;

const BUILDS: &[(&str, &str)] = &[
    // CRLF, 1,000,000 views
    (
        "bed50b990c29accf07ef18a6b66bc5387e5bfc876d548f8b04f6696ca2ff5e46",
        "3a72763b0c1224a736992579ec021f2a0748c2f38bd369d7c7398d5df5f0a664",
    ),
    // CRLF, 2,097,152 views
    (
        "1d858ff3df16683634aaa272914edb373a816b48c8e7ea2b759dd7e81bffe38a",
        "2371fb7677b223932dd393c0f2b34dad0c63a23c1de8a67c0871cfb600e196c2",
    ),
    // LF, 1,000,000 views
    (
        "a90fcbdc9924d030479a9e043394df0ba8bf95db1442d7c9cf78d91261f3ba47",
        "ed4d2bb47121050176de226c4ec92fd47201f207d3d41a7a737be2ff9625473f",
    ),
    // LF, 2,097,152 views
    (
        "9fc27f6d258d15f86291dae63bdec8bf9c7314b6c2704bd2d1b11bdb0c904b49",
        "2287fc181121ffe4153f44f6c225f78cf732b201cbaf67b87e009c32e4192063",
    ),
];

pub(super) fn equivalent(current: Hash, nvidia: bool) -> Hash {
    if !nvidia {
        return current;
    }
    let raw = current.to_hex();
    BUILDS
        .iter()
        .find(|(source, _)| *source == raw.as_str())
        .and_then(|(_, compatible)| Hash::from_hex(compatible).ok())
        .unwrap_or(current)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_exact_nvidia_builds_keep_their_keys() {
        let mut keys = std::collections::HashSet::new();
        for &(source, compatible) in BUILDS {
            let new = Hash::from_hex(source).unwrap();
            let old = Hash::from_hex(compatible).unwrap();
            assert!(keys.insert(new) && keys.insert(old));
            assert_eq!(equivalent(new, true), old);
            assert_eq!(equivalent(new, false), new);
            assert_eq!(equivalent(old, true), old);
            let mut changed = *new.as_bytes();
            changed[31] ^= 1;
            let changed = Hash::from_bytes(changed);
            assert_eq!(equivalent(changed, true), changed);
        }
    }
}
