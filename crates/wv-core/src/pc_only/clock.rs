use super::{error, now, Result};
use serde::{Deserialize, Serialize};

#[derive(Clone, Copy, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Clock {
    logical: u64,
    wall: u64,
    boot: [u8; 16],
    uptime: u64,
}

impl Clock {
    pub fn start() -> Result<Self> {
        let wall = now()?;
        let (boot, uptime) = wv_platform::boot_clock()?;
        Ok(Self {
            logical: wall,
            wall,
            boot,
            uptime,
        })
    }

    pub fn read(&mut self) -> Result<u64> {
        let sample = Self::start()?;
        self.advance(sample.wall, sample.boot, sample.uptime)
    }

    pub fn current(&self) -> u64 {
        self.logical
    }

    fn advance(&mut self, wall: u64, boot: [u8; 16], uptime: u64) -> Result<u64> {
        if self.boot == boot {
            let elapsed = uptime.checked_sub(self.uptime).ok_or_else(clock_changed)?;
            if wall.abs_diff(self.wall.saturating_add(elapsed)) > 120 {
                return Err(clock_changed());
            }
            self.logical = self.logical.saturating_add(elapsed);
        }
        // A restart changes the uptime origin. Keep the protected clock and
        // credit no unverifiable time spent while Windows was powered off.
        self.boot = boot;
        self.uptime = uptime;
        self.wall = wall;
        Ok(self.logical)
    }
}

fn clock_changed() -> crate::Error {
    error("PC_CLOCK_CHANGED", "The Windows clock changed unexpectedly. Correct the clock before approving another action.")
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn sudden_clock_adjustment_and_restart_do_not_credit_waiting_time() {
        let mut clock = Clock {
            logical: 100,
            wall: 100,
            boot: [1; 16],
            uptime: 10,
        };
        assert_eq!(clock.advance(101, [1; 16], 11).unwrap(), 101);
        assert!(clock.advance(100_000, [1; 16], 12).is_err());
        assert_eq!(clock.current(), 101);
        assert_eq!(clock.advance(100_000, [2; 16], 1).unwrap(), 101);
        assert_eq!(clock.advance(100_005, [2; 16], 6).unwrap(), 106);
    }
}
