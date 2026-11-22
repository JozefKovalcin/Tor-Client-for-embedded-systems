# Tor Manager for Linux x64

Extract the archive and run `./start-tor-manager` with .NET 11 installed.
The bundled Tor client was built for Ubuntu 24.04 x64. Verify the archive
SHA-256 against the release evidence before extracting. Run
`sha256sum -c manifest.sha256` inside the extracted folder to check the files.

Use **Dashboard** to start and stop Tor, **Peers** to chat over Tor after
pairing, and **Builds** to view and import archives. Import requires the
SHA-256 from the build producer. To switch to an approved runtime, stop Tor
and select the build on the Dashboard.

In **Developer**, choose **Linux x64**, configure the native source and
workspace paths under **Advanced**, then scan the tools. Select **Build and verify**
after confirming compilation. The Windows x64 target requires running
Tor Manager directly on Windows. Embedded Yocto is planned.

Portable archives are in `builds/linux-x64/` and `builds/windows-x64/`. Runtime
approvals stay with the Linux account under
`${XDG_STATE_HOME:-$HOME/.local/state}/tor-manager/runtime-selection/catalogue`.
Approval follows the exact archive bytes on the same computer and account.
Re-import with the producer's SHA-256 after transferring to a different computer.

To package a candidate, restore the locked desktop dependencies, then run
`bash desktop/packaging/pack_linux_release.sh REVIEWED_RUNTIME_DIR NEW_PUBLISH_DIR OUTPUT.tar.gz`
from a clean native Linux checkout. Supply the extracted reviewed Tor archive
including its inventory and licenses.
