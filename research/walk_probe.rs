//! Test-only adapter for Find My Files' folder scanner. No NTFS volume or service access.
use fmf_core::{query, scan::walk::walk_scan};
use std::{io::{self, BufRead, Write}, path::PathBuf, time::Instant};

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let dir = PathBuf::from(std::env::args_os().nth(1).ok_or("missing fixture")?);
    let root = dir.canonicalize()?;
    let temp = std::env::temp_dir().canonicalize()?;
    if !root.starts_with(&temp)
        || root.file_name().is_none_or(|s| s != "synthetic")
        || !root.parent().and_then(|p| p.file_name()).is_some_and(|p| p.to_string_lossy().starts_with("FluentFind-lab-"))
    {
        return Err("expected an isolated synthetic directory".into());
    }
    let start = Instant::now();
    let (index, stats) = walk_scan(&[dir.to_str().ok_or("fixture encoding")?.to_owned()], &[]);
    let mut out = io::stdout().lock();
    writeln!(out, "{}\t{}\t{:.4}", stats.files, stats.walk_read_errors, start.elapsed().as_secs_f64() * 1e3)?;
    out.flush()?;
    let opt = query::QueryOptions { include_hidden_system: true, ..Default::default() };
    for line in io::stdin().lock().lines() {
        let line = line?;
        let mut fields = line.split('\t');
        let text = fields.next().ok_or("query")?;
        let offset: usize = fields.next().ok_or("offset")?.parse()?;
        let limit: usize = fields.next().ok_or("limit")?.parse()?;
        let t = Instant::now();
        let ast = query::parse(text)?;
        let compiled = query::compile(&ast, opt.case, &query::WindowsLocalResolver)?;
        let (results, _) = query::search(&index, &compiled, &opt);
        let ms = t.elapsed().as_secs_f64() * 1e3;
        write!(out, "{}\t{:.5}", results.ids.len(), ms)?;
        for &id in results.ids.iter().skip(offset).take(limit) {
            write!(out, "\t{}", std::str::from_utf8(index.name(id))?)?;
        }
        writeln!(out)?;
        out.flush()?;
    }
    Ok(())
}
