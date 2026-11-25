#!/usr/bin/env python3
"""Publish the board Manager and CLI together with their .NET runtime."""

import argparse
import hashlib
import json
from pathlib import Path
import platform
import shutil
import subprocess


def digest(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def publish(project, destination, rid):
    subprocess.run(
        [
            "dotnet", "publish", str(project), "-c", "Release", "-r", rid,
            "--self-contained", "true", "--nologo",
            "-p:DebugType=None", "-p:DebugSymbols=false", "-o", str(destination),
        ],
        cwd=project.parent.parent,
        check=True,
    )


def merge(source, package):
    for path in source.rglob("*"):
        if not path.is_file():
            continue
        dest = package / path.relative_to(source)
        dest.parent.mkdir(parents=True, exist_ok=True)
        if dest.exists():
            if digest(path) != digest(dest):
                raise ValueError(f"Publish outputs disagree for {dest.relative_to(package)}")
        else:
            shutil.copy2(path, dest)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="fresh output directory")
    args = parser.parse_args()
    target = {"Windows": "win-x64", "Linux": "linux-x64"}.get(platform.system())
    if target is None or platform.machine().lower() not in {"amd64", "x86_64"}:
        parser.error("Build on a Windows or Linux x64 host.")
    out = args.output.resolve()
    out.mkdir(parents=True)
    desktop = Path(__file__).resolve().parents[1]
    staged = out / "TorManager-PICO"
    staged.mkdir()
    for project in ("Tor.Desktop", "Tor.Cli"):
        target_project = desktop / project / (project + ".csproj")
        output = out / project
        publish(target_project, output, target)
        merge(output, staged)
    (staged / "pico-board.mode").write_text("1\n", encoding="ascii")
    shutil.copy2(desktop / "packaging" / "PICO.md", staged / "README.md")
    files = {path.relative_to(staged).as_posix(): digest(path)
             for path in sorted(staged.rglob("*")) if path.is_file()}
    manifest = {"target": target, "sha256": files}
    (staged / "pico-manager.sha256.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    archive = shutil.make_archive(str(out / f"TorManager-PICO-{target}"),
                                  "zip" if target == "win-x64" else "gztar",
                                  root_dir=out, base_dir=staged.name)
    print(f"{digest(Path(archive))}  {archive}")


if __name__ == "__main__":
    main()
