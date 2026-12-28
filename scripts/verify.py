"""Verify packaged Linux distributions in temporary read-only installations."""
import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile

ROOT = Path(__file__).resolve().parents[1]


@contextmanager
def installed(name):
    archive = ROOT / "artifacts" / name
    with archive.open("rb") as f:
        if hashlib.file_digest(f, "sha256").hexdigest() != archive.with_name(name + ".sha256").read_text().split()[0]:
            raise SystemExit(f"Archive checksum mismatch for {name}")
    with tempfile.TemporaryDirectory() as tmp:
        work = Path(tmp)
        with tarfile.open(archive) as tar:
            tar.extractall(work, filter="data")
        install = work / "recall"
        if (install / "web").exists():
            raise SystemExit(f"Unexpected external web assets in {name}")
        for asset in ["recall", "LICENSE", "THIRD-PARTY-NOTICES.md", "licenses/packages.txt",
                      "licenses/FluentUI.txt",
                      "licenses/Microsoft.FluentUI.AspNetCore.Components.lib.module.js.LEGAL.txt"]:
            if not (install / asset).is_file():
                raise SystemExit(f"Missing {asset} in {name}")
        try:
            for p in install.rglob("*"):
                p.chmod(p.stat().st_mode & ~0o222)
            install.chmod(0o555)
            yield install
        finally:
            install.chmod(0o755)
            for p in install.rglob("*"):
                if p.is_dir():
                    p.chmod(0o755)


def verify_bundle(browser):
    with installed("recall-linux-x64-models.tar.gz") as install:
        work = install.parent
        env = dict(os.environ, RECALL_HOME=str(work / "user"))

        def cli(*args):
            data = subprocess.check_output([install / "recall", *args, "--json"], env=env, cwd=work, timeout=90)
            return json.loads(data)

        cli("collection", "create", "wiki")
        models = cli("model", "list")
        if not models or any(m["source"] != "bundled" or not m["compatible"] for m in models):
            raise SystemExit("Expected valid bundled models")
        for model in models:
            if not (Path(model["directory"]) / "LICENSE").stat().st_size:
                raise SystemExit("Missing model license")
        default = install / "models/default.json"
        selected = [m["key"] for m in models if m["active"]]
        if default.exists():
            key = json.loads(default.read_text())
            if selected != [key["id"] + "@" + key["revision"]]:
                raise SystemExit("First use did not select the bundled default")
        elif selected:
            raise SystemExit("Unexpected initial model selection")
        else:
            cli("model", "use", models[0]["key"])

        text = "Sessions expire after 30 minutes of inactivity."
        file = work / "guide.txt"
        file.write_text(text)
        cli("add", "wiki", file.name)
        file.unlink()
        reply = cli("search", "wiki", "How long are sessions?")
        if reply["mode"] != "hybrid" or not reply["results"] or reply["results"][0]["content"] != text:
            raise SystemExit(f"Unexpected offline hybrid response {reply}")
        print("Verified bundled model selection and offline hybrid search.", flush=True)
        env["RECALL_BIN"] = str(install / "recall")
        suite = ROOT / "tests/integration"
        subprocess.run([sys.executable, suite / "web.py", "-v", "Hosting.test_site", "Reads.test_profile"],
                       env=env, cwd=work, check=True)
        if browser:
            subprocess.run([sys.executable, suite / "browser.py", "-v", "Browser.test_profile"],
                           env=env, cwd=work, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--full", action="store_true", help="Include real model, upgrade and strace checks")
    parser.add_argument("--benchmark", action="store_true", help="Benchmark keyword, both E5 revisions and Qwen3 if installed")
    parser.add_argument("--bundle", action="store_true", help="Also verify the optional archive containing local models")
    parser.add_argument("--browser", action="store_true", help="Run Playwright using Chromium by default, or Firefox with RECALL_TEST_BROWSER=firefox")
    args = parser.parse_args()
    full = args.full or args.benchmark
    if full and not os.environ.get("RECALL_TEST_MODELS"):
        parser.error("set RECALL_TEST_MODELS to the parent of multilingual-e5-small containing both catalog revisions")
    if args.bundle:
        verify_bundle(args.browser)
    with installed("recall-linux-x64.tar.gz") as install:
        env = dict(os.environ, RECALL_BIN=str(install / "recall"))
        if full:
            env["RECALL_TEST_MODELS"] = str(Path(env["RECALL_TEST_MODELS"]).resolve())
        else:
            env.pop("RECALL_TEST_MODELS", None)
        cases = ["cli", "progress", "archives", "mcp", "recovery", "web"]
        if args.browser:
            cases.append("browser")
            if os.environ.get("RECALL_TEST_AXE"):
                cases.append("accessibility")
        if full:
            cases += ["models", "distribution", "offline"]
        for test in cases:
            subprocess.run([sys.executable, ROOT / "tests/integration" / (test + ".py"), "-v"],
                           env=env, cwd=install.parent, check=True)
        if args.benchmark:
            profiles = ["keyword", "int8-v1", "fp32-v1"]
            qwen = "qwen3-embedding-0.6b@int8-v1"
            package = Path(env["RECALL_TEST_MODELS"]).joinpath(*qwen.split("@"))
            if package.exists():
                profiles.append(qwen)
            else:
                print(f"Skipping benchmark {qwen}: no package at {package}", flush=True)
            for profile in profiles:
                subprocess.run([sys.executable, ROOT / "tests/benchmark/run.py", profile],
                               env=env, cwd=install.parent, check=True)


if __name__ == "__main__":
    main()
