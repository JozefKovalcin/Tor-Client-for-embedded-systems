"""Install the reviewed Ubuntu build prerequisite from the system APT cache."""

import hashlib
import json
from pathlib import Path
import platform
import re
import shlex
import stat
import subprocess
import sys


VERSION = "3.1-1build1"
SHA256 = "f6701027304592fe819d219a5ee00d8b56ba4b2a05a7623dd923f1884d595042"
ARCHIVE = Path("/var/cache/apt/archives/gperf_3.1-1build1_amd64.deb")
SOURCE = "https://archive.ubuntu.com/ubuntu/pool/universe/g/gperf/" + ARCHIVE.name
APT = "/usr/bin/apt-get"
PKEXEC = "/usr/bin/pkexec"
OPTIONS = ("--no-download", "--no-remove", "--no-install-recommends",
           "-o", "APT::Get::AllowUnauthenticated=false", "-o", "DPkg::Lock::Timeout=0")
PACKAGE = ("install", f"gperf:amd64={VERSION}")
ENV = {"PATH": "/usr/bin:/bin", "LC_ALL": "C"}
SCOPE_REJECTED = "TOR_MANAGER_APT_SCOPE_REJECTED"

# APT runs the fixed hook while holding its transaction lock, before invoking dpkg.
APT_GUARD = r"""
import hashlib
from pathlib import Path
import stat
import sys

def verify():
    archive = Path(sys.argv[1])
    data = sys.stdin.buffer.read(262145)
    if len(data) > 262144 or not data.startswith(b"VERSION 3\n"):
        return False
    _, separator, actions = data.partition(b"\n\n")
    if not separator:
        return False
    fields = [line.split() for line in actions.decode("ascii").splitlines()]
    expected = ["gperf", "-", "-", "none", "<", "3.1-1build1", "amd64", "foreign"]
    if len(fields) != 2 or any(row[:-1] != expected for row in fields):
        return False
    if {row[-1] for row in fields} != {str(archive), "**CONFIGURE**"}:
        return False
    for part in (archive, *archive.parents):
        info = part.lstat()
        kind = stat.S_ISREG if part == archive else stat.S_ISDIR
        if not kind(info.st_mode) or info.st_uid != 0 or info.st_mode & 0o022:
            return False
    with archive.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest() == sys.argv[2]

try:
    approved = verify()
except (OSError, ValueError):
    approved = False
if not approved:
    sys.exit("TOR_MANAGER_APT_SCOPE_REJECTED")
"""


def check_host_and_cache():
    host = platform.freedesktop_os_release()
    if (host.get("ID"), host.get("VERSION_ID"), platform.machine()) != ("ubuntu", "24.04", "x86_64"):
        raise ValueError("Automatic installation is available on Ubuntu 24.04 x86_64.")
    for command in (APT, PKEXEC, "/usr/bin/python3"):
        try:
            info = Path(command).stat()
        except FileNotFoundError:
            raise ValueError(f"The system executable {command} is missing.") from None
        if info.st_uid != 0 or not stat.S_ISREG(info.st_mode) or info.st_mode & 0o022 or not info.st_mode & 0o111:
            raise ValueError(f"The system executable {command} is not trusted.")
    if ARCHIVE.is_symlink() or not ARCHIVE.is_file():
        raise ValueError(f"The verified local package is required in APT's cache: {ARCHIVE.name}.")
    with ARCHIVE.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != SHA256:
            raise ValueError("The cached package SHA-256 differs from the Ubuntu pin.")


def installation_plan():
    result = {"kind": "ubuntu-install-plan", "packages": [], "approvalSha256": None, "status": "BLOCKED",
              "manualRemedy": "Use Ubuntu's package manager to install gperf from Ubuntu's repositories, then rescan."}
    try:
        check_host_and_cache()
        trial = subprocess.run([APT, "--simulate", *OPTIONS, *PACKAGE], env=ENV, cwd="/", stdin=subprocess.DEVNULL,
                               capture_output=True, text=True, timeout=15, check=False)
        actions = [line for line in trial.stdout.splitlines() if line.startswith(("Inst ", "Conf ", "Remv ", "Purg "))]
        expected = rf"(?:Inst|Conf) gperf(?::amd64)? \({re.escape(VERSION)} Ubuntu:24\.04/noble \[amd64\]\)"
        if trial.returncode != 0 or len(actions) != 2 or {line[:4] for line in actions} != {"Inst", "Conf"} or any(
                not re.fullmatch(expected, line) for line in actions):
            raise ValueError("APT must propose only a new install of the pinned gperf package. Check the installed state and repositories.")
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        result["reason"] = str(error) if isinstance(error, ValueError) else "Could not read the local APT package state."
        return result
    result.update(status="AVAILABLE", packages=[{"package": "gperf", "version": VERSION, "architecture": "amd64",
                  "sourceUrl": SOURCE, "sha256": SHA256}],
                  effects="Installs only gperf from the local APT cache. Requires administrator authentication.")
    result["approvalSha256"] = hashlib.sha256(json.dumps(result, sort_keys=True).encode()).hexdigest()
    return result


def install(approval, cancelled):
    plan = installation_plan()
    if not approval or plan["approvalSha256"] != approval:
        return {"status": "BLOCKED", "exitCode": None, "reason": plan.get("reason", "The installation plan changed. Review it again.")}
    if cancelled.is_set():
        return {"status": "CANCELLED", "exitCode": None, "reason": "Cancelled before administrator authentication."}
    hook = shlex.join(["/usr/bin/python3", "-I", "-B", "-c", APT_GUARD, str(ARCHIVE), SHA256])
    print("[phase] installing approved packages", file=sys.stderr, flush=True)
    try:
        result = subprocess.run([PKEXEC, "--disable-internal-agent", APT, "--assume-yes", *OPTIONS,
                                 "-o", "DPkg::Pre-Install-Pkgs::=" + hook,
                                 "-o", "DPkg::Tools::Options::/usr/bin/python3::Version=3", *PACKAGE],
                                env=ENV, cwd="/", stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                stderr=subprocess.PIPE, text=True, errors="replace", check=False)
    except OSError:
        return {"status": "BLOCKED", "exitCode": None, "reason": "Could not start the system authentication agent."}
    code = result.returncode
    status, reason = {
        0: ("PASS", "APT completed the approved transaction."),
        126: ("CANCELLED", "Administrator authentication was dismissed."),
        127: ("BLOCKED", "Administrator authentication was denied or unavailable."),
    }.get(code, ("FAIL", "APT rejected or could not complete the transaction."))
    if SCOPE_REJECTED in result.stderr:
        status, reason = "BLOCKED", "APT transaction differs from the approved package or digest."
    return {"status": status, "exitCode": code, "reason": reason}
