//! Small, bounded activity classifier. No OS hooks, disk I/O, or hardware control.
//! Only explicit user corrections should call learn(). The controller will
//! consume suggestions; it must not treat predictions as unrestricted commands.
use serde::{Deserialize, Serialize};

const ACTIVITIES: usize = 7;
const FEATURES: usize = 7;
const BINS: usize = 8;
const MAX_CLASS_SAMPLES: u32 = 4096;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[repr(usize)]
pub enum Activity {
    Idle,
    Study,
    Development,
    Gaming,
    Creative,
    Media,
    General,
}

const ALL: [Activity; ACTIVITIES] = [
    Activity::Idle,
    Activity::Study,
    Activity::Development,
    Activity::Gaming,
    Activity::Creative,
    Activity::Media,
    Activity::General,
];

/// Coarse app category, CPU band, GPU band, fullscreen, idle band,
/// media state, time bucket. No window titles, URLs, text, or identifiers.
#[derive(Clone, Copy, Debug)]
pub struct Context(pub [Option<u8>; FEATURES]);

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Suggestion {
    pub activity: Activity,
    pub confidence: f64,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct AdaptiveModel {
    classes: [u32; ACTIVITIES],
    counts: [[[u32; BINS]; FEATURES]; ACTIVITIES],
    transitions: [[u32; ACTIVITIES]; ACTIVITIES],
}

impl Default for AdaptiveModel {
    fn default() -> Self {
        Self {
            classes: [0; ACTIVITIES],
            counts: [[[0; BINS]; FEATURES]; ACTIVITIES],
            transitions: [[0; ACTIVITIES]; ACTIVITIES],
        }
    }
}

impl AdaptiveModel {
    pub fn learn(&mut self, context: Context, label: Activity) {
        let c = label as usize;
        if self.classes[c] >= MAX_CLASS_SAMPLES {
            self.classes[c] /= 2;
            for feature in &mut self.counts[c] {
                for n in feature {
                    *n /= 2;
                }
            }
        }
        self.classes[c] += 1;
        for (f, bin) in context.0.into_iter().enumerate() {
            if let Some(v) = bin.filter(|v| (*v as usize) < BINS) {
                self.counts[c][f][v as usize] += 1;
            }
        }
    }

    /// Smoothed categorical Naive Bayes. Abstain on sparse or ambiguous data.
    /// Confidence is a model score, not a calibrated probability.
    pub fn predict(&self, context: Context) -> Option<Suggestion> {
        if context
            .0
            .iter()
            .filter(|v| v.is_some_and(|n| (n as usize) < BINS))
            .count()
            < 2
        {
            return None;
        }
        let total: u32 = self.classes.iter().sum();
        if total < 16 || self.classes.iter().filter(|&&n| n >= 4).count() < 2 {
            return None;
        }
        let mut scores = [f64::NEG_INFINITY; ACTIVITIES];
        for c in 0..ACTIVITIES {
            if self.classes[c] < 4 {
                continue;
            }
            let mut score =
                ((self.classes[c] as f64 + 1.0) / (total as f64 + ACTIVITIES as f64)).ln();
            for (f, bin) in context.0.into_iter().enumerate() {
                if let Some(v) = bin.filter(|v| (*v as usize) < BINS) {
                    let row = &self.counts[c][f];
                    let observed: u32 = row.iter().sum();
                    score +=
                        ((row[v as usize] as f64 + 1.0) / (observed as f64 + BINS as f64)).ln();
                }
            }
            scores[c] = score;
        }
        let best = (0..ACTIVITIES).max_by(|&a, &b| scores[a].total_cmp(&scores[b]))?;
        let norm: f64 = scores.iter().map(|s| (s - scores[best]).exp()).sum();
        let confidence = 1.0 / norm;
        (confidence >= 0.80).then_some(Suggestion {
            activity: ALL[best],
            confidence,
        })
    }

    /// Learn transitions between confirmed activities, not raw application history.
    pub fn learn_transition(&mut self, from: Activity, to: Activity) {
        if from == to {
            return;
        }
        let row = &mut self.transitions[from as usize];
        if row.iter().sum::<u32>() >= MAX_CLASS_SAMPLES {
            for n in row.iter_mut() {
                *n /= 2;
            }
        }
        row[to as usize] += 1;
    }

    pub fn total_samples(&self) -> u32 {
        self.classes.iter().sum()
    }

    pub fn class_counts(&self) -> [u32; ACTIVITIES] {
        self.classes
    }

    pub fn reset(&mut self) {
        *self = Self::default();
    }

    pub fn is_valid(&self) -> bool {
        self.classes.iter().all(|&c| c <= MAX_CLASS_SAMPLES)
            && self.counts.iter().enumerate().all(|(c, features)| {
                features.iter().all(|row| {
                    row.iter().map(|&n| u64::from(n)).sum::<u64>() <= u64::from(self.classes[c])
                })
            })
            && self.transitions.iter().all(|row| {
                row.iter().map(|&n| u64::from(n)).sum::<u64>() <= u64::from(MAX_CLASS_SAMPLES)
            })
    }

    /// For dashboard preselection only; never predictive hardware actuation.
    pub fn predict_next(&self, from: Activity) -> Option<Suggestion> {
        let row = &self.transitions[from as usize];
        let total: u32 = row.iter().sum();
        if total < 8 {
            return None;
        }
        let best = (0..ACTIVITIES).max_by_key(|&c| row[c])?;
        let confidence = row[best] as f64 / total as f64;
        (confidence >= 0.80).then_some(Suggestion {
            activity: ALL[best],
            confidence,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn sample(n: u8) -> Context {
        Context([Some(n); FEATURES])
    }

    #[test]
    fn cold_start_and_missing_data_abstain() {
        let m = AdaptiveModel::default();
        assert!(m.predict(sample(0)).is_none());
        assert!(m.predict(Context([None; FEATURES])).is_none());
    }

    #[test]
    fn learns_two_distinct_contexts() {
        let mut m = AdaptiveModel::default();
        for _ in 0..16 {
            m.learn(sample(1), Activity::Study);
            m.learn(sample(5), Activity::Gaming);
        }
        assert_eq!(m.predict(sample(1)).unwrap().activity, Activity::Study);
        assert_eq!(m.predict(sample(5)).unwrap().activity, Activity::Gaming);
        assert!(m.predict(Context([Some(255); FEATURES])).is_none());
        assert!(m.predict(sample(3)).is_none());
    }

    #[test]
    fn bounded_training_and_transition_state() {
        let mut m = AdaptiveModel::default();
        for _ in 0..100_000 {
            m.learn(sample(2), Activity::Development);
            m.learn_transition(Activity::Study, Activity::Development);
        }
        assert!(m.classes[Activity::Development as usize] <= MAX_CLASS_SAMPLES);
        assert_eq!(
            m.predict_next(Activity::Study).unwrap().activity,
            Activity::Development
        );
        assert!(std::mem::size_of::<AdaptiveModel>() < 4096);
    }

    #[test]
    fn ambiguous_training_abstains() {
        let mut m = AdaptiveModel::default();
        for _ in 0..16 {
            m.learn(sample(1), Activity::Study);
            m.learn(sample(1), Activity::Gaming);
        }
        assert!(m.predict(sample(1)).is_none());
    }
}
