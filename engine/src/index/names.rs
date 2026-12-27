//! A block covers 64 consecutive IDs. Each bit says the filename might
//! contain a byte, or has one bit of the extension fingerprint set. Only
//! intersect necessary conditions here. The full matcher decides every hit.
use super::grow;

const NON_ASCII: usize = 31;
const EXT: usize = 32;
pub(crate) type Block = [u64; EXT + 8];

const SYMBOLS: [u8; 256] = {
    let mut symbols = [NON_ASCII as u8; 256];
    let mut b = 0u8;
    while b < 128 {
        symbols[b as usize] = match b.to_ascii_lowercase() {
            c @ b'a'..=b'z' => c - b'a',
            b'0'..=b'9' => 26 + b % 4,
            _ => 30,
        };
        b += 1;
    }
    symbols
};

fn fingerprint(ext: &str) -> u8 {
    ext.bytes().fold(0u8, |h, b| {
        h.wrapping_mul(31).wrapping_add(b.to_ascii_lowercase())
    })
}

#[derive(Clone, Default)]
pub(crate) struct Candidates {
    required: u32,
    ascii_only: u32,
    extensions: Vec<u8>,
    glob_fold: bool,
}

impl Candidates {
    pub fn literal(&mut self, text: &str, ascii_only: bool) {
        let mask = if ascii_only {
            &mut self.ascii_only
        } else {
            &mut self.required
        };
        for b in text.bytes() {
            *mask |= 1 << SYMBOLS[b as usize];
        }
    }
    pub fn extensions(&mut self, exts: &[String]) {
        // Intersecting just the shortest positive list is sufficient. Skip
        // this shortcut when a very long list would cost more than a scan.
        if exts.len() <= 8 && (self.extensions.is_empty() || exts.len() < self.extensions.len()) {
            self.extensions = exts.iter().map(|s| fingerprint(s)).collect();
            self.glob_fold = false;
        }
    }
    pub fn glob(&mut self, term: &str, case: bool) {
        // The regex engine folds Unicode, including characters that fold
        // into ASCII. Only filter ASCII inputs for insensitive ASCII globs.
        if !case && !term.is_ascii() {
            return;
        }
        for part in term.split(['*', '?']) {
            self.literal(part, !case);
        }
        if let Some((_, ext)) = term.rsplit_once('.') {
            if !ext.contains(['*', '?']) && self.extensions.is_empty() {
                self.extensions.push(fingerprint(ext));
                self.glob_fold = !case;
            }
        }
    }
    pub fn select(&self, block: &Block) -> u64 {
        let intersect = |mut mask: u32| {
            let mut bits = u64::MAX;
            while mask != 0 {
                bits &= block[mask.trailing_zeros() as usize];
                mask &= mask - 1;
            }
            bits
        };
        let mut bits = intersect(self.required);
        // Pinyin can match even when none of the requested ASCII letters
        // are present. Always pass non-ASCII names through to the speller.
        if self.ascii_only != 0 {
            bits &= intersect(self.ascii_only) | block[NON_ASCII];
        }
        if !self.extensions.is_empty() {
            let mut any = if self.glob_fold { block[NON_ASCII] } else { 0 };
            for &ext in &self.extensions {
                let mut hits = u64::MAX;
                for i in 0..8 {
                    let plane = block[EXT + i];
                    hits &= if ext & (1 << i) == 0 { !plane } else { plane };
                }
                any |= hits;
            }
            bits &= any;
        }
        bits
    }
}

// Coarse lexicographic rank for an unfiltered name-sorted page. The high
// bit separates files from folders. UTF-8 continuation bytes saturate, so
// full comparisons within each rank still determine the exact order.
fn rank(name: &str, folder: bool) -> u16 {
    let mut bytes = name.bytes().map(|b| b.to_ascii_lowercase() as u16);
    ((!folder as u16) << 15) | (bytes.next().unwrap_or(0) << 7) | bytes.next().unwrap_or(0).min(127)
}

const DEAD: u16 = u16::MAX; // A valid UTF-8 filename cannot start with 0xff.

#[derive(Default)]
pub(crate) struct Names {
    pub blocks: Vec<Block>,
    pub ranks: Vec<u16>,
    pub counts: Vec<u32>,
}

impl Names {
    pub fn reserve(&mut self, more: usize) {
        self.blocks.reserve_exact(more.div_ceil(64));
        self.ranks.reserve_exact(more);
    }
    pub fn push(&mut self, name: &str, folder: bool) {
        let n = self.ranks.len() % 64;
        if n == 0 {
            if self.blocks.is_empty() {
                self.counts = vec![0; 1 << 16];
            }
            grow(&mut self.blocks);
            self.blocks.push([0; EXT + 8]);
        }
        let bit = 1 << n;
        let block = self.blocks.last_mut().unwrap();
        for b in name.bytes() {
            block[SYMBOLS[b as usize] as usize] |= bit;
        }
        let ext = fingerprint(name.rsplit_once('.').map_or("", |(_, ext)| ext));
        for i in 0..8 {
            if ext & (1 << i) != 0 {
                block[EXT + i] |= bit;
            }
        }
        grow(&mut self.ranks);
        let key = rank(name, folder);
        self.ranks.push(key);
        self.counts[key as usize] += 1;
    }
    pub fn change_kind(&mut self, id: u32) {
        let key = &mut self.ranks[id as usize];
        self.counts[*key as usize] -= 1;
        *key ^= 1 << 15;
        self.counts[*key as usize] += 1;
    }
    pub fn remove(&mut self, id: u32) {
        let key = std::mem::replace(&mut self.ranks[id as usize], DEAD);
        self.counts[key as usize] -= 1;
    }
}
