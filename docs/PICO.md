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

## Preserve the original eMMC before deployment

Boot a temporary Linux system into RAM and confirm that no eMMC partition
is mounted. Identify the board's eMMC and the backup media before copying
the full eMMC user area and both boot areas to the removable media. Record
the byte count and source SHA-256 for each area. Check the backup files
against those hashes, flush writes and unmount the backup media. Keep the
backup local because it contains the original system and its private data.

Verify that the board can enter its USB Serial Download mode and load
SPL and U-Boot into RAM without using eMMC. Boot the temporary Linux
system from that U-Boot and confirm that it can read the backup media
and see the eMMC. The appliance WIC targets the user area. For rollback,
boot that same recovery environment, recheck all backup hashes, confirm
the target capacity, and restore the entire original user-area image to
the unmounted eMMC. Verify the restored bytes against the backup SHA-256
before booting the original system. The saved boot-area images cover
separate damage to those areas.

For the PICO-PI-IMX6UL carrier in the hardware manual, Serial Download
uses J1 pins 1–2 and J4 pins 2–3. Normal eMMC boot uses J1 pins 2–3 and
J4 pins 1–2. Disconnect USB power before moving any shunt and use the
photos on pages 24–25 to verify the two positions. The recovery USB device
is `15a2:007d`. [PICO-PI-IMX6UL hardware manual](https://fccid.io/m/6054623fb8a98bebf1a50e027cb81d0702b9823064f393b06dfd60872fb62bbd.pdf)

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
