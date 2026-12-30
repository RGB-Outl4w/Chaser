//! The keyboard child of a live icon selects among the labels that real
//! input routing can produce for it. No change to either controller look.
use super::{
    Abc, Glyph, ICON_CLASS, ICONS, LOOK_MARKERS, Movie, PadControl, Refusal, Style, draw_caps,
    font::Fonts, gfx, icon_class, icon_number, key_label, live_classes,
};
use std::sync::{
    OnceLock,
    atomic::{AtomicU8, Ordering::Relaxed},
};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum Mode {
    Menu,
    Map,
    Foot,
    Drive,
    Handbrake,
    Cinematic,
    Aircraft,
    Aiming,
    Idle,
}

static MODE: AtomicU8 = AtomicU8::new(Mode::Menu as u8);
static KEYS: OnceLock<Keys> = OnceLock::new();
const PROBE: &[u8] = b"chaser_keys.Current_";

pub(super) fn inline(bytes: &[u8], exported: &[super::Exported]) -> Option<Vec<u8>> {
    let keys = KEYS.get()?;
    let movie = Movie::parse(bytes)?;
    let classes = movie.classes()?;
    let numbers = exported
        .iter()
        .find(|e| e.style == Some(Style::KeyCaps))?
        .numbers;
    let mut children = Vec::new();
    // Text fields can instantiate exported sprites by ID without ever asking
    // for the icon class. Use the same live selector for those placements.
    // Its children use independent sprite copies, never the parent.
    for &(number, _) in ICONS {
        if numbers & (1 << number) == 0 || keys.icons[number as usize].variants.is_empty() {
            continue;
        }
        let name = icon_class(b"platform_xbsx", number);
        if let Some(&(sprite, _)) = classes.iter().find(|(_, class)| *class == name) {
            children.push((sprite, icon_class(super::LIVE_PLATFORM, number)));
        }
    }
    if children.is_empty() {
        return None;
    }
    let result = movie.with_sprite_children(&children);
    tracing::info!(
        count = children.len(),
        linked = result.is_some(),
        "Chaser inline keyboard icons"
    );
    result
}

/// Key lists are prepared only at startup. The UI thread reads one byte
/// per probe. Each distinct label is drawn only once per icon.
#[derive(Default)]
struct Icon {
    variants: Vec<Vec<&'static str>>,
    indices: [u8; 9],
}

pub struct Keys {
    icons: [Icon; 64],
}

impl Keys {
    pub fn new(mut labels: impl FnMut(Mode, PadControl) -> Option<&'static str>) -> Self {
        let mut keys = Self {
            icons: std::array::from_fn(|_| Icon::default()),
        };
        for &(number, buttons) in ICONS {
            let icon = &mut keys.icons[number as usize];
            let base = super::input_labels(buttons);
            for mode in [
                Mode::Menu,
                Mode::Map,
                Mode::Foot,
                Mode::Drive,
                Mode::Handbrake,
                Mode::Cinematic,
                Mode::Aircraft,
                Mode::Aiming,
                Mode::Idle,
            ] {
                let Some(row) = buttons
                    .iter()
                    .copied()
                    .map(|b| labels(mode, b))
                    .collect::<Option<Vec<_>>>()
                else {
                    continue;
                };
                if base.as_ref() == Some(&row) {
                    continue;
                }
                let pos = icon
                    .variants
                    .iter()
                    .position(|v| v == &row)
                    .unwrap_or_else(|| {
                        icon.variants.push(row);
                        icon.variants.len() - 1
                    });
                icon.indices[mode as usize] = pos as u8 + 1;
            }
        }
        keys
    }
}

pub fn install(keys: Keys) {
    let _ = KEYS.set(keys);
}

fn trace_enabled() -> bool {
    static TRACE: OnceLock<bool> = OnceLock::new();
    *TRACE.get_or_init(|| std::env::var("CHASER_PROMPT_TRACE").as_deref() == Ok("1"))
}

pub fn select(mode: Mode) {
    if MODE.load(Relaxed) != mode as u8 {
        MODE.store(mode as u8, Relaxed);
        if trace_enabled() {
            tracing::info!(?mode, "Chaser keyboard context");
        }
    }
}

pub fn label(key: u8) -> Option<&'static str> {
    match key {
        13 => Some("Enter"),
        14 => Some("MW↑"),
        15 => Some("MW↓"),
        _ => key_label(key),
    }
}

// A three-way selector holds the ordinary key cap and two alternatives.
// Only icons with more than two alternatives need a second level.
fn selector(index: usize, level: usize) -> usize {
    let n = index.saturating_sub(2 * level);
    if n <= 2 { n } else { 0 }
}

pub(super) fn redirect(name: &[u8]) -> Option<&'static [u8]> {
    let suffix = name.strip_prefix(PROBE)?;
    let (level, rest) = suffix.split_first()?;
    if !level.is_ascii_digit() || rest.first() != Some(&b'_') {
        return None;
    }
    let number = icon_number(rest)? as usize;
    let icon = KEYS.get()?.icons.get(number)?;
    let mode = MODE.load(Relaxed);
    let index = icon.indices[mode as usize] as usize;
    static LAST: [AtomicU8; 64] = [const { AtomicU8::new(u8::MAX) }; 64];
    if *level == b'0'
        && trace_enabled()
        && LAST[number].load(Relaxed) != mode
        && LAST[number].swap(mode, Relaxed) != mode
    {
        let cap = index.checked_sub(1).and_then(|i| icon.variants.get(i));
        tracing::info!(number, mode, index, ?cap, "Chaser live keyboard icon");
    }
    Some(LOOK_MARKERS[selector(index, (level - b'0') as usize)])
}

fn draw(
    original: &[u8],
    keys: &Keys,
    glyph: &dyn Fn(char) -> Option<Glyph>,
) -> Vec<(usize, Vec<u8>, u64)> {
    let count = keys
        .icons
        .iter()
        .map(|icon| icon.variants.len())
        .max()
        .unwrap_or(0);
    (0..count)
        .filter_map(|i| {
            let (bytes, mask) = draw_caps(original, glyph, |_, number| {
                keys.icons.get(number as usize)?.variants.get(i).cloned()
            })
            .ok()?;
            Some((i, bytes, mask))
        })
        .collect()
}

pub(super) fn extra_movies(looks: &[(Option<Style>, &[u8])]) -> Vec<(usize, Vec<u8>, u64)> {
    let Some(keys) = KEYS.get() else {
        return vec![];
    };
    if !looks.iter().any(|(s, _)| *s == Some(Style::KeyCaps)) {
        return vec![];
    }
    let Some(&(_, original)) = looks.iter().find(|(s, _)| s.is_none()) else {
        return vec![];
    };
    let fonts = Fonts::open();
    draw(original, keys, &|ch| fonts.glyph(ch))
}

pub(super) fn parse_movies(extra: &[(usize, Vec<u8>, u64)]) -> Vec<(usize, Movie<'_>, u64)> {
    extra
        .iter()
        .filter_map(|(i, bytes, mask)| Some((*i, Movie::parse(bytes)?, *mask)))
        .collect()
}

fn extra_class(index: usize, number: u32) -> Vec<u8> {
    icon_class(format!("chaser_extra{index}").as_bytes(), number)
}

pub(super) fn add_copies<'m, 'a>(
    movies: &'m [(usize, Movie<'a>, u64)],
    copies: &mut Vec<gfx::SpriteCopy<'m, 'a>>,
) -> Result<Vec<u64>, Refusal> {
    let mut variants = Vec::new();
    for &(i, ref movie, mask) in movies {
        variants.resize(i + 1, 0);
        for (sprite, name) in movie.classes().ok_or(Refusal::Unreadable)? {
            if !name.starts_with(ICON_CLASS) {
                continue;
            }
            let Some(number) = icon_number(name).filter(|n| *n < 64) else {
                continue;
            };
            let bit = 1u64 << number;
            if mask & bit == 0 || variants[i] & bit != 0 {
                continue;
            }
            copies.push(gfx::SpriteCopy {
                from: movie,
                sprite,
                class: extra_class(i, number),
            });
            variants[i] |= bit;
        }
    }
    Ok(variants)
}

type Classes = Vec<(u32, [Vec<u8>; 3])>;

pub(super) fn wrap_keys(
    abc: &mut Abc,
    mut live: Classes,
    markers: &[u32],
    variants: &[u64],
) -> Option<Classes> {
    for (number, classes) in &mut live {
        let bit = 1u64 << *number;
        let Some(last) = variants.iter().rposition(|mask| mask & bit != 0) else {
            continue;
        };
        let ordinary = classes[1].clone();
        for level in (0..=last / 2).rev() {
            let child = |i: usize| {
                if variants.get(i).is_some_and(|mask| mask & bit != 0) {
                    extra_class(i, *number)
                } else {
                    ordinary.clone()
                }
            };
            let keys = [classes[1].clone(), child(level * 2), child(level * 2 + 1)];
            let base = format!("chaser_keys.Base{level}_{number}");
            let probe = format!("chaser_keys.Current_{level}_{number}");
            let platform = format!("chaser_layer{level}");
            live_classes(
                abc,
                &[(*number, keys)],
                markers,
                base.as_bytes(),
                probe.as_bytes(),
                platform.as_bytes(),
            )?;
            classes[1] = icon_class(platform.as_bytes(), *number);
        }
    }
    Some(live)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::prompts::fixtures::{icon_movie, known_icons};

    #[test]
    fn deep_selector_reaches_only_the_requested_variant() {
        for index in 0..=9 {
            let chosen = (0..5)
                .find_map(|level| {
                    let slot = selector(index, level);
                    (slot != 0).then_some(2 * level + slot)
                })
                .unwrap_or(0);
            assert_eq!(chosen, index);
        }
    }

    #[test]
    fn missing_glyph_cannot_create_a_wrong_alternate() {
        let movie = icon_movie(&known_icons());
        let keys = Keys::new(|_, c| (c == PadControl::A).then_some("Enter"));
        assert!(draw(&movie, &keys, &|_| None).is_empty());
    }

    #[test]
    fn only_the_keyboard_child_changes_and_equal_labels_share_a_slot() {
        let keys = Keys::new(|mode, c| {
            (c == PadControl::A).then_some(match mode {
                Mode::Menu | Mode::Idle => "Enter",
                Mode::Drive => "P",
                _ => "N",
            })
        });
        let a = &keys.icons[30];
        assert_eq!(
            a.indices[Mode::Menu as usize],
            a.indices[Mode::Idle as usize]
        );
        assert_eq!(a.variants.len(), 3);
        let normal = [b"xbox.A".to_vec(), b"keys.A".to_vec(), b"ps.A".to_vec()];
        let mut abc = Abc::new();
        let markers = crate::prompts::live_markers(&mut abc).unwrap();
        let live = wrap_keys(
            &mut abc,
            vec![(30, normal.clone()), (31, normal.clone())],
            &markers,
            &[1 << 30; 3],
        )
        .unwrap();
        assert_eq!(live[0].1[0], normal[0]);
        assert_ne!(live[0].1[1], normal[1]);
        assert_eq!(live[0].1[2], normal[2]);
        assert_eq!(live[1].1, normal);
        assert!(abc.do_abc().is_some());
    }
}
