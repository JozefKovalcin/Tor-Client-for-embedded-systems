# PICO Tor image and PC clients

## Build

Build as an unprivileged user in a native Linux filesystem. Install the
Yocto host prerequisites and the `repo` launcher. The build script checks
the pinned TechNexion manifest, records all resolved layer revisions and uses
a new output path when the image, agent or build configuration changes.

```sh
bash scripts/build_pico_yocto.sh /home/USER/pico-bsp check
bash scripts/build_pico_yocto.sh /home/USER/pico-bsp
```

The bootstrap check before flash must verify the exact PICO-IMX6UL/PI
Rev. B1 DTB, SPL and U-Boot, removable or recovery boot, and recovery of
the existing eMMC image. A failed bring-up keeps device deployment blocked.
The normal userspace is a read-only SquashFS with a writable `tor-state`
partition. Tor state and board trust use separate private directories on
that partition. Windows and Linux desktop archives are made with
`python3 desktop/packaging/pack_pico_manager.py OUTPUT` on each host.

## Provision a board after boot and recovery have been verified

Use the trusted physical console or the manufacturing environment.
Install the provisioned image on a verified target. Create the persistent
agent directory with the installed `pico-agent` tmpfiles rule. Run
`pico-agent provision /state/pico-agent/device.json` as the `pico-agent`
user. The one-time code printed on that console contains the board
certificate fingerprint and a random secret. Give it only to the device owner.

As root, install `/state/pico-usb.conf` with mode `0600` and assigned
`PICO_USB_VID` and `PICO_USB_PID` values. Keep `/state` owned by root so the
unprivileged agent cannot modify the USB service environment. The USB and
agent units start through systemd.
`1209:0001` is reserved for private tests, is not unique, and requires
`PICO_PRIVATE_USB_TEST=1`. A redistributed unit requires its own
authorized identifiers. [Test PID terms](https://pid.codes/1209/0001/)

The board's Tor control is a local Unix socket authenticated with
SAFECOOKIE. The USB link uses IPv6 link-local and the agent listens on
port 17443 on that link. Pairing consumes the code, keeps the PC
certificate fingerprint in private board state, and pins the board
certificate on the PC. SOCKS and the Onion Service backend bind to
board loopback. Tor creates and retains the v3 private key on the board.

## Test the PC package

Follow [the packaged PC instructions](../desktop/packaging/PICO.md).
For physical v1 acceptance use one provisioned board and a separate
compatible Manager using host-local Tor. Verify delivery ACKs, power loss,
reconnect, address persistence and the existing nine Tor checks.
