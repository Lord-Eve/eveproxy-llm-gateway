#!/usr/bin/env python3
"""Formal checks: Lean proofs of the architecture and TLC model checking of the business logic.

    python verification/run.py           # facts, Lean and TLC
    python verification/run.py --lean    # facts and Lean only
    python verification/run.py --tla     # TLC only

Lean: `lake` from PATH is used when it runs the pinned version (elan reads lean/lean-toolchain);
otherwise, on Linux x64, the pinned release is downloaded into verification/.tools after checking
its SHA-256. TLC needs Java 11+ and the pinned tla2tools.jar (downloaded and checked the same way,
or set TLA2TOOLS to a local copy). The pin is a stable release: upstream republishes its prereleases
under the same tag, which would change the jar behind the checksum. Nothing here contacts an upstream
service or reads credentials.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
LEAN_DIR = HERE / "lean"
TLA_DIR = HERE / "tla"
TOOLS = HERE / ".tools"
PINS = json.loads((HERE / "toolchain.json").read_text(encoding="utf-8"))


class CheckFailed(Exception):
    pass


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def download(url: str, expected: str, target: Path) -> Path:
    if target.exists() and sha256(target) == expected:
        return target
    target.parent.mkdir(parents=True, exist_ok=True)
    partial = target.with_suffix(target.suffix + ".part")
    print(f"Downloading {url}")
    with urllib.request.urlopen(url, timeout=120) as response, partial.open("wb") as out:
        shutil.copyfileobj(response, out, 1 << 20)
    actual = sha256(partial)
    if actual != expected:
        partial.unlink()
        raise CheckFailed(f"SHA-256 mismatch for {url}: expected {expected}, got {actual}")
    partial.replace(target)
    return target


def run(command: list[str], cwd: Path, timeout: int = 3600) -> subprocess.CompletedProcess:
    return subprocess.run(command, cwd=cwd, capture_output=True, text=True, encoding="utf-8",
                          errors="replace", timeout=timeout)


# --------------------------------------------------------------------------- tools

def lean_version_of(lake: str) -> str | None:
    try:
        result = run([lake, "env", "lean", "--version"], LEAN_DIR, timeout=600)
    except (OSError, subprocess.TimeoutExpired):
        return None
    match = re.search(r"Lean \(version ([0-9.]+)", result.stdout)
    return match.group(1) if match else None


def find_lake() -> str:
    wanted = PINS["lean"]["version"]
    candidates = [os.environ.get("LAKE"), shutil.which("lake")]
    for lake in filter(None, candidates):
        if lean_version_of(lake) == wanted:
            return lake
    machine = platform.machine().lower()
    key = {("Linux", "x86_64"): "linux-x64", ("Linux", "amd64"): "linux-x64"}.get((platform.system(), machine))
    pin = PINS["lean"]["downloads"].get(key or "")
    if pin is None:
        raise CheckFailed(f"Lean {wanted} not found. Install elan (https://lean-lang.org/install), "
                          "which reads verification/lean/lean-toolchain, or set LAKE.")
    home = TOOLS / f"lean-{wanted}-{key}"
    lake = home / "bin" / "lake"
    if not lake.exists():
        archive = download(pin["url"], pin["sha256"], TOOLS / Path(pin["url"]).name)
        staging = TOOLS / f".extract-{os.getpid()}"
        shutil.rmtree(staging, ignore_errors=True)
        with zipfile.ZipFile(archive) as bundle:
            for info in bundle.infolist():
                extracted = Path(bundle.extract(info, staging))
                mode = (info.external_attr >> 16) & 0o777
                if mode:
                    extracted.chmod(mode)
        roots = [p for p in staging.iterdir() if p.is_dir()]
        if len(roots) != 1:
            raise CheckFailed("Unexpected Lean archive layout.")
        shutil.rmtree(home, ignore_errors=True)
        roots[0].replace(home)
        shutil.rmtree(staging, ignore_errors=True)
    if lean_version_of(str(lake)) != wanted:
        raise CheckFailed(f"The downloaded Lean is not version {wanted}.")
    return str(lake)


def find_tla2tools() -> Path:
    pin = PINS["tla2tools"]
    if os.environ.get("TLA2TOOLS"):
        jar = Path(os.environ["TLA2TOOLS"])
        if sha256(jar) != pin["sha256"]:
            raise CheckFailed(f"TLA2TOOLS={jar} is not tla2tools {pin['version']} (SHA-256 mismatch).")
        return jar
    return download(pin["url"], pin["sha256"], TOOLS / f"tla2tools-{pin['version']}.jar")


def find_java() -> str:
    home = os.environ.get("JAVA_HOME")
    java = str(Path(home) / "bin" / "java") if home else shutil.which("java")
    if not java:
        raise CheckFailed("Java 11 or newer is required for TLC.")
    return java


# --------------------------------------------------------------------------- checks

def check_facts() -> None:
    result = run([sys.executable, str(HERE / "extract_architecture.py"), "--check"], HERE.parent)
    sys.stdout.write(result.stdout)
    if result.returncode != 0:
        raise CheckFailed(result.stderr.strip() or "architecture facts are stale")


FORBIDDEN = re.compile(r"\b(sorry|admit|native_decide)\b")


def check_lean() -> int:
    sources = sorted(LEAN_DIR.rglob("*.lean"))
    sources = [s for s in sources if ".lake" not in s.parts]
    for source in sources:
        for number, line in enumerate(source.read_text(encoding="utf-8").splitlines(), 1):
            if FORBIDDEN.search(line.split("--")[0]):
                raise CheckFailed(f"{source.relative_to(HERE)}:{number}: unchecked proof step is not allowed")
    lake = find_lake()
    started = time.monotonic()
    result = run([lake, "build", "--wfail"], LEAN_DIR)
    if result.returncode != 0:
        sys.stdout.write(result.stdout[-20000:])
        sys.stderr.write(result.stderr[-5000:])
        raise CheckFailed("Lean build failed")
    theorems = sum(len(re.findall(r"^theorem ", s.read_text(encoding="utf-8"), re.M)) for s in sources)
    conformance = len(re.findall(r"^theorem ", (LEAN_DIR / "EveProxy" / "Conformance.lean").read_text(encoding="utf-8"), re.M))
    print(f"PASS: Lean {PINS['lean']['version']} checked {theorems} theorems, {conformance} of them against "
          f"the extracted code facts ({time.monotonic() - started:.0f}s)")
    return theorems


def spec_for(config: Path) -> Path:
    specs = sorted((p for p in TLA_DIR.glob("*.tla") if config.stem.startswith(p.stem)), key=lambda p: -len(p.stem))
    if not specs:
        raise CheckFailed(f"No specification for {config.name}")
    return specs[0]


def check_tla() -> int:
    jar, java = find_tla2tools(), find_java()
    configs = sorted(TLA_DIR.glob("*.cfg"))
    if not configs:
        raise CheckFailed("No TLC configurations found.")
    failures = []
    for config in configs:
        spec = spec_for(config)
        first = config.read_text(encoding="utf-8").splitlines()[0]
        expect = re.search(r"EXPECT: (\w+) is violated", first)
        with tempfile.TemporaryDirectory(prefix="tlc-") as work:
            started = time.monotonic()
            # TLC 1.7 writes trace-explorer specs only when asked (-generateSpecTE), so nothing lands beside the models.
            result = run([java, "-XX:+UseParallelGC", "-cp", str(jar), "tlc2.TLC", "-workers", "auto",
                          "-metadir", str(Path(work) / "states"),
                          "-config", str(config), str(spec)], Path(work))
            elapsed = time.monotonic() - started
        output = result.stdout
        states = re.findall(r"([\d,]+) distinct states found", output)
        count = states[-1] if states else "?"
        violated = re.findall(r"Error: (?:Invariant|Action property) (\w+) is violated", output)
        if expect:
            if expect.group(1) in violated:
                print(f"PASS: {config.stem} violates {expect.group(1)} as expected")
            else:
                failures.append(config.stem)
                print(f"FAIL: {config.stem} was expected to violate {expect.group(1)}\n{output[-4000:]}")
        elif result.returncode == 0 and "No error has been found" in output:
            print(f"PASS: {config.stem}: all properties hold ({count} distinct states, {elapsed:.0f}s)")
        else:
            failures.append(config.stem)
            print(f"FAIL: {config.stem}\n{output[-8000:]}")
    if failures:
        raise CheckFailed("TLC: " + ", ".join(failures))
    return len(configs)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--lean", action="store_true", help="only the extracted facts and the Lean proofs")
    parser.add_argument("--tla", action="store_true", help="only TLC model checking")
    args = parser.parse_args()
    both = not args.lean and not args.tla
    try:
        theorems = models = 0
        if args.lean or both:
            check_facts()
            theorems = check_lean()
        if args.tla or both:
            models = check_tla()
    except (CheckFailed, OSError, subprocess.TimeoutExpired) as error:
        print(f"FAIL: formal checks: {error}", file=sys.stderr)
        return 1
    parts = ([f"{theorems} Lean theorems"] if theorems else []) + ([f"{models} TLC models"] if models else [])
    print("PASS: formal checks (" + ", ".join(parts) + ")")
    return 0


if __name__ == "__main__":
    sys.exit(main())
