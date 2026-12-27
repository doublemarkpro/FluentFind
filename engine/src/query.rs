//! File-name search. A query owns a compact, paged order of entry IDs.
//! The UI can jump directly to a deep page. Sorting is done only for the
//! rank intervals that intersect a requested page, and reused on repeat reads.
use crate::index::{names::Candidates, Entry, Index, Parts};
use memchr::{memchr2_iter, memmem};
use regex::{Regex, RegexBuilder};
use serde::Deserialize;
use serde_json::{json, Value};
use std::{
    cmp::Ordering,
    collections::HashSet,
    sync::atomic::{AtomicU64, Ordering::Relaxed},
    time::Instant,
};

#[derive(Clone, Debug, Deserialize, PartialEq, Eq)]
#[serde(default)]
struct Query {
    q: String,
    scope: String,
    kind: String,
    sort: String,
    desc: bool,
    case: bool,
    path: bool,
    regex: bool,
    pinyin: bool,
}

impl Default for Query {
    fn default() -> Self {
        Self {
            q: String::new(),
            scope: String::new(),
            kind: "all".into(),
            sort: "name".into(),
            desc: false,
            case: false,
            path: false,
            regex: false,
            pinyin: true,
        }
    }
}

// First Mandarin reading of CJK Ext. A and Unified Ideographs. See PINYIN-NOTICE.txt.
const PINYIN: &[u8; 0x6c00 * 8] = include_bytes!("pinyin.bin");

#[derive(Default)]
struct Scratch {
    path: String,
    parents: Vec<Option<(u32, bool)>>,
    full: Vec<u8>,
    initials: Vec<u8>,
}

impl Scratch {
    fn spell(&mut self, name: &str) {
        self.full.clear();
        self.initials.clear();
        for c in name.chars() {
            let n = c as usize;
            if (0x3400..0xa000).contains(&n) {
                let i = (n - 0x3400) * 8;
                let len = PINYIN[i] as usize;
                if len != 0 {
                    self.full.extend_from_slice(&PINYIN[i + 1..i + 1 + len]);
                    self.initials.push(PINYIN[i + 1]);
                    continue;
                }
            }
            // An untranslated character forms a boundary in both spellings.
            let ch = if c.is_ascii() {
                c.to_ascii_lowercase() as u8
            } else {
                0
            };
            self.full.push(ch);
            self.initials.push(ch);
        }
    }
}

#[derive(Clone)]
enum Matcher {
    Exact(String),
    Ascii(String, usize),
    Pattern(Regex),
}

impl Matcher {
    fn compile(text: &str, case: bool, raw: bool) -> Result<Self, String> {
        let wildcard = !raw && text.contains(['*', '?']);
        if !raw && !wildcard {
            if case {
                return Ok(Self::Exact(text.into()));
            }
            if text.is_ascii() {
                // Prefer a digit or a letter over a path separator. The
                // offset shifts the scan, not the candidate start.
                let anchor = text
                    .bytes()
                    .position(|c| c.is_ascii_digit())
                    .or_else(|| text.bytes().position(|c| c.is_ascii_alphabetic()))
                    .unwrap_or(0);
                return Ok(Self::Ascii(text.to_ascii_lowercase(), anchor));
            }
            if text.chars().all(|c| !c.is_uppercase() && !c.is_lowercase()) {
                return Ok(Self::Exact(text.into()));
            }
        }
        let pattern = if raw {
            text.to_string()
        } else if wildcard {
            let body = regex::escape(text).replace(r"\*", ".*").replace(r"\?", ".");
            if text.contains(['\\', '/']) {
                format!("^.*{body}$")
            } else {
                format!("^{body}$")
            }
        } else {
            regex::escape(text)
        };
        RegexBuilder::new(&pattern)
            .case_insensitive(!case)
            .size_limit(4 << 20)
            .dfa_size_limit(1 << 20)
            .build()
            .map(Self::Pattern)
            .map_err(|e| format!("无效的正则表达式：{e}"))
    }

    #[inline]
    fn matches(&self, value: &str) -> bool {
        match self {
            Self::Exact(s) => value.contains(s),
            Self::Ascii(s, anchor) => {
                let hay = value.as_bytes();
                let needle = s.as_bytes();
                if needle.is_empty() {
                    return true;
                }
                if hay.len() < needle.len() {
                    return false;
                }
                let first = needle[*anchor];
                memchr2_iter(
                    first,
                    first.to_ascii_uppercase(),
                    &hay[*anchor..=hay.len() - needle.len() + anchor],
                )
                .any(|pos| hay[pos..pos + needle.len()].eq_ignore_ascii_case(needle))
            }
            Self::Pattern(r) => r.is_match(value),
        }
    }
}

#[derive(Clone)]
enum Field {
    Name,
    FullPath,
    Parent,
    ParentOrName,
}

#[derive(Clone)]
enum Rule {
    Directory(bool),
    Extensions(Vec<String>),
    Size(u64, u64),
    Text {
        matcher: Matcher,
        field: Field,
        spell: bool,
        directory: Option<bool>,
    },
}

#[derive(Clone)]
struct Filter {
    kind: String,
    scope: String,
    rules: Vec<(bool, Rule)>,
    candidates: Candidates,
}

fn words(input: &str) -> Vec<String> {
    let mut quoted = false;
    let mut out = Vec::new();
    let mut part = String::new();
    for ch in input.chars() {
        if ch == '"' {
            quoted = !quoted;
        } else if !quoted && ch.is_whitespace() {
            if !part.is_empty() {
                out.push(std::mem::take(&mut part));
            }
        } else {
            part.push(ch);
        }
    }
    if !part.is_empty() {
        out.push(part);
    }
    out
}

// Everything 1.4 compares KB/MB/GB/TB against the size rounded *up*
// in KiB. Bare bytes and explicit IEC units keep byte precision.
fn bounds(text: &str) -> Result<(u64, u64), String> {
    let at = text
        .find(|c: char| !c.is_ascii_digit() && c != '.')
        .unwrap_or(text.len());
    let (num, unit) = text.split_at(at);
    let error = || format!("无法识别文件大小：{text}");
    let power = match unit.to_ascii_lowercase().as_str() {
        "" | "b" => 0,
        "k" | "kb" | "kib" => 1,
        "m" | "mb" | "mib" => 2,
        "g" | "gb" | "gib" => 3,
        "t" | "tb" | "tib" => 4,
        _ => return Err(error()),
    };
    if power == 0 && !num.contains('.') {
        return num.parse().map(|n| (n, n)).map_err(|_| error());
    }
    let size = num.parse::<f64>().map_err(|_| error())? * 1024_f64.powi(power);
    if !size.is_finite() || size >= u64::MAX as f64 {
        Err(error())
    } else if matches!(
        unit.to_ascii_lowercase().as_str(),
        "kb" | "mb" | "gb" | "tb"
    ) {
        let hi = ((size / 1024.).ceil() as u64)
            .checked_mul(1024)
            .ok_or_else(error)?;
        Ok((hi.saturating_sub(1024) + 1, hi))
    } else {
        Ok((size as u64, size as u64))
    }
}

fn size_rule(text: &str) -> Result<Rule, String> {
    if let Some((lo, hi)) = text.split_once("..") {
        return Ok(Rule::Size(
            if lo.is_empty() { 0 } else { bounds(lo)?.0 },
            if hi.is_empty() {
                u64::MAX
            } else {
                bounds(hi)?.1
            },
        ));
    }
    let raw = text.trim_start_matches(['>', '<', '=']);
    let (low, n) = bounds(raw)?;
    Ok(match &text[..text.len() - raw.len()] {
        ">=" => Rule::Size(low, u64::MAX),
        "<=" => Rule::Size(0, n),
        ">" if n == u64::MAX => Rule::Size(1, 0),
        ">" => Rule::Size(n + 1, u64::MAX),
        "<" if low == 0 => Rule::Size(1, 0),
        "<" => Rule::Size(0, low - 1),
        "" | "=" => Rule::Size(low, n),
        _ => return Err(format!("无效的大小比较：{text}")),
    })
}

#[inline]
fn category(kind: &str, e: &Entry, name: &str) -> bool {
    match kind {
        "all" | "" => return true,
        "folder" => return e.is_dir(),
        "file" => return !e.is_dir(),
        _ if e.is_dir() => return false,
        _ => {}
    }
    let Some((_, ext)) = name.rsplit_once('.') else {
        return false;
    };
    if ext.len() > 10 || !ext.is_ascii() {
        return false;
    }
    let mut buf = [0u8; 10];
    let slice = &mut buf[..ext.len()];
    slice.copy_from_slice(ext.as_bytes());
    slice.make_ascii_lowercase();
    let tag = match slice as &[u8] {
        b"txt" | b"md" | b"pdf" | b"doc" | b"docx" | b"docm" | b"xls" | b"xlsx" | b"xlsm"
        | b"csv" | b"ppt" | b"pptx" | b"rtf" | b"odt" | b"ods" | b"odp" | b"epub" | b"wps"
        | b"et" | b"dps" | b"tex" | b"pages" => "document",
        b"jpg" | b"jpeg" | b"png" | b"gif" | b"webp" | b"bmp" | b"ico" | b"svg" | b"tif"
        | b"tiff" | b"heic" | b"heif" | b"avif" | b"psd" | b"raw" | b"dng" | b"jxl" | b"jfif" => {
            "image"
        }
        b"mp4" | b"mkv" | b"mov" | b"webm" | b"avi" | b"wmv" | b"flv" | b"ts" | b"m4v" | b"mpg"
        | b"mpeg" | b"rmvb" | b"3gp" | b"m2ts" => "video",
        b"mp3" | b"wav" | b"ogg" | b"flac" | b"m4a" | b"opus" | b"wma" | b"aac" | b"ape"
        | b"mid" | b"aiff" | b"alac" => "audio",
        b"zip" | b"rar" | b"gz" | b"7z" | b"tar" | b"xz" | b"bz2" | b"cab" | b"iso" | b"tgz"
        | b"zst" | b"lz4" | b"jar" => "archive",
        b"cs" | b"cpp" | b"c" | b"h" | b"hpp" | b"rs" | b"py" | b"js" | b"jsx" | b"tsx" | b"go"
        | b"java" | b"rb" | b"php" | b"html" | b"css" | b"xaml" | b"vue" | b"svelte" | b"sql"
        | b"json" | b"xml" | b"ps1" | b"bat" | b"cmd" | b"sh" | b"kt" | b"swift" | b"lua"
        | b"toml" | b"yml" | b"yaml" | b"dart" => "code",
        _ => return false,
    };
    tag == kind || (slice == b"ts" && kind == "code")
}

impl Filter {
    fn compile(q: &Query) -> Result<Self, String> {
        let mut f = Self {
            kind: q.kind.to_ascii_lowercase(),
            scope: q
                .scope
                .replace('/', "\\")
                .trim_end_matches('\\')
                .to_string(),
            rules: Vec::new(),
            candidates: Candidates::default(),
        };
        if q.q.len() > 16384 {
            return Err("搜索内容过长".into());
        }
        if q.regex {
            f.rules.push((
                false,
                Rule::Text {
                    matcher: Matcher::compile(&q.q, q.case, true)?,
                    field: if q.path { Field::FullPath } else { Field::Name },
                    spell: false,
                    directory: None,
                },
            ));
            return Ok(f);
        }
        let mut match_path = q.path;
        for part in words(&q.q) {
            let neg = part.starts_with('!') && part.len() > 1;
            let mut term = if neg { &part[1..] } else { &part };
            let mut raw = false;
            let mut path = match_path;
            let mut directory = None;
            if let Some((key, arg)) = term.split_once(':') {
                match key.to_ascii_lowercase().as_str() {
                    "folder" | "file" => {
                        let want = key.eq_ignore_ascii_case("folder");
                        if arg.is_empty() {
                            f.rules.push((neg, Rule::Directory(want)));
                            continue;
                        }
                        directory = Some(want);
                        term = arg;
                    }
                    "ext" => {
                        let exts: Vec<_> = arg
                            .split([';', ','])
                            .map(|s| s.trim_start_matches(['*', '.']).to_ascii_lowercase())
                            .collect();
                        if !neg {
                            f.candidates.extensions(&exts);
                        }
                        f.rules.push((neg, Rule::Extensions(exts)));
                        continue;
                    }
                    "size" => {
                        if !arg.is_empty() {
                            f.rules.push((neg, size_rule(arg)?));
                        }
                        continue;
                    }
                    "path" => {
                        if arg.is_empty() {
                            match_path = true;
                            continue;
                        }
                        path = true;
                        term = arg;
                    }
                    "regex" => {
                        raw = true;
                        term = arg;
                    }
                    _ => {}
                }
            }
            if term.is_empty() {
                continue;
            }
            let normalized;
            if !raw && term.contains(['\\', '/']) {
                path = true;
                normalized = term.replace('/', "\\");
                term = &normalized;
            }
            let matcher = Matcher::compile(term, q.case, raw)?;
            let spell = q.pinyin
                && matches!(matcher, Matcher::Ascii(..))
                && !neg
                && !path
                && term.len() >= 2
                && term.as_bytes().iter().all(u8::is_ascii_alphanumeric);
            let field = if !path {
                if !neg {
                    match &matcher {
                        Matcher::Ascii(s, _) => f.candidates.literal(s, spell),
                        Matcher::Exact(s) => f.candidates.literal(s, false),
                        Matcher::Pattern(_) if !raw && term.contains(['*', '?']) => {
                            f.candidates.glob(term, q.case)
                        }
                        _ => {}
                    }
                }
                Field::Name
            } else if matches!(matcher, Matcher::Pattern(_)) {
                Field::FullPath
            } else if term.ends_with('\\') {
                Field::Parent
            } else if !term.contains('\\') {
                Field::ParentOrName
            } else {
                Field::FullPath
            };
            f.rules.push((
                neg,
                Rule::Text {
                    matcher,
                    field,
                    spell,
                    directory,
                },
            ));
        }
        f.rules.sort_by_key(|(_, r)| match r {
            Rule::Directory(_) | Rule::Size(..) => 0,
            Rule::Extensions(_) => 1,
            Rule::Text {
                field: Field::Name, ..
            } => 2,
            Rule::Text { .. } => 3,
        });
        Ok(f)
    }

    #[inline]
    fn matches(&self, index: &Index, e: &Entry, name: &str, scratch: &mut Scratch) -> bool {
        if !self.scope.is_empty() {
            let dir = index.parent(e);
            let len = self.scope.len();
            if !dir.starts_with(&self.scope, true)
                || (dir.len() > len && dir.byte(len) != Some(b'\\'))
            {
                return false;
            }
        }
        if !category(&self.kind, e, name) {
            return false;
        }
        let mut spelled = false;
        let mut built_path = false;
        for (i, (neg, rule)) in self.rules.iter().enumerate() {
            let ok = match rule {
                Rule::Directory(want) => e.is_dir() == *want,
                Rule::Size(lo, hi) => !e.is_dir() && (*lo..=*hi).contains(&e.size),
                Rule::Extensions(list) => {
                    let ext = name.rsplit_once('.').map_or("", |(_, s)| s);
                    !e.is_dir() && list.iter().any(|x| ext.eq_ignore_ascii_case(x))
                }
                Rule::Text {
                    matcher,
                    field,
                    spell,
                    directory,
                } => {
                    if directory.is_some_and(|want| want != e.is_dir()) {
                        if *neg {
                            continue;
                        }
                        return false;
                    }
                    let matched = match field {
                        Field::Name => matcher.matches(name),
                        Field::FullPath => {
                            if !built_path {
                                index.parent(e).write(&mut scratch.path);
                                if !scratch.path.ends_with('\\') {
                                    scratch.path.push('\\');
                                }
                                scratch.path.push_str(name);
                                built_path = true;
                            }
                            matcher.matches(&scratch.path)
                        }
                        // A literal with no separator cannot straddle the
                        // boundary. A trailing separator cannot occur in a
                        // filename. Reuse the parent result across siblings.
                        Field::Parent | Field::ParentOrName => {
                            let cached = &mut scratch.parents[i];
                            let hit = match *cached {
                                Some((parent, hit)) if parent == e.parent => hit,
                                _ => {
                                    index.parent(e).write(&mut scratch.path);
                                    if !scratch.path.ends_with('\\') {
                                        scratch.path.push('\\');
                                    }
                                    built_path = false;
                                    let hit = matcher.matches(&scratch.path);
                                    *cached = Some((e.parent, hit));
                                    hit
                                }
                            };
                            hit || (matches!(field, Field::ParentOrName) && matcher.matches(name))
                        }
                    };
                    if matched {
                        true
                    } else if *spell && !name.is_ascii() {
                        if !spelled {
                            scratch.spell(name);
                            spelled = true;
                        }
                        match matcher {
                            Matcher::Ascii(s, _) => {
                                memmem::find(&scratch.full, s.as_bytes()).is_some()
                                    || memmem::find(&scratch.initials, s.as_bytes()).is_some()
                            }
                            _ => false,
                        }
                    } else {
                        false
                    }
                }
            };
            if ok == *neg {
                return false;
            }
        }
        true
    }
}

// First pass is sequential in memory within each worker. Distribute matches by
// the leading part of their sort key so a first-page request rarely has to
// touch more than a small fraction of all hits again.
#[derive(Copy, Clone)]
enum Order {
    Name,
    Path,
    Size,
    Modified,
    Extension,
    Type,
    FullPath,
    Stem,
}

// Dotted directories, leading dots alone and trailing dots do not define
// an extension. Leave the search language's ext: semantics unchanged.
#[inline]
fn file_parts<'a>(entry: &Entry, name: &'a str) -> (&'a str, &'a str) {
    if entry.is_dir() {
        return (name, "");
    }
    name.rsplit_once('.')
        .filter(|(stem, ext)| !stem.is_empty() && !ext.is_empty())
        .unwrap_or((name, ""))
}

#[inline]
fn separator(dir: Parts<'_>) -> Option<u8> {
    let last = if dir.tail.is_empty() {
        dir.prefix
    } else {
        dir.tail
    };
    (!last.ends_with('\\')).then_some(b'\\')
}

// A parent can be a prefix of another parent. Compare the actual joined
// bytes, including the separator, without allocating a path per comparison.
fn full_path_bytes<'a>(
    dir: Parts<'a>,
    name: &'a str,
    shared_prefix: bool,
) -> impl Iterator<Item = u8> + 'a {
    let prefix = if shared_prefix { "" } else { dir.prefix };
    prefix
        .bytes()
        .chain(dir.tail.bytes())
        .chain(separator(dir))
        .chain(name.bytes())
        .map(|b| b.to_ascii_lowercase())
}

impl Order {
    fn from(q: &Query) -> Self {
        match q.sort.as_str() {
            "path" => Self::Path,
            "size" => Self::Size,
            "modified" => Self::Modified,
            "extension" => Self::Extension,
            "type" => Self::Type,
            "fullpath" => Self::FullPath,
            "stem" => Self::Stem,
            _ => Self::Name,
        }
    }

    #[inline]
    fn name_key<'a>(self, entry: &Entry, name: &'a str) -> &'a str {
        match self {
            Self::Extension | Self::Type => file_parts(entry, name).1,
            Self::Stem => file_parts(entry, name).0,
            _ => name,
        }
    }

    #[inline]
    fn bucket(self, index: &Index, e: &Entry, name: &str) -> usize {
        match self {
            // Keep folder and file groups separate even for paged queries.
            Self::Name => {
                (if e.is_dir() { 0 } else { 256 })
                    + name
                        .as_bytes()
                        .first()
                        .map_or(0, |b| b.to_ascii_lowercase() as usize)
            }
            Self::Path => index
                .parent(e)
                .byte(0)
                .map_or(0, |b| b.to_ascii_lowercase() as usize),
            Self::FullPath => index
                .parent(e)
                .byte(0)
                .unwrap_or(b'\\')
                .to_ascii_lowercase() as usize,
            // Stripping an extension never changes the first byte of the stem.
            Self::Stem => name.bytes().next().unwrap_or(0).to_ascii_lowercase() as usize,
            Self::Type if e.is_dir() => 0,
            Self::Type | Self::Extension => {
                let first = self.name_key(e, name).bytes().next().unwrap_or(0);
                // UTF-8 never starts with 0xff. Reserve bin 0 for type=folder.
                first.to_ascii_lowercase() as usize + usize::from(matches!(self, Self::Type))
            }
            Self::Size => (64 - e.size.leading_zeros()) as usize,
            Self::Modified => (e.mtime >> 24).clamp(0, 255) as usize,
        }
    }

    fn compare(self, index: &Index, left: u32, right: u32) -> Ordering {
        let a = &index.entries()[left as usize];
        let b = &index.entries()[right as usize];
        let cmp = match self {
            Self::Name => b.is_dir().cmp(&a.is_dir()),
            Self::Type if a.is_dir() != b.is_dir() => b.is_dir().cmp(&a.is_dir()),
            Self::Extension | Self::Type | Self::Stem => fold_cmp(
                self.name_key(a, index.name(a)),
                self.name_key(b, index.name(b)),
            ),
            Self::Path | Self::FullPath if a.parent == b.parent => Ordering::Equal,
            Self::FullPath => {
                let (left, right) = (index.parent(a), index.parent(b));
                let shared = std::ptr::eq(left.prefix, right.prefix);
                full_path_bytes(left, index.name(a), shared)
                    .cmp(full_path_bytes(right, index.name(b), shared))
            }
            Self::Path => {
                let a = index.parent(a);
                let b = index.parent(b);
                if std::ptr::eq(a.prefix, b.prefix) {
                    fold_cmp(a.tail, b.tail)
                } else {
                    a.prefix
                        .bytes()
                        .chain(a.tail.bytes())
                        .map(|c| c.to_ascii_lowercase())
                        .cmp(
                            b.prefix
                                .bytes()
                                .chain(b.tail.bytes())
                                .map(|c| c.to_ascii_lowercase()),
                        )
                }
            }
            Self::Size => a.size.cmp(&b.size),
            Self::Modified => a.mtime.cmp(&b.mtime),
        };
        cmp.then_with(|| fold_cmp(index.name(a), index.name(b)))
            .then_with(|| left.cmp(&right))
    }
}

#[inline]
fn fold_cmp(a: &str, b: &str) -> Ordering {
    if std::ptr::eq(a, b) {
        return Ordering::Equal;
    }
    for (x, y) in a.bytes().zip(b.bytes()) {
        if x != y {
            let cmp = x.to_ascii_lowercase().cmp(&y.to_ascii_lowercase());
            if cmp != Ordering::Equal {
                return cmp;
            }
        }
    }
    a.len().cmp(&b.len())
}

#[derive(Default)]
struct Bucket {
    ids: Vec<u32>,
    bands: Vec<std::ops::Range<usize>>,
    // An internal interval in this set is partitioned at its midpoint.
    // A leaf interval in this set is fully sorted.
    prepared: HashSet<(usize, usize)>,
}

impl Bucket {
    // Large groups often share a long prefix (e.g. "Windows.*" or C:\).
    // Split once at the first varying byte before using comparison-based
    // selection. This keeps a jump to result 1,000,000 independent of pages
    // visited, even when nearly every match is under the same parent.
    fn split(
        &mut self,
        index: &Index,
        order: Order,
        desc: bool,
        cancelled: &impl Fn() -> bool,
    ) -> Option<()> {
        let len = self.ids.len();
        if !self.bands.is_empty() {
            return Some(());
        }
        if len < 32768 {
            self.bands.push(0..len);
            return Some(());
        }
        let entry = |id: u32| &index.entries()[id as usize];
        let text = |id: u32, key: Order| {
            let e = entry(id);
            if matches!(key, Order::Path | Order::FullPath) {
                index.parent(e)
            } else {
                Parts {
                    prefix: "",
                    tail: key.name_key(e, index.name(e)),
                }
            }
        };
        let number = |id: u32| match order {
            Order::Size => entry(id).size,
            _ => (entry(id).mtime as u64) ^ (1 << 63),
        };
        let mut numeric = matches!(order, Order::Size | Order::Modified);
        let mut text_key = if numeric { Order::Name } else { order };
        let mut shift = 0;
        let mut prefix = 0;
        if numeric {
            let first = number(self.ids[0]);
            let mut varying = 0;
            for (n, &id) in self.ids.iter().enumerate() {
                if n & 8191 == 0 && cancelled() {
                    return None;
                }
                varying |= number(id) ^ first;
            }
            // Identical values are ordered by name.
            numeric = varying != 0;
            shift = 56u32.saturating_sub(varying.leading_zeros());
        }
        if !numeric {
            loop {
                let first = text(self.ids[0], text_key);
                let mut reference = String::new();
                first.write(&mut reference);
                let mut other = String::new();
                let mut identical = true;
                prefix = first.len();
                for (n, &id) in self.ids.iter().enumerate() {
                    if n & 8191 == 0 && cancelled() {
                        return None;
                    }
                    let next = text(id, text_key);
                    if std::ptr::eq(first.prefix, next.prefix)
                        && std::ptr::eq(first.tail, next.tail)
                    {
                        continue;
                    }
                    let next = if next.prefix.is_empty() {
                        next.tail
                    } else {
                        next.write(&mut other);
                        &other
                    };
                    prefix = prefix.min(next.len());
                    if prefix > 0
                        && !reference.as_bytes()[..prefix]
                            .eq_ignore_ascii_case(&next.as_bytes()[..prefix])
                    {
                        prefix = reference
                            .bytes()
                            .zip(next.bytes())
                            .take_while(|(a, b)| a.eq_ignore_ascii_case(b))
                            .count();
                    }
                    if prefix != first.len() || prefix != next.len() {
                        identical = false;
                    }
                    if prefix == 0 {
                        break;
                    }
                }
                if !identical {
                    break;
                }
                if !matches!(text_key, Order::Name) {
                    // All primary keys in the bin agree. The common secondary
                    // key is the unmodified file name, including its extension.
                    text_key = Order::Name;
                    continue;
                }
                // Original IDs are in ascending order, our final tie-breaker.
                if desc {
                    self.ids.reverse();
                }
                self.bands.push(0..len);
                return Some(());
            }
        }
        let mut groups = vec![Vec::new(); 256];
        for (n, &id) in self.ids.iter().enumerate() {
            if n & 8191 == 0 && cancelled() {
                return None;
            }
            let key = if numeric {
                (number(id) >> shift) as u8
            } else {
                let parts = text(id, text_key);
                parts
                    .byte(prefix)
                    .or_else(|| {
                        // For full paths the prefix scan stops at the shortest
                        // parent. The next byte is a separator or, at a drive
                        // root, the first byte of the name, not end-of-string.
                        if matches!(text_key, Order::FullPath) {
                            separator(parts).or_else(|| index.name(entry(id)).bytes().next())
                        } else {
                            None
                        }
                    })
                    .map_or(0, |b| b.to_ascii_lowercase())
            };
            groups[key as usize].push(id);
        }
        if desc {
            groups.reverse();
        }
        self.ids.clear();
        for mut group in groups {
            if group.is_empty() {
                continue;
            }
            let start = self.ids.len();
            self.ids.append(&mut group);
            self.bands.push(start..self.ids.len());
        }
        Some(())
    }

    fn ensure(
        &mut self,
        range: std::ops::Range<usize>,
        wanted: &std::ops::Range<usize>,
        compare: &impl Fn(&u32, &u32) -> Ordering,
        cancelled: &impl Fn() -> bool,
    ) -> Option<()> {
        if range.start >= wanted.end || range.end <= wanted.start {
            return Some(());
        }
        if cancelled() {
            return None;
        }
        let start = range.start;
        let end = range.end;
        if end - start <= 2048 {
            if self.prepared.insert((start, end)) {
                self.ids[range].sort_unstable_by(compare);
            }
        } else {
            let mid = start + (end - start) / 2;
            if self.prepared.insert((start, end)) {
                self.ids[range].select_nth_unstable_by(mid - start, compare);
            }
            self.ensure(start..mid, wanted, compare, cancelled)?;
            self.ensure(mid..end, wanted, compare, cancelled)?;
        }
        Some(())
    }
}

fn scan(
    index: &Index,
    filter: &Filter,
    order: Order,
    desc: bool,
    subset: Option<&[u64]>,
    cancelled: &(impl Fn() -> bool + Sync),
) -> Option<Vec<Bucket>> {
    let count = index.entries().len();
    let threads = std::thread::available_parallelism()
        .map_or(1, usize::from)
        .min(8)
        .min(count.div_ceil(65536).max(1));
    let blocks = &index.names.blocks;
    let step = blocks.len().div_ceil(threads);
    let buckets = if matches!(order, Order::Name) {
        512
    } else {
        256
    };
    let worker = |i: usize| {
        let filter = filter.clone();
        let mut scratch = Scratch {
            parents: vec![None; filter.rules.len()],
            ..Default::default()
        };
        let mut hits = vec![Vec::<u32>::new(); buckets];
        let from = i * step;
        let to = ((i + 1) * step).min(blocks.len());
        for (n, block) in blocks[from..to].iter().enumerate() {
            if n & 31 == 0 && cancelled() {
                return None;
            }
            let base = (from + n) * 64;
            let mut bits = subset.map_or(u64::MAX, |mask| mask[from + n]);
            if bits == 0 {
                continue;
            }
            bits &= filter.candidates.select(block);
            if count - base < 64 {
                bits &= (1 << (count - base)) - 1;
            }
            while bits != 0 {
                let id = base + bits.trailing_zeros() as usize;
                bits &= bits - 1;
                let e = &index.entries()[id];
                if e.deleted() {
                    continue;
                }
                let name = index.name(e);
                if filter.matches(index, e, name, &mut scratch) {
                    let key = order.bucket(index, e, name);
                    hits[key].push(id as u32);
                }
            }
        }
        Some(hits)
    };
    let mut parts = if threads == 1 {
        vec![worker(0)?]
    } else {
        std::thread::scope(|scope| {
            let handles: Vec<_> = (1..threads)
                .map(|i| scope.spawn(move || worker(i)))
                .collect();
            let mut results = vec![worker(0)?];
            for h in handles {
                results.push(h.join().ok()??);
            }
            Some(results)
        })?
    };
    let mut bins = Vec::with_capacity(buckets);
    for i in 0..buckets {
        let mut ids = if threads == 1 {
            std::mem::take(&mut parts[0][i])
        } else {
            Vec::with_capacity(parts.iter().map(|group| group[i].len()).sum())
        };
        if threads != 1 {
            for group in &mut parts {
                ids.append(&mut std::mem::take(&mut group[i]));
            }
        }
        bins.push(Bucket {
            ids,
            ..Default::default()
        });
    }
    if desc {
        bins.reverse();
    }
    Some(bins)
}

// For the default view, counts give the exact number of skipped rows. Only
// gather IDs in the prefix range intersecting this page. Keep file and
// folder buckets separate for the radix split and preserve ID tie-breaking.
fn name_window(
    index: &Index,
    desc: bool,
    start: usize,
    end: usize,
    cancelled: &impl Fn() -> bool,
) -> Option<(usize, Vec<Bucket>)> {
    let counts = &index.names.counts;
    let mut skip = 0;
    let mut len = 0;
    let mut lo = u16::MAX;
    let mut hi = 0;
    for i in 0..counts.len() {
        let key = if desc { counts.len() - 1 - i } else { i };
        let n = counts[key] as usize;
        if len == 0 && skip + n <= start {
            skip += n;
        } else {
            lo = lo.min(key as u16);
            hi = hi.max(key as u16);
            len += n;
            if skip + len >= end {
                break;
            }
        }
    }
    let mut bins = vec![Bucket::default(), Bucket::default()];
    if lo >> 15 == hi >> 15 {
        bins[(lo >> 15) as usize].ids.reserve_exact(len);
    }
    let width = hi - lo;
    for (i, chunk) in index.names.ranks.chunks(8192).enumerate() {
        if cancelled() {
            return None;
        }
        // Most blocks contain no requested ranks. Test eight unsigned
        // distances together so the compiler can vectorize the rejection.
        let (blocks, tail) = chunk.as_chunks::<8>();
        for (j, keys) in blocks.iter().enumerate() {
            let mut mask = 0u16;
            for (k, key) in keys.iter().enumerate() {
                mask |= u16::from(key.wrapping_sub(lo) <= width) << k;
            }
            while mask != 0 {
                let k = mask.trailing_zeros() as usize;
                mask &= mask - 1;
                bins[(keys[k] >> 15) as usize]
                    .ids
                    .push((i * 8192 + j * 8 + k) as u32);
            }
        }
        for (k, &key) in tail.iter().enumerate() {
            if key.wrapping_sub(lo) <= width {
                bins[(key >> 15) as usize]
                    .ids
                    .push((i * 8192 + blocks.len() * 8 + k) as u32);
            }
        }
    }
    if desc {
        bins.reverse();
    }
    Some((skip, bins))
}

#[derive(Default)]
pub struct SearchCache {
    query: Option<Query>,
    generation: u64,
    metadata: bool,
    active_id: u64,
    hits: Vec<Bucket>,
    total: usize,
    ranked: bool,
    base: usize,
}

impl SearchCache {
    // Extending a single alphanumeric term only narrows its results. Start
    // at two characters because the second keystroke can enable pinyin.
    // Recreate ID order from a temporary bit set, even after paging/sorting.
    fn narrower(&self, query: &Query, index: &Index) -> Option<Vec<u64>> {
        let old = self.query.as_ref()?;
        if self.total > index.count() / 4
            || self.generation != index.names_version()
            || old.q.len() < 2
            || query.q.len() <= old.q.len()
            || !query.q.starts_with(&old.q)
            || !query.q.bytes().all(|b| b.is_ascii_alphanumeric())
            || old.regex
            || query.regex
            || old.path
            || query.path
            || old.pinyin != query.pinyin
            || old.case != query.case
            || old.kind != query.kind
            || old.scope != query.scope
            || self.metadata
        {
            return None;
        }
        let mut mask = vec![0; index.names.blocks.len()];
        for bucket in &self.hits {
            for &id in &bucket.ids {
                mask[id as usize / 64] |= 1 << (id % 64);
            }
        }
        Some(mask)
    }

    pub fn search(
        &mut self,
        index: &Index,
        request: &Value,
        latest_id: &AtomicU64,
    ) -> Option<Value> {
        let start = Instant::now();
        let id = request.get("id")?.as_u64()?;
        let cancelled = || latest_id.load(Relaxed) != id;
        if cancelled() {
            return None;
        }
        let error = |message: String| json!({"type":"error","id":id,"message":message});
        let query = if request["cmd"] == "page" {
            if self.active_id != id {
                return None;
            }
            self.query.clone()?
        } else {
            match serde_json::from_value::<Query>(request.clone()) {
                Ok(query) => query,
                Err(e) => return Some(error(e.to_string())),
            }
        };
        let order = Order::from(&query);
        let version = |metadata| {
            if metadata {
                index.generation()
            } else {
                index.names_version()
            }
        };
        if self.query.as_ref() != Some(&query) || self.generation != version(self.metadata) {
            let filter = match Filter::compile(&query) {
                Ok(f) => f,
                Err(e) => return Some(error(e)),
            };
            // Only the latest query retains results. Drop the old IDs before
            // allocating new ones, even for an all-files search.
            let subset = self.narrower(&query, index);
            self.query = None;
            self.hits.clear();
            self.base = 0;
            self.ranked = matches!(order, Order::Name)
                && matches!(filter.kind.as_str(), "" | "all")
                && filter.scope.is_empty()
                && filter.rules.is_empty();
            self.total = if self.ranked {
                index.count()
            } else {
                self.hits = scan(
                    index,
                    &filter,
                    order,
                    query.desc,
                    subset.as_deref(),
                    &cancelled,
                )?;
                self.hits.iter().map(|b| b.ids.len()).sum()
            };
            self.metadata = matches!(order, Order::Size | Order::Modified)
                || filter
                    .rules
                    .iter()
                    .any(|(_, r)| matches!(r, Rule::Size(..)));
            self.generation = version(self.metadata);
            self.query = Some(query.clone());
        }
        self.active_id = id;
        let offset = request["offset"].as_u64().unwrap_or(0) as usize;
        let limit = request["limit"].as_u64().unwrap_or(200).min(4096) as usize;
        let end = offset.saturating_add(limit).min(self.total);
        if self.ranked
            && offset < end
            && (offset < self.base
                || end > self.base + self.hits.iter().map(|b| b.ids.len()).sum::<usize>())
        {
            (self.base, self.hits) = name_window(index, query.desc, offset, end, &cancelled)?;
        }
        let cmp = |a: &u32, b: &u32| {
            let cmp = order.compare(index, *a, *b);
            if query.desc {
                cmp.reverse()
            } else {
                cmp
            }
        };
        let mut items = Vec::with_capacity(end.saturating_sub(offset));
        let mut path = String::new();
        let mut base = self.base;
        for bucket in &mut self.hits {
            if base >= end || offset >= end {
                break;
            }
            let len = bucket.ids.len();
            if len != 0 && base + len > offset {
                let wanted = offset.saturating_sub(base)..(end - base).min(len);
                bucket.split(index, order, query.desc, &cancelled)?;
                for i in 0..bucket.bands.len() {
                    let band = bucket.bands[i].clone();
                    bucket.ensure(band, &wanted, &cmp, &cancelled)?;
                }
                for &key in &bucket.ids[wanted] {
                    let e = &index.entries()[key as usize];
                    index.parent(e).write(&mut path);
                    items.push(json!({"name":index.name(e),"dir":path,"size":e.size,
                        "modified":e.mtime,"folder":e.is_dir()}));
                }
            }
            base += len;
        }
        if cancelled() {
            return None;
        }
        let mut reply = json!({"type":"results","id":id,"offset":offset,"total":self.total,
            "ms":start.elapsed().as_secs_f64()*1000.});
        reply["items"] = Value::Array(items);
        Some(reply)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample() -> Index {
        let mut index = Index::default();
        index.insert(r"C:\Work", "年度报告.PDF", 4096, 300, false);
        index.insert(r"C:\Work", "Annual Report.xls", 65536, 200, false);
        index.insert(r"D:\Photos", "Landscape.JPG", 1048576, 500, false);
        index.insert(r"D:\Photos\old", "landscape 2.png", 1572864, 400, false);
        index.insert(r"D:\Photos", "old", 0, 100, true);
        index.insert(r"C:\项目", "Test.RS", 128, 50, false);
        index
    }

    fn run(index: &Index, mut req: Value) -> Value {
        req["id"] = json!(1);
        SearchCache::default()
            .search(index, &req, &AtomicU64::new(1))
            .unwrap()
    }

    #[test]
    fn size_kb_buckets_and_literal_bytes() {
        assert_eq!(bounds("1KB").unwrap(), (1, 1024));
        assert_eq!(bounds("1.5KB").unwrap(), (1025, 2048));
        assert_eq!(bounds("1mb").unwrap(), (1047553, 1048576));
        assert_eq!(bounds("1KiB").unwrap(), (1024, 1024));
        assert!(matches!(size_rule("<1KB"), Ok(Rule::Size(0, 0))));
        assert!(matches!(size_rule("1KB..3KB"), Ok(Rule::Size(1, 3072))));
        assert!(matches!(
            size_rule("1024..3072"),
            Ok(Rule::Size(1024, 3072))
        ));
    }

    #[test]
    fn query_syntax_and_unicode() {
        let index = sample();
        for (q, want) in [
            ("", 6),
            ("ext:jpg;png", 2),
            ("LAND !2", 1),
            (r#""annual rep" ext:xls"#, 1),
            ("file: !ext:jpg;png", 3),
            ("folder:", 1),
            ("folder:old", 1),
            ("!folder:not_here", 6),
            ("!file:Landscape", 4),
            ("path:Photos !path:old", 1),
            (r"D:\Photos\old\", 1),
            ("D:/Photos/", 3),
            ("*.P?F", 1),
            (r"regex:(?i)landscape.*\.(jpg|png)$", 2),
            ("size:>1MB", 1),
            ("size:>=1.5MiB", 1),
            ("size:128..4KB", 2),
            ("ndbg", 1),
            ("niandubaogao", 1),
            ("报告", 1),
            ("!报告", 5),
            ("'notthere'", 0),
        ] {
            let response = run(&index, json!({"q":q}));
            assert_eq!(response["total"], want, "query={q} {response}");
        }
        assert_eq!(run(&index, json!({"q":"ndbg","pinyin":false}))["total"], 0);
        assert_eq!(run(&index, json!({"q":"test","case":true}))["total"], 0);
        assert_eq!(run(&index, json!({"q":"Photos","path":true}))["total"], 3);
        assert_eq!(
            run(&index, json!({"q":"Annual Report","regex":true}))["total"],
            1
        );
        assert_eq!(run(&index, json!({"q":"[","regex":true}))["type"], "error");
        assert_eq!(run(&index, json!({"q":"size:>xx"}))["type"], "error");
        for (kind, want) in [
            ("image", 2),
            ("code", 1),
            ("document", 2),
            ("file", 5),
            ("folder", 1),
        ] {
            assert_eq!(run(&index, json!({"kind":kind}))["total"], want);
        }
    }

    #[test]
    fn drive_or_subtree_scope_is_independent_of_query_mode() {
        let mut index = sample();
        index.insert(r"D:\PhotosBackup", "other.png", 16, 1, false);
        assert_eq!(run(&index, json!({"scope":"d:\\"}))["total"], 4);
        assert_eq!(run(&index, json!({"scope":"d:/photos/"}))["total"], 3);
        assert_eq!(
            run(
                &index,
                json!({"scope":r"D:\Photos\old","q":r".*\.png$","regex":true})
            )["total"],
            1
        );
        assert_eq!(
            run(&index, json!({"scope":r"C:\","q":"ext:png"}))["total"],
            0
        );
        assert_eq!(
            run(&index, json!({"scope":r"C:\项目","q":"test"}))["total"],
            1
        );
    }

    #[test]
    fn candidates_never_drop_matches_across_blocks_or_unicode_folds() {
        let mut index = Index::default();
        for i in 0..133 {
            let name = [
                "win32.DLL",
                "报告.doc",
                "notes.Dll",
                "a.K",
                "folder.dll",
                "b.k",
                "notes.txt",
                "中a文",
                "a.",
                "noext",
                "Z-8.mp3",
                "start.ſ",
            ][i % 12];
            index.insert(&format!("D:\\{i}"), name, i as u64, 1, i % 12 == 4);
        }
        for q in [
            "*.dll",
            "*.k",
            "*.K",
            "*.s",
            "a.?",
            "ext:",
            "ext:Dll",
            "ext:dll;txt",
            "!ext:txt",
            "file:win",
            "!folder:win",
            "报告",
            "bg",
            "baogao ext:doc",
            "中a",
            "z-8",
            "regex:win.*",
            "path:8",
            "file:*.dll !notes",
        ] {
            for case in [true, false] {
                let filter = Filter::compile(&Query {
                    q: q.into(),
                    case,
                    ..Default::default()
                })
                .unwrap();
                let mut scratch = Scratch {
                    parents: vec![None; filter.rules.len()],
                    ..Default::default()
                };
                let expected = index
                    .entries()
                    .iter()
                    .filter(|e| filter.matches(&index, e, index.name(e), &mut scratch))
                    .count();
                assert_eq!(
                    run(&index, json!({"q":q,"case":case}))["total"],
                    expected,
                    "{q}"
                );
            }
        }
    }

    #[test]
    fn typing_only_reuses_a_proven_subset_of_the_current_index() {
        let mut index = sample();
        for n in 0..128 {
            index.insert("C:\\data", &format!("item-{n}"), n, 0, false);
        }
        let mut cache = SearchCache::default();
        let current = AtomicU64::new(1);
        for q in ["b", "bg", "ba", "bao", "baogao", "ba", "te", "tes", "test"] {
            let request = json!({"id":1,"q":q});
            let response = cache.search(&index, &request, &current).unwrap();
            assert_eq!(response["items"], run(&index, request)["items"], "{q}");
        }
        let mut next = Query {
            q: "test1".into(),
            ..Default::default()
        };
        assert!(cache.narrower(&next, &index).is_some());
        next.path = true;
        assert!(cache.narrower(&next, &index).is_none());
        next.path = false;
        next.regex = true;
        assert!(cache.narrower(&next, &index).is_none());
        next.regex = false;
        index.insert("C:\\data", "test1", 0, 0, false);
        assert!(cache.narrower(&next, &index).is_none());
        assert_eq!(
            cache
                .search(&index, &json!({"id":1,"q":"test1"}), &current)
                .unwrap()["total"],
            1
        );
    }

    #[test]
    fn path_queries_match_across_shared_prefix_separator_and_name() {
        let mut index = Index::default();
        let dir = format!("D:\\{}\\资料\\年度", "test".repeat(15));
        for n in 0..5 {
            index.insert(&dir, &format!("Report{n}.PDF"), 0, 1, false);
        }
        index.insert("D:\\elsewhere", "年度", 0, 1, false);
        assert_eq!(run(&index, json!({"q":r"资料\年度\rep"}))["total"], 5);
        assert_eq!(
            run(&index, json!({"q":r"path:资料\ path:年度 !path:report1"}))["total"],
            4
        );
        assert_eq!(run(&index, json!({"q":"年度","path":true}))["total"], 6);
        assert_eq!(
            run(
                &index,
                json!({"q":r"path:年度\ path:年度\rep path:资料\ path:\Report2"})
            )["total"],
            1
        );
        assert_eq!(run(&index, json!({"scope":dir}))["total"], 5);
        assert_eq!(
            run(&index, json!({"scope":dir.trim_end_matches(r"\年度")}))["total"],
            5
        );
        assert_eq!(
            run(&index, json!({"scope":dir.trim_end_matches("度")}))["total"],
            0
        );
    }

    #[test]
    fn unfiltered_window_crosses_ranks_tracks_edits_and_honors_descending_order() {
        use crate::index::{File, Listing};
        let mut index = Index::default();
        for n in 0..741 {
            let name = [
                "0", "A", "a", "A.7", "aaa", "ab", "b", "Z", "中文", "测试", "😀",
            ][n % 11];
            index.insert(&format!("X:\\{n}"), name, n as u64, n as i64, n % 4 == 0);
        }
        let mut c = SearchCache::default();
        let current = AtomicU64::new(1);
        for round in 0..3 {
            if round == 1 {
                index.reconcile(
                    Listing {
                        dir: r"X:\0".into(),
                        files: vec![],
                    },
                    None,
                );
                index.reconcile(
                    Listing {
                        dir: r"X:\1".into(),
                        files: vec![File {
                            name: "A".into(),
                            folder: true,
                            link: false,
                            size: 1,
                            mtime: 1,
                        }],
                    },
                    None,
                );
            } else if round == 2 {
                index.compact();
            }
            for desc in [false, true] {
                let mut ids: Vec<_> = index
                    .entries()
                    .iter()
                    .enumerate()
                    .filter_map(|(id, e)| (!e.deleted()).then_some(id as u32))
                    .collect();
                ids.sort_by(|&a, &b| Order::Name.compare(&index, a, b));
                if desc {
                    ids.reverse();
                }
                for (offset, limit) in [
                    (0, 0),
                    (0, 1),
                    (53, 101),
                    (600, 75),
                    (150, 120),
                    (10, 500),
                    (713, 100),
                    (740, 2),
                    (741, 2),
                    (0, 8192),
                ] {
                    let reply = c
                        .search(
                            &index,
                            &json!({"id":1,"offset":offset,"limit":limit,"desc":desc}),
                            &current,
                        )
                        .unwrap();
                    assert_eq!(reply["total"], ids.len());
                    let items = reply["items"].as_array().unwrap();
                    assert_eq!(items.len(), ids.len().saturating_sub(offset).min(limit));
                    for (i, item) in items.iter().enumerate() {
                        assert_eq!(
                            item["modified"],
                            index.entries[ids[offset + i] as usize].mtime
                        );
                    }
                }
            }
        }
    }

    #[test]
    fn folders_before_files_when_ordered_by_name() {
        let index = sample();
        let first = run(&index, json!({"sort":"name","limit":2}));
        assert_eq!(first["items"][0]["name"], "old");
        assert_eq!(first["items"][1]["name"], "Annual Report.xls");
        let page = run(&index, json!({"sort":"name","offset":1,"limit":1}));
        assert_eq!(page["items"][0]["name"], "Annual Report.xls");
    }

    #[test]
    fn sorting_and_snapshot_invalidation() {
        let mut index = sample();
        let mut c = SearchCache::default();
        let current = AtomicU64::new(42);
        let request = json!({"id":42,"sort":"size","desc":true,"limit":2});
        let reply = c.search(&index, &request, &current).unwrap();
        assert_eq!(reply["items"][0]["name"], "landscape 2.png");
        assert_eq!(reply["items"][1]["size"], 1048576);
        let page = json!({"id":42,"cmd":"page","offset":4,"limit":500});
        let reply = c.search(&index, &page, &current).unwrap();
        assert_eq!(reply["items"][1]["folder"], true);
        assert_eq!(reply["items"].as_array().unwrap().len(), 2);
        index.insert(r"D:\Photos", "abc", 8, 1, false);
        assert_eq!(c.search(&index, &request, &current).unwrap()["total"], 7);
        current.store(43, Relaxed);
        assert!(c.search(&index, &page, &current).is_none());
        assert_eq!(
            run(&index, json!({"sort":"modified","desc":true}))["items"][0]["modified"],
            500
        );
        assert_eq!(
            run(&index, json!({"sort":"path"}))["items"][0]["dir"],
            r"C:\Work"
        );
        assert_eq!(run(&index, json!({"offset":999}))["items"], json!([]));
    }

    #[test]
    fn metadata_refresh_only_invalidates_dependent_queries() {
        use crate::index::{File, Listing};
        let mut index = Index::default();
        index.insert("X:\\", "a.txt", 1, 0, false);
        let mut names = SearchCache::default();
        let mut sizes = SearchCache::default();
        let mut times = SearchCache::default();
        let token = AtomicU64::new(1);
        let a = json!({"id":1,"q":"a"});
        let b = json!({"id":1,"q":"size:>5"});
        let c = json!({"id":1,"sort":"modified"});
        names.search(&index, &a, &token).unwrap();
        assert_eq!(sizes.search(&index, &b, &token).unwrap()["total"], 0);
        times.search(&index, &c, &token).unwrap();
        let before = names.generation;
        index.reconcile(
            Listing {
                dir: "X:\\".into(),
                files: vec![File {
                    name: "a.txt".into(),
                    size: 8,
                    mtime: 2,
                    folder: false,
                    link: false,
                }],
            },
            None,
        );
        assert_eq!(
            names.search(&index, &a, &token).unwrap()["items"][0]["size"],
            8
        );
        assert_eq!(names.generation, before);
        assert_eq!(sizes.search(&index, &b, &token).unwrap()["total"], 1);
        assert_eq!(
            times.search(&index, &c, &token).unwrap()["items"][0]["modified"],
            2
        );
        assert_ne!(times.generation, before);
    }

    #[test]
    fn deep_unaligned_pages_preserve_global_sort() {
        let mut index = Index::default();
        const N: usize = 155_111;
        for i in 0..N {
            let n = N - 1 - i;
            index.insert(
                r"D:\data",
                &format!("x{n:06}.txt"),
                (n % 13) as u64,
                n as i64,
                false,
            );
        }
        let mut c = SearchCache::default();
        let current = AtomicU64::new(7);
        for desc in [false, true] {
            let first = json!({"id":7,"q":"ext:txt","sort":"name","desc":desc,"limit":100});
            let response = c.search(&index, &first, &current).unwrap();
            assert_eq!(response["total"], N);
            for offset in [
                135_101,
                123,
                1322,
                44_144,
                100_000,
                22_799,
                N - 50,
                0,
                100_000,
            ] {
                let req = json!({"id":7,"cmd":"page","offset":offset,"limit":377});
                let reply = c.search(&index, &req, &current).unwrap();
                let page = reply["items"].as_array().unwrap();
                assert_eq!(page.len(), 377.min(N - offset));
                for (i, r) in page.iter().enumerate() {
                    let n = if desc { N - offset - 1 - i } else { offset + i };
                    assert_eq!(r["name"], format!("x{n:06}.txt"));
                }
            }
        }
    }

    #[test]
    fn radix_groups_preserve_path_and_numeric_order() {
        let mut index = Index::default();
        for n in (0..50_000u32).rev() {
            let mix = n.wrapping_mul(2654435761);
            let dir = format!("D:\\data\\{:02}", mix % 31);
            index.insert(
                &dir,
                &format!("entry{n:05}"),
                65536 + (mix % 4101) as u64,
                1_700_000_000 + (mix % 128) as i64,
                false,
            );
        }
        for sort in ["path", "size", "modified"] {
            let mut expected: Vec<_> = (0..index.entries().len() as u32).collect();
            let order = Order::from(&Query {
                sort: sort.into(),
                ..Default::default()
            });
            expected.sort_unstable_by(|&a, &b| order.compare(&index, b, a));
            let mut c = SearchCache::default();
            let current = AtomicU64::new(1);
            for offset in [0, 29_511, 3_807, 49_800] {
                let response = c
                    .search(
                        &index,
                        &json!({"cmd":"search","id":1,
                    "sort":sort,"desc":true,"offset":offset,"limit":200}),
                        &current,
                    )
                    .unwrap();
                for (i, item) in response["items"].as_array().unwrap().iter().enumerate() {
                    let entry = &index.entries()[expected[offset + i] as usize];
                    assert_eq!(
                        item["name"],
                        index.name(entry),
                        "sort={sort} at row {}",
                        offset + i
                    );
                }
            }
        }
    }

    // Build independent, materialized reference keys only in tests. A unique
    // timestamp per row lets us check even collisions in name and sort key.
    fn check_column_pages(index: &Index, offsets: &[usize]) {
        for sort in ["extension", "type", "stem", "fullpath"] {
            let mut reference = Vec::new();
            for (id, e) in index.entries().iter().enumerate() {
                let name = index.name(e);
                let ext = if e.is_dir() {
                    ""
                } else {
                    std::path::Path::new(name)
                        .extension()
                        .and_then(|s| s.to_str())
                        .unwrap_or("")
                };
                let key = match sort {
                    "fullpath" => index.path(e),
                    "stem" if ext.is_empty() => name.to_owned(),
                    "stem" => name[..name.len() - ext.len() - 1].to_owned(),
                    _ => ext.to_owned(),
                };
                reference.push((
                    sort == "type" && !e.is_dir(),
                    key.to_ascii_lowercase(),
                    name.to_ascii_lowercase(),
                    id,
                ));
            }
            reference.sort_unstable();
            let mut cache = SearchCache::default();
            let current = AtomicU64::new(1);
            for desc in [false, true] {
                if desc {
                    reference.reverse();
                }
                let mut req = json!({"id":1,"sort":sort,"desc":desc,"limit":257});
                for &offset in offsets {
                    req["offset"] = json!(offset);
                    let reply = cache.search(index, &req, &current).unwrap();
                    assert_eq!(reply["total"], reference.len());
                    let items = reply["items"].as_array().unwrap();
                    assert_eq!(items.len(), (reference.len() - offset).min(257));
                    for (i, item) in items.iter().enumerate() {
                        let expected = &index.entries()[reference[offset + i].3];
                        assert_eq!(
                            item["modified"],
                            expected.mtime,
                            "sort={sort}, desc={desc}, row={}, expected {}",
                            offset + i,
                            index.path(expected)
                        );
                    }
                    req["cmd"] = json!("page");
                }
            }
        }
    }

    #[test]
    fn column_sort_dotfiles_directories_and_ties() {
        let mut index = Index::default();
        for (i, (dir, name, folder)) in [
            (r"C:\", "Z", false),
            (r"C:\", ".gitignore", false),
            (r"C:\", "a.txt", false),
            (r"C:\a", "A.TXT", false),
            (r"C:\a", "a.", false),
            (r"C:\a", "a!.txt", false),
            (r"C:\a", ".env.local", false),
            (r"C:\a!", "a", false),
            (r"C:\a\sub", "archive.tar.GZ", false),
            (r"C:\z", "Z.gz", true),
            (r"C:\z", "A.gz", true),
            (r"\\server\share", "文件.文档", false),
            (r"\\server\share", "文件", true),
        ]
        .into_iter()
        .enumerate()
        {
            index.insert(dir, name, 0, i as i64, folder);
        }
        check_column_pages(&index, &[0, 7, 1, 12, 13]);
    }

    #[test]
    fn column_radix_preserves_global_order_at_parent_boundaries() {
        let mut index = Index::default();
        let common = format!("C:\\{}\\base", "共享路径".repeat(9));
        let dirs = [
            common.clone(),
            format!("{common}!"),
            format!("{common}\\sub"),
            r"D:\".into(),
            r"D:\z".into(),
            r"D:\ab".into(),
        ];
        // Each drive, folder-only type group and mixed 't' extension group
        // exceeds the 32K split threshold. Cross 64K to use multiple workers.
        for i in 0..76_000u32 {
            let mix = i.wrapping_mul(2_654_435_761);
            let dir = &dirs[(i / 38_000 * 3 + mix % 3) as usize];
            let folder = i % 2 == 0;
            let suffix = if folder {
                ".Folder"
            } else {
                [".txt", ".TX", ".tab", ".T中", ".TxT"][(mix % 5) as usize]
            };
            let name = format!("x{:04}{suffix}", mix % 4001);
            index.insert(dir, &name, 0, i as i64, folder);
        }
        check_column_pages(&index, &[37_922, 0, 19_451, 69_888, 254, 75_990, 37_922]);
    }

    /// Run explicitly with cargo test --release million_entry_timing -- --ignored --nocapture.
    #[test]
    #[ignore]
    fn million_entry_timing() {
        let mut index = Index::default();
        for i in 0..5_377_246u32 {
            let n = i.wrapping_mul(2654435761);
            let name = if i % 11 == 0 {
                format!("Windows{n:08X}.dll")
            } else if i % 17 == 0 {
                format!("年度报告{n:08X}.pdf")
            } else {
                format!("{n:08X}.dat")
            };
            index.insert(r"C:\Example", &name, n as u64, n as i64, false);
        }
        let mut c = SearchCache::default();
        let current = AtomicU64::new(1);
        for req in [
            json!({"id":1}),
            json!({"cmd":"page","id":1,"offset":1_000_000}),
            json!({"cmd":"page","id":1,"offset":1_000_000}),
            json!({"id":1,"q":"win"}),
            json!({"id":1,"q":"ext:dll"}),
            json!({"id":1,"q":"ndbg"}),
        ] {
            let r = c.search(&index, &req, &current).unwrap();
            println!("{req} = {} hits in {}ms", r["total"], r["ms"]);
        }
    }
}
