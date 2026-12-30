//! F10 owns all input while open. On close, wait for the controls it used
//! individually so a held stick or key cannot lock out every other device.
use super::{KeyState, PadState};

#[derive(Default)]
pub(super) struct Handoff {
    keys: Vec<u8>,
    buttons: u32,
    axes: [bool; 6],
}

impl Handoff {
    pub(super) fn filter(&mut self, taken: bool, pad: &mut PadState, keys: &mut Vec<KeyState>) {
        if taken {
            self.keys.clear();
            self.keys.extend(keys.iter().map(|k| k.virtual_key));
            self.buttons = pad.buttons;
        } else {
            self.keys
                .retain(|vk| keys.iter().any(|k| k.virtual_key == *vk));
            keys.retain(|k| !self.keys.contains(&k.virtual_key));
            self.buttons &= pad.buttons;
            pad.buttons &= !self.buttons;
        }
        let axes = [
            &mut pad.left_trigger,
            &mut pad.right_trigger,
            &mut pad.left_x,
            &mut pad.left_y,
            &mut pad.right_x,
            &mut pad.right_y,
        ];
        for (blocked, axis) in self.axes.iter_mut().zip(axes) {
            // Same rest threshold as PadState::pressed.
            *blocked = (taken || *blocked) && axis.abs() > 0.25;
            if *blocked {
                *axis = 0.0;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::modules::gameinput::{A, B};

    #[test]
    fn held_controls_cannot_block_new_input_or_leak_after_close() {
        let mut h = Handoff::default();
        let key = |vk| KeyState {
            virtual_key: vk,
            ..Default::default()
        };
        let closing = PadState {
            buttons: B,
            left_x: 0.6,
            left_trigger: 1.0,
            ..Default::default()
        };
        let mut initial = closing;
        h.filter(true, &mut initial, &mut vec![key(27), key(0x79)]);
        for _ in 0..400 {
            let mut keys = vec![key(27), key(b'W')];
            let mut pad = PadState {
                buttons: A | B,
                right_trigger: 1.0,
                ..closing
            };
            h.filter(false, &mut pad, &mut keys);
            assert_eq!(keys, [key(b'W')]);
            assert_eq!(pad.buttons, A);
            assert_eq!(
                (pad.left_x, pad.left_trigger, pad.right_trigger),
                (0., 0., 1.)
            );
        }
        h.filter(false, &mut PadState::default(), &mut vec![]);
        let mut repressed = closing;
        let mut keys = vec![key(27)];
        h.filter(false, &mut repressed, &mut keys);
        assert_eq!(repressed, closing);
        assert_eq!(keys, [key(27)]);
    }
}
