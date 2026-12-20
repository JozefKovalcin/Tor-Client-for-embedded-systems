# Tor Client for Embedded Systems

[![Validate](https://github.com/JozefKovalcin/Tor-Client-for-embedded-systems/actions/workflows/validate.yml/badge.svg)](https://github.com/JozefKovalcin/Tor-Client-for-embedded-systems/actions/workflows/validate.yml)
![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)

Reproducible **Buildroot** embedded Linux builds, **QEMU** target validation, footprint/performance regression tracking, and a packaged **native Windows x64 Tor Manager** for running minimal Tor clients in constrained environments.

> **Active v2 Preview (`v2-pico-yocto`):** Hardware appliance work targeting PICO-IMX6UL — custom Yocto images, a Go device agent (`device/pico-agent`), and a .NET desktop/CLI manager with pinned-TLS USB pairing (9/9 physical-hardware tests passing on RAM boot; eMMC cold-boot verification in progress) — is published on the [`v2-pico-yocto`](https://github.com/JozefKovalcin/Tor-Client-for-embedded-systems/tree/v2-pico-yocto) branch.

---

## Validated Builds & Measured Results

**Built and tested under Ubuntu WSL2 / QEMU.** Both the Linux x86_64 baseline and constrained embedded Tor profiles execute automated public-network bootstrap and v3 onion regression suites. Physical board qualification is tracked separately from emulated QEMU runs.

- **Measured Linux x86_64 Baselines:** See [measured builds and decisions](reports/measured/2026-11-04/README.md). Production variants strip Python and test tooling and separate immutable system files from writable Tor state.
- **128 MiB RAM & Crypto Compiler Analysis:** The [2026-11-05 performance investigation](reports/performance-2026-11-05/README.md) compares five configurations, isolates compiler-level cryptographic overhead, retains rejected experiments, and records repeated 128 MiB QEMU qualification (**25.88 MiB** boot set including 16 MiB persistent state). The smaller **24.74 MiB** `fulltor-slim` candidate passes 512 MiB comparisons, while the **25.88 MiB** profile remains the qualified choice for 128 MiB throughput preservation.
- **ARMv7 Port (`capacity32`):** The [ARMv7 capacity32 port](reports/arm-2026-11-05/README.md) builds a **38.62 MiB** QEMU boot set with 32 MiB writable Tor state and passes the same public Tor suite. Target hardware candidates and build commands are documented in the [ARM platform shortlist](docs/ARM_PLATFORM.md).
- **Engineering Reports & Roadmap:** See the [technical handover](docs/HANDOFF.md), [engineering roadmap](docs/ROADMAP.md), [executive report package](reports/executive/README.md) (including [Tor_Executive_Report_SK.pdf](reports/executive/Tor_Executive_Report_SK.pdf) with two-PC QEMU validation), and the [2026-11-09 synchronization audit](reports/sync-2026-11-09/README.md).

---

## Native Windows x64 Tor Manager

In addition to the embedded Linux images, the repository includes a self-contained Windows x64 Tor Manager package with bundled Tor binaries:

- **Release & Developer Modes:** Setup, verification, and packaging instructions are documented in [WINDOWS-RELEASE.md](desktop/packaging/WINDOWS-RELEASE.md).
- **MSYS2 UCRT64 Native Build:** See [windows-native/README.md](windows-native/README.md). Running `windows-native/COMPILE.cmd` builds `dist/`; `dist/TEST.cmd` launches PC A/B roles with Tor (`SOCKS` on `9150`) and a local verification server on `8081`.
- **Source Provenance & Evidence:** Source archives are verified against pinned manifests; validation outputs and platform boundaries are recorded in [windows-native/evidence/README.md](windows-native/evidence/README.md).

---

## Reproducible Buildroot & QEMU Workflow (Linux Host)

The reference development target is an **x86_64 QEMU validation image** built with `musl`, `Tor`, `OpenSSL`, `libevent`, `zlib`, `BusyBox`, and an in-guest Python test harness (omitted in stripped production profiles). The image boots a Linux kernel and `ext4` rootfs directly in QEMU (`pc-i440fx-8.2`, QEMU 8.2+).

### 1. Prerequisites (Debian / Ubuntu)

Clone the repository into a Linux path **without spaces** (for example `~/embedded-tor`), reserve at least 40 GiB disk and 6 GiB RAM on the build host, and install build dependencies:

```sh
sudo apt-get update
sudo apt-get install build-essential bc bison flex cpio rsync unzip wget file \
  python3 git patch libncurses-dev libssl-dev qemu-system-x86 shellcheck cmake
python3 scripts/check.py
python3 scripts/check_buildroot.py
```

Buildroot and upstream tarballs are downloaded and verified against pinned SHA-256 digests automatically.

### 2. Record an Immutable Baseline

From a clean committed source tree:

```sh
./scripts/validate.sh --record-baseline --change "Initial working Linux baseline"
```

This builds the image, verifies ELF hardening, boots QEMU, runs two Tor instances through public network bootstrap and end-to-end v3 onion service traffic, records telemetry, and writes `reports/baseline/`. Skipped mandatory checks or dirty trees fail closed without writing a baseline.

### 3. Evaluate Single-Variable Optimizations

```sh
./scripts/validate.sh --change "Describe the single optimization"
python3 scripts/compare.py baseline reports/benchmarks/<run-id>
```

- Exit `0`: `BASELINE` or `ACCEPTED`.
- Exit `1`: `INCOMPLETE`, `REJECTED`, `NON_COMPARABLE`, build failure, or unmet prerequisites.
- Use `python3 scripts/check.py` for fast offline CI checks. Metric definitions, hardware profile extension, and lockfile maintenance are covered in [docs/OPTIMIZATION.md](docs/OPTIMIZATION.md) and [docs/PROGRESS.md](docs/PROGRESS.md).

---

## Generated Artifacts & Continuous Integration

- `reports/latest.md` and `reports/optimization-history.csv` — optimization decision ledger.
- `reports/benchmarks/<run-id>/` — per-run JSON/CSV metrics, resolved Kconfigs, source hashes, and logs.
- `reports/test_results.json` and `reports/test_summary.md` — functional regression results.
- `build/embedded/<profile>/<input-hash>/` — isolated build outputs.

GitHub Actions automatically executes portable checks and Buildroot Kconfig resolution on every push, while full public-network QEMU builds support manual dispatch and self-hosted Linux runners.

---

## License

Released under the [MIT License](LICENSE).
