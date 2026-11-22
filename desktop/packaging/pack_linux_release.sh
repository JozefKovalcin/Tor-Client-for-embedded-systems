#!/bin/bash
set -euo pipefail

if [[ $# != 3 ]]; then
    echo "Usage: bash desktop/packaging/pack_linux_release.sh REVIEWED_RUNTIME_DIR PUBLISH_DIR OUTPUT.tar.gz" >&2
    exit 2
fi

repo=$(cd -- "$(dirname -- "$0")/../.." && pwd -P)
runtime=$(realpath -e -- "$1")
publish=$(realpath -m -- "$2")
output=$(realpath -m -- "$3")
if [[ -e "$publish" || -e "$output" ]]; then
    echo "Use fresh publish and output paths." >&2
    exit 2
fi
if [[ $(uname -sm) != 'Linux x86_64' || -n $(git -C "$repo" status --porcelain) ]]; then
    echo "Package from a clean Linux x64 checkout." >&2
    exit 2
fi

cd -- "$repo"
dotnet publish desktop/Tor.Desktop/Tor.Desktop.csproj -c Release --no-restore --no-self-contained \
    -p:DebugType=None -p:DebugSymbols=false -o "$publish/app"
python3 -B - "$runtime" "$publish" <<'PY'
import hashlib
import json
from pathlib import Path
import shutil
import sys
from scripts.native_linux.packaging import scoped_file

source, release = map(Path, sys.argv[1:])
inventory = scoped_file(source, "runtime-inventory.json").read_bytes()
rows = json.loads(inventory)["files"]
paths = {"bin/tor", *(f"licenses/{package}-LICENSE.txt" for package in
    ("tor", "libevent", "openssl", "zlib", "libseccomp"))}
if {row["destinationRef"] for row in rows} != paths or len(rows) != len(paths):
    raise SystemExit("Unexpected Linux runtime inventory")
target = release / "app/tor-runtime"
for row in rows:
    name = row["destinationRef"]
    content = scoped_file(source, name).read_bytes()
    digest = hashlib.sha256(content).hexdigest()
    if len(content) != row["bytes"] or digest != row["sha256"]:
        raise SystemExit("Linux runtime does not match its inventory")
    if name == "bin/tor" and digest != "6c4c0f0d85e3b8802c97c79f3ee55a0332802ceb8890103f07cd2035e771a886":
        raise SystemExit("Linux runtime does not match the bundled executable pin")
    destination = target / name
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_bytes(content)
    if name == "bin/tor":
        destination.chmod(0o755)
(target / "runtime-inventory.json").write_bytes(inventory)
for directory in (release / "app/runtimes").iterdir():
    if directory.is_dir() and directory.name not in {"linux", "linux-x64", "unix", "any", "base"}:
        shutil.rmtree(directory)
PY
mkdir -p -- "$publish/builds/windows-x64" "$publish/builds/linux-x64"
cp -- "$repo/desktop/packaging/LINUX-RELEASE.md" "$publish/README.md"
printf '1\n' > "$publish/tor-manager.layout"
cat > "$publish/start-tor-manager" <<'SH'
#!/bin/sh
set -eu
root=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd -P)
exec dotnet "$root/app/Tor.Desktop.dll" "$@"
SH
chmod +x -- "$publish/start-tor-manager"
(
    cd -- "$publish"
    find app -type f -print0 | sort -z | xargs -0 sha256sum > manifest.sha256
    sha256sum README.md tor-manager.layout start-tor-manager >> manifest.sha256
)
pending=$(mktemp -- "$(dirname -- "$output")/.manager-archive.XXXXXXXX")
trap 'rm -f -- "$pending"' EXIT
tar -C "$publish" -czf "$pending" app builds README.md tor-manager.layout start-tor-manager manifest.sha256
tar -C "$publish" -dzf "$pending"
ln -- "$pending" "$output"
sha256sum "$output"
