//! The seeded generator of .NET (`new Random(seed)`), so that scenes and schedules match the earlier C# version of the tests.

const BIG: i32 = i32::MAX;

pub struct Random {
    seeds: [i32; 56],
    next: usize,
    nextp: usize,
}
impl Random {
    pub fn new(seed: i32) -> Random {
        let wrap = |v: i32| if v < 0 { v + BIG } else { v };
        let mut seeds = [0i32; 56];
        let mut mj = 161_803_398 - seed.checked_abs().unwrap_or(BIG);
        let mut mk = 1;
        seeds[55] = mj;
        for i in 1..55 {
            let k = 21 * i % 55;
            seeds[k] = mk;
            mk = wrap(mj - mk);
            mj = seeds[k];
        }
        for _ in 0..4 {
            for i in 1..56 {
                seeds[i] = wrap(seeds[i].wrapping_sub(seeds[1 + (i + 30) % 55]));
            }
        }
        Random { seeds, next: 0, nextp: 21 }
    }
    fn sample(&mut self) -> i32 {
        let step = |i: usize| if i + 1 >= 56 { 1 } else { i + 1 };
        self.next = step(self.next);
        self.nextp = step(self.nextp);
        let mut v = self.seeds[self.next].wrapping_sub(self.seeds[self.nextp]);
        if v == BIG {
            v -= 1;
        }
        if v < 0 {
            v += BIG;
        }
        self.seeds[self.next] = v;
        v
    }
    /// 0 <= x < 1
    pub fn float(&mut self) -> f64 {
        self.sample() as f64 * (1.0 / BIG as f64)
    }
    /// low <= x < high
    pub fn range(&mut self, low: i32, high: i32) -> i32 {
        (self.float() * (high - low) as f64) as i32 + low
    }
    /// A duration in seconds from a range in milliseconds.
    pub fn seconds(&mut self, low_ms: i32, high_ms: i32) -> f64 {
        self.range(low_ms, high_ms) as f64 / 1000.0
    }
    pub fn pick<T: Copy>(&mut self, from: &[T]) -> T {
        from[self.range(0, from.len() as i32) as usize]
    }
    pub fn fill(&mut self, bytes: &mut [u8]) {
        bytes.iter_mut().for_each(|b| *b = self.sample() as u8);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    /// Published first values of `new Random(seed).Next()`.
    #[test]
    fn matches_dotnet() {
        assert_eq!(Random::new(0).sample(), 1_559_595_546);
        assert_eq!(Random::new(42).sample(), 1_434_747_710);
    }
    #[test]
    fn stays_in_range() {
        let mut r = Random::new(9070);
        for _ in 0..10_000 {
            assert!((40..140).contains(&r.range(40, 140)));
            assert!((0.0..1.0).contains(&r.float()));
        }
    }
}
