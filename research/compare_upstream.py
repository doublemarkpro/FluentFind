"""Build a pinned, source-only fmf-core adapter, run compare.py, then discard the build."""
import argparse
import hashlib
import io
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from urllib.request import urlopen
import zipfile

HERE = Path(__file__).resolve().parent
SOURCE = "https://codeload.github.com/34dipity/find-my-files/zip/refs/tags/v0.1.1"
DIGEST = "7e961663a827799b85cc58d654fc6858aa280413381e74bbe9172bf033bf93c7"
COMMIT = b"fa40144f7c025c960b5b78a05f05bbd6cd6d0bd4"


def build(folder, archive):
    if archive:
        data = archive.read_bytes()
    else:
        with urlopen(SOURCE, timeout=90) as response:
            data = response.read(8 * 1024 * 1024)
    if hashlib.sha256(data).hexdigest() != DIGEST:
        raise RuntimeError("Unexpected source archive hash. Inspect the upstream tag before using it.")
    source = folder / "fmf"
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        if z.comment != COMMIT:
            raise RuntimeError("Unexpected release commit")
        for fn in z.namelist():
            rel = fn.partition("/")[2]
            if not rel.startswith("engine/") or not rel.endswith((".rs", ".lock", ".toml")):
                continue
            target = (source / rel).resolve()
            if not target.is_relative_to(source):
                raise RuntimeError("Unexpected source path")
            if ".cargo" in target.parts:
                continue
            target.parent.mkdir(exist_ok=True, parents=True)
            target.write_bytes(z.read(fn))
    bench = folder / "bench"
    (bench / "src").mkdir(parents=True)
    shutil.copyfile(HERE / "walk_probe.rs", bench / "src/main.rs")
    shutil.copyfile(source / "engine/Cargo.lock", bench / "Cargo.lock")
    (bench / "Cargo.toml").write_text(
        '[package]\nname="walk-compare"\nversion="0.1.0"\nedition="2021"\n'
        '[dependencies]\nfmf-core={path="../fmf/engine/crates/fmf-core"}\n', encoding="utf-8")
    env = dict(os.environ, CARGO_TARGET_DIR=str(folder / "target"),
               CARGO_HOME=str(folder / "cache"), CARGO_HTTP_MULTIPLEXING="false")
    if not shutil.which("cargo"):
        bin_dir = Path.home() / ".rustup/toolchains/stable-x86_64-pc-windows-msvc/bin"
        env["PATH"] = str(bin_dir) + os.pathsep + env["PATH"]
    cargo = shutil.which("cargo", path=env["PATH"])
    if not cargo:
        raise RuntimeError("An installed Rust MSVC toolchain is required")
    subprocess.run([cargo, "fetch", "--target", "x86_64-pc-windows-msvc"],
                   env=env, cwd=bench, check=True)
    subprocess.run([cargo, "build", "--release", "--locked", "--offline", "-j", "4"],
                   env=env, cwd=bench, check=True)
    return folder / "target/release/walk-compare.exe"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source-zip", type=Path, help="previously downloaded official v0.1.1 archive")
    parser.add_argument("--engine", type=Path, required=True, help="locally built fluentfind-engine.exe")
    args = parser.parse_args()
    if not args.engine.is_file():
        parser.error("FluentFind binary missing")
    with tempfile.TemporaryDirectory(prefix="FluentFind-build-") as tmp:
        adapter = build(Path(tmp).resolve(), args.source_zip)
        return subprocess.call([sys.executable, "-X", "utf8", str(HERE / "compare.py"),
                                "--engine", str(args.engine.resolve()), "--fmf", str(adapter)])


if __name__ == "__main__":
    raise SystemExit(main())

