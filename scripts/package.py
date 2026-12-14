"""Make a redistributable archive from a NativeAOT publish, without fetching assets."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile

ROOT = Path(__file__).resolve().parents[1]
RID = "linux-x64"
OUT = ROOT / "artifacts"
# An upstream Linux build with 1DS enabled can connect before DisableTelemetryEvents.
# Re-evaluate this pin with tests/integration/offline.py for each runtime upgrade.
ORT_HASH = "1461ef7cc3d9e49982591721683cc3e3a55580aeca9a5254e7aac47b75ee4bab"
FILES = ["recall", "libonnxruntime.so", "libonnxruntime_providers_shared.so", "libe_sqlite3.so", "libtokenizers_proto.so"]


def digest(file):
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def notices(stage):
    packages = {"Microsoft.NETCore.App.Runtime.linux-x64/11.0.0",
                "Microsoft.AspNetCore.App.Runtime.linux-x64/11.0.0",
                "Microsoft.NETCore.App.Runtime.Mono.browser-wasm/11.0.0"}
    folders = set()
    for project, rid in [("Recall", RID), ("Recall.Web", "browser-wasm")]:
        assets = json.loads((ROOT / "src" / project / "obj/project.assets.json").read_text())
        folders.update(Path(k) for k in assets["packageFolders"])
        packages.update(name for name, dep in assets["targets"]["net11.0/" + rid].items()
                        if dep["type"] == "package" and ("runtime" in dep or "native" in dep))
    licenses = stage / "licenses"
    shutil.copytree(ROOT / "licenses", licenses)
    for name in sorted(packages):
        package = next(f / name.lower() for f in folders if (f / name.lower()).exists())
        for file in package.iterdir():
            if file.name.lower().startswith(("license", "licence", "thirdparty", "third-party")):
                shutil.copyfile(file, licenses / (name.split("/")[0] + "-" + file.name))
    (licenses / "packages.txt").write_text("\n".join(sorted(packages)) + "\n")
    for file in ["LICENSE", "README.md", "THIRD-PARTY-NOTICES.md"]:
        shutil.copyfile(ROOT / file, stage / file)


def bundle(stage, work, models, default):
    env = dict(os.environ, RECALL_HOME=str(work / "home"))
    for path in models:
        subprocess.run([stage / "recall", "model", "install", path.resolve()], check=True, env=env, cwd=work)
    if models:
        shutil.move(work / "home/models", stage / "models")
    if default:
        key = default.split("@")
        if len(key) != 2 or any(not k or "/" in k or k in (".", "..") for k in key) or not (stage / "models" / key[0] / key[1]).is_dir():
            raise SystemExit("--default must name a bundled id@revision")
        (stage / "models/default.json").write_text(json.dumps(dict(id=key[0], revision=key[1])) + "\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", action="append", type=Path, default=[], help="Local package directory (repeatable)")
    parser.add_argument("--default", help="Bundled id@revision to select for new databases")
    args = parser.parse_args()
    source = OUT / RID
    if digest(source / "libonnxruntime.so") != ORT_HASH:
        raise SystemExit("Unexpected native ONNX Runtime. Publish into a clean directory and verify offline behavior.")
    with tempfile.TemporaryDirectory(dir=OUT) as tmp:
        work = Path(tmp)
        stage = work / "recall"
        stage.mkdir()
        for name in FILES:
            shutil.copyfile(source / name, stage / name)
            (stage / name).chmod(0o755 if name == "recall" else 0o644)
        web = source / "web"
        if not (web / "index.html").is_file() or not (web / "_framework/blazor.webassembly.js").is_file():
            raise SystemExit("Missing web assets. Run scripts/publish.sh before packaging.")
        shutil.copytree(web, stage / "web")
        notices(stage)
        bundle(stage, work, args.model, args.default)
        archive = OUT / ("recall-" + RID + ("-models" if args.model else "") + ".tar.gz")
        with tarfile.open(work / archive.name, "w:gz", compresslevel=6) as tar:
            tar.add(stage, arcname="recall")
        (work / archive.name).replace(archive)
        archive.with_suffix(".gz.sha256").write_text(f"{digest(archive)}  {archive.name}\n")
        print(archive)


if __name__ == "__main__":
    main()
