#[derive(Clone, Copy)]
pub enum Key {
    TabDown { eligible: bool, reverse: bool },
    TabUp,
    LastAltUp,
    EscapeDown,
    EscapeUp,
    OtherModifierDown,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Action {
    Pass,
    Consume,
    Cycle(i64),
    Commit,
    Cancel { consume: bool },
}

#[derive(Default)]
pub struct Input {
    held: bool,
    tab_claimed: bool,
    escape_claimed: bool,
}

impl Input {
    pub fn clear_hold(&mut self) {
        self.held = false;
    }

    pub fn handle(&mut self, key: Key) -> Action {
        match key {
            Key::TabDown {
                eligible: true,
                reverse,
            } => {
                self.held = true;
                self.tab_claimed = true;
                Action::Cycle(if reverse { -1 } else { 1 })
            }
            Key::TabDown {
                eligible: false, ..
            } if self.held => {
                self.clear_hold();
                Action::Cancel {
                    consume: self.tab_claimed,
                }
            }
            Key::TabDown { .. } if self.tab_claimed => Action::Consume,
            Key::TabUp if std::mem::take(&mut self.tab_claimed) => Action::Consume,
            Key::LastAltUp if self.held => {
                self.clear_hold();
                Action::Commit
            }
            Key::EscapeDown if self.held => {
                self.clear_hold();
                self.escape_claimed = true;
                Action::Cancel { consume: true }
            }
            Key::EscapeDown if self.escape_claimed => Action::Consume,
            Key::EscapeUp if std::mem::take(&mut self.escape_claimed) => Action::Consume,
            Key::OtherModifierDown if self.held => {
                self.clear_hold();
                Action::Cancel { consume: false }
            }
            _ => Action::Pass,
        }
    }
}

pub fn selected_index(
    window_count: usize,
    first_is_current: bool,
    first_direction: i64,
    steps: i64,
) -> Option<usize> {
    if window_count == 0 {
        return None;
    }
    // In the absence of the foreground window, start at the first item when
    // moving forward and the last item when moving backward.
    let origin = if !first_is_current && first_direction > 0 {
        -1
    } else {
        0
    };
    let count = window_count as i64;
    Some((origin + steps.rem_euclid(count)).rem_euclid(count) as usize)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tab(eligible: bool, reverse: bool) -> Key {
        Key::TabDown { eligible, reverse }
    }

    #[test]
    fn ignores_disabled_or_modified_chords() {
        let mut input = Input::default();
        assert_eq!(input.handle(tab(false, false)), Action::Pass);
        assert_eq!(input.handle(Key::TabUp), Action::Pass);
        assert_eq!(input.handle(Key::LastAltUp), Action::Pass);
    }

    #[test]
    fn cycles_both_directions_and_commits_once() {
        let mut input = Input::default();
        assert_eq!(input.handle(tab(true, false)), Action::Cycle(1));
        assert_eq!(input.handle(Key::TabUp), Action::Consume);
        assert_eq!(input.handle(tab(true, true)), Action::Cycle(-1));
        assert_eq!(input.handle(Key::LastAltUp), Action::Commit);
        assert_eq!(input.handle(Key::LastAltUp), Action::Pass);
        assert_eq!(input.handle(Key::TabUp), Action::Consume);
    }

    #[test]
    fn escape_and_modifier_cancel_without_a_later_commit() {
        let mut input = Input::default();
        input.handle(tab(true, false));
        assert_eq!(
            input.handle(Key::EscapeDown),
            Action::Cancel { consume: true }
        );
        assert_eq!(input.handle(Key::EscapeDown), Action::Consume);
        assert_eq!(input.handle(Key::EscapeUp), Action::Consume);
        assert_eq!(input.handle(Key::LastAltUp), Action::Pass);
        input.handle(tab(true, true));
        assert_eq!(
            input.handle(Key::OtherModifierDown),
            Action::Cancel { consume: false }
        );
        assert_eq!(input.handle(Key::LastAltUp), Action::Pass);
    }

    #[test]
    fn wraps_selection_and_handles_absent_foreground_and_empty_lists() {
        assert_eq!(selected_index(5, true, 1, 1), Some(1));
        assert_eq!(selected_index(5, true, 1, 5), Some(0));
        assert_eq!(selected_index(5, true, -1, -1), Some(4));
        assert_eq!(selected_index(5, false, 1, 1), Some(0));
        assert_eq!(selected_index(5, false, -1, -1), Some(4));
        assert_eq!(selected_index(0, false, 1, 1), None);
    }
}
