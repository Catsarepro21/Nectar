//! EWMA transfer speed, ETA calculator, and UI event emitter throttle.

use std::time::{Duration, Instant};

/// Exponentially Weighted Moving Average (EWMA) throughput tracker.
#[derive(Debug, Clone)]
pub struct TransferMetrics {
    alpha: f64,
    ewma_bps: f64,
    last_sample_at: Instant,
    last_sample_bytes: u64,
    last_emit_at: Instant,
    emit_interval: Duration,
}

impl TransferMetrics {
    pub fn new(now: Instant) -> Self {
        Self {
            alpha: 0.25,
            ewma_bps: 0.0,
            last_sample_at: now,
            last_sample_bytes: 0,
            last_emit_at: now.checked_sub(Duration::from_secs(1)).unwrap_or(now),
            emit_interval: Duration::from_millis(66),
        }
    }

    pub fn record(&mut self, cumulative_bytes: u64, now: Instant) -> f64 {
        let elapsed = now.saturating_duration_since(self.last_sample_at);
        if elapsed >= Duration::from_millis(120) {
            let delta_bytes = cumulative_bytes.saturating_sub(self.last_sample_bytes);
            let instant_bps = delta_bytes as f64 / elapsed.as_secs_f64();
            if self.ewma_bps <= 0.0 {
                self.ewma_bps = instant_bps;
            } else {
                self.ewma_bps = self.alpha * instant_bps + (1.0 - self.alpha) * self.ewma_bps;
            }
            self.last_sample_at = now;
            self.last_sample_bytes = cumulative_bytes;
        }
        self.ewma_bps
    }

    pub fn should_emit(&mut self, now: Instant, force: bool) -> bool {
        if force || now.saturating_duration_since(self.last_emit_at) >= self.emit_interval {
            self.last_emit_at = now;
            true
        } else {
            false
        }
    }

    pub fn eta_seconds(&self, transferred_bytes: u64, total_bytes: u64) -> Option<f64> {
        if total_bytes == 0 || transferred_bytes >= total_bytes {
            return Some(0.0);
        }
        if self.ewma_bps < 1.0 {
            return None;
        }
        let remaining = (total_bytes - transferred_bytes) as f64;
        Some((remaining / self.ewma_bps).min(86_400.0))
    }

    pub fn bytes_per_second(&self) -> f64 {
        self.ewma_bps
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ewma_computes_speed_and_eta() {
        let t0 = Instant::now();
        let mut m = TransferMetrics::new(t0);
        let t1 = t0 + Duration::from_secs(1);
        let bps = m.record(1_000_000, t1);
        assert!((bps - 1_000_000.0).abs() < 1_000.0);
        let eta = m.eta_seconds(1_000_000, 5_000_000).unwrap();
        assert!((eta - 4.0).abs() < 0.05);
    }

    #[test]
    fn throttle_caps_emit_rate() {
        let t0 = Instant::now();
        let mut m = TransferMetrics::new(t0);
        assert!(m.should_emit(t0, false));
        assert!(!m.should_emit(t0 + Duration::from_millis(20), false));
        assert!(m.should_emit(t0 + Duration::from_millis(70), false));
        assert!(m.should_emit(t0 + Duration::from_millis(75), true));
    }
}
