"""Linux Developer adapter. The executor still owns build validation and cancellation."""
import argparse
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import sys
import tempfile
import threading
import time

from . import executor, install, packaging, preflight


RUN_ID = re.compile(r"run-[0-9a-f]{32}")
PIN_FILES = ("config/native-linux/v1.json", "config/dependencies/manifest-v1.json",
             "config/sources.lock.json", "windows-native/source-manifest.json",
             *(f"config/upstream/{name}.hash" for name in ("tor", "libopenssl", "libevent", "libzlib", "libseccomp")))


def dependency_remedies(plan):
    packages = {name: name for name in ("python3", "gcc", "make", "perl", "tar", "patch", "pkg-config", "bash", "git", "gperf")}
    packages.update(dict.fromkeys(("ld", "ar", "ranlib", "strip"), "binutils"))
    packages["gcc-target"] = "gcc"
    remedies = {"native-tool-" + tool: f"Ubuntu package: {package}. Rescan after installation."
                for tool, package in packages.items()}
    remedies["native-tool-gperf"] += " Use Prepare installation plan when the reviewed archive is in the APT cache."
    remedies.update(dict.fromkeys(("native-os", "native-architecture", "native-distroid", "native-distroversion",
                                  "native-libcname", "native-libcversion"), "Use Ubuntu 24.04 x86_64 with glibc 2.39."))
    remedies.update({
        "native-libc-headers": "Ubuntu package: libc6-dev.",
        "native-paths": "Select a local checkout, private existing build directory, and source cache using absolute paths without spaces.",
        "native-ramavailablebytes": "Increase available host memory and rerun preflight.",
        "native-diskfreebytes": "Select a build directory on a volume with sufficient free space.",
        "source-provenance": "Select a clean, committed checkout that matches the Manager's source and policy pins.",
    })
    for stage in plan["stages"]:
        if source := stage.get("source"):
            remedies["source-" + source["name"]] = (
                f"Place {source['archive']} in the selected source archive directory. SHA-256 {source['sha256']}.")
    for row in plan["checks"]:
        if row["id"].startswith("system-library-"):
            remedies[row["id"]] = "Optional system probe. The native build uses the pinned source archive."
    return remedies


def read_ref(run, name):
    digest = packaging.stable_bytes(packaging.scoped_file(run, name), 65).decode("ascii").strip()
    if not preflight.SHA256.fullmatch(digest):
        raise ValueError("Invalid saved build result digest")
    return digest


def manifest_at(run):
    raw = packaging.stable_bytes(packaging.scoped_file(run, "build-manifest.json"), packaging.MAX_MANIFEST_BYTES)
    return hashlib.sha256(raw).hexdigest(), json.loads(raw)


def list_builds(workspace):
    rows = []
    for run in workspace.iterdir():
        if not RUN_ID.fullmatch(run.name):
            continue
        try:
            digest, manifest = manifest_at(run)
            status = manifest["status"]
            if status == "PASS" and read_ref(run, "manager-build.sha256") != digest:
                raise ValueError("Build record changed")
            smoke = run / "manager-smoke.sha256"
            rows.append({"id": run.name, "state": "BUILT" if status == "PASS" else status,
                         "startedAtUtc": manifest["startedAtUtc"],
                         "version": next(item["version"] for item in manifest["inputs"]["sources"] if item["name"] == "tor"),
                         "profile": "native-linux", "path": str(run / "prefix/bin/tor"),
                         "smokeState": "PASS" if smoke.exists() and read_ref(run, smoke.name) == digest else "NOT RUN",
                         "buildManifestSha256": digest, "outputs": manifest["outputs"]})
        except (OSError, ValueError, TypeError, KeyError, StopIteration):
            rows.append({"id": run.name, "state": "UNVERIFIED"})
    return {"builds": sorted(rows, key=lambda row: (row.get("startedAtUtc", ""), row["id"]), reverse=True)}


def smoke(run, digest, source, cancel):
    plan = packaging.package_plan(run, digest, root=source)
    pin = plan["files"][0]
    binary = packaging.stable_bytes(packaging.scoped_file(run, pin["sourceRef"]), packaging.MAX_ELF_BYTES)
    if hashlib.sha256(binary).hexdigest() != pin["sha256"]:
        raise ValueError("The verified Tor executable changed before launch")
    with tempfile.TemporaryDirectory(prefix="smoke-", dir=run) as scratch:
        private = Path(scratch)
        tor = private / "tor"
        tor.write_bytes(binary)
        tor.chmod(0o700)
        pid_file = private / "pid"
        port_file = private / "control-port"
        cookie_file = private / "control-cookie"
        config = private / "torrc"
        config.write_text("# Offline smoke defaults\n", encoding="ascii")
        environment = {"PATH": "/usr/bin:/bin", "HOME": str(private), "LC_ALL": "C"}
        common = [str(tor), "--defaults-torrc", str(config), "-f", str(config),
                  "--DataDirectory", str(private / "state"), "--PidFile", str(pid_file),
                  "--RunAsDaemon", "0", "--DisableNetwork", "1", "--SocksPort", "0",
                  "--ControlPort", "127.0.0.1:auto", "--ControlPortWriteToFile", str(port_file),
                  "--CookieAuthentication", "1", "--CookieAuthFile", str(cookie_file),
                  "--CookieAuthFileGroupReadable", "0", "--SafeLogging", "1",
                  "--__OwningControllerProcess", str(os.getpid())]
        version = subprocess.check_output([str(tor), "--version"], cwd=private, env=environment, timeout=10,
                                          text=True).splitlines()[0]
        subprocess.run([*common, "--verify-config"], cwd=private, env=environment, timeout=10, check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        if cancel.is_set():
            raise InterruptedError("Offline launch cancelled")
        with subprocess.Popen(common, cwd=private, env=environment, stdout=subprocess.DEVNULL,
                              stderr=subprocess.DEVNULL) as process:
            try:
                deadline = time.monotonic() + 15
                while not (pid_file.exists() and port_file.exists() and cookie_file.exists()
                           and cookie_file.stat().st_size == 32):
                    if process.poll() is not None or time.monotonic() >= deadline:
                        raise ValueError("Verified Tor did not start offline")
                    if cancel.wait(0.05):
                        raise InterruptedError("Offline launch cancelled")
                if pid_file.read_text().strip() != str(process.pid) or process.poll() is not None:
                    raise ValueError("Offline PID evidence differs from the owned process")
                endpoint = re.fullmatch(r"PORT=127\.0\.0\.1:([0-9]{1,5})", port_file.read_text().strip())
                if endpoint is None or not 1 <= int(endpoint[1]) <= 65535:
                    raise ValueError("No private loopback Control endpoint was published")
                stat = cookie_file.lstat()
                if cookie_file.is_symlink() or stat.st_uid != os.geteuid() or stat.st_mode & 0o077:
                    raise ValueError("Offline Tor cookie is not private")
                with socket.create_connection(("127.0.0.1", int(endpoint[1])), timeout=5) as control, \
                        control.makefile("rb") as response:
                    nonce = os.urandom(32)
                    control.sendall(b"AUTHCHALLENGE SAFECOOKIE " + nonce.hex().encode("ascii") + b"\r\n")
                    challenge = re.fullmatch(rb"250 AUTHCHALLENGE SERVERHASH=([0-9A-Fa-f]{64}) "
                                             rb"SERVERNONCE=([0-9A-Fa-f]{64})\r\n", response.readline(256))
                    if challenge is None:
                        raise ValueError("Offline Tor did not offer SAFECOOKIE authentication")
                    payload = cookie_file.read_bytes() + nonce + bytes.fromhex(challenge[2].decode("ascii"))
                    server = hmac.digest(b"Tor safe cookie authentication server-to-controller hash", payload, "sha256")
                    if not hmac.compare_digest(server, bytes.fromhex(challenge[1].decode("ascii"))):
                        raise ValueError("Offline Tor did not prove ownership of the private cookie")
                    client = hmac.digest(b"Tor safe cookie authentication controller-to-server hash", payload, "sha256")
                    control.sendall(b"AUTHENTICATE " + client.hex().encode("ascii") + b"\r\n")
                    if response.readline(128) != b"250 OK\r\n":
                        raise ValueError("Offline Tor rejected SAFECOOKIE authentication")
                    control.sendall(b"SIGNAL SHUTDOWN\r\n")
                    if response.readline(128) != b"250 OK\r\n":
                        raise ValueError("Offline Tor did not confirm shutdown")
                process.wait(timeout=5)
            finally:
                if process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        raise
            if process.returncode != 0:
                raise ValueError(f"Offline Tor exited with code {process.returncode}")
    marker = run / "manager-smoke.sha256"
    if marker.exists():
        if read_ref(run, marker.name) != digest:
            raise ValueError("Saved smoke result belongs to a different build")
    else:
        with marker.open("x", encoding="ascii") as file:
            file.write(digest + "\n")
    return {"version": version, "exitCode": 0, "status": "PASS"}


def operation(args, cancelled):
    if args.action == "plan-install":
        return install.installation_plan()
    if args.action == "install":
        return install.install(args.approval, cancelled)
    source, workspace = Path(args.source), Path(args.workspace)
    if not source.is_absolute() or not workspace.is_absolute():
        raise ValueError("Use absolute native Linux paths")
    for name in PIN_FILES:
        path = packaging.scoped_file(source, name)
        if packaging.stable_bytes(path, 1024 * 1024) != (preflight.ROOT / name).read_bytes():
            raise ValueError("The selected checkout differs from the Manager's Linux policy or source pins")
    with executor._open_workspace_parent(workspace):
        if args.action == "list":
            return list_builds(workspace)
        if not RUN_ID.fullmatch(args.run):
            raise ValueError("Expected a Manager build ID")
        run = workspace / args.run
        if args.action == "scan":
            result = executor.execution_plan(str(source), str(run), args.cache, root=source)
            result["remedies"] = dependency_remedies(result["preflight"])
            return result
        if args.action == "build":
            result = executor.execute_build(str(source), str(run), args.cache, approved_input_sha256=args.approval,
                                            cancellation=cancelled, root=source,
                                            observe=lambda row: print(row["phase"] + " · " + row["state"], file=sys.stderr, flush=True))
            if result["status"] == "PASS":
                with (run / "manager-build.sha256").open("x", encoding="ascii") as output:
                    output.write(manifest_at(run)[0] + "\n")
            return {"status": result["status"], "path": str(run)}
        digest = read_ref(run, "manager-build.sha256")
        if args.action == "smoke":
            return smoke(run, digest, source, cancelled)
        if read_ref(run, "manager-smoke.sha256") != digest:
            raise ValueError("Run the offline smoke test on this exact build before exporting")
        return packaging.create_archive(run, digest, workspace / (args.run + "-tor.tar.gz"), root=source)["packageArtifact"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("scan", "build", "list", "smoke", "export", "plan-install", "install"))
    for name in ("source", "workspace", "cache", "run", "approval"):
        parser.add_argument("--" + name, default="")
    args = parser.parse_args()
    cancelled = threading.Event()

    def watch_parent():
        os.read(sys.stdin.fileno(), 1)
        cancelled.set()

    threading.Thread(target=watch_parent, daemon=True).start()
    try:
        print(json.dumps(operation(args, cancelled), ensure_ascii=True, allow_nan=False))
        return 0
    except (OSError, ValueError, TypeError, KeyError, subprocess.SubprocessError) as error:
        print(type(error).__name__ + ": " + str(error), file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
