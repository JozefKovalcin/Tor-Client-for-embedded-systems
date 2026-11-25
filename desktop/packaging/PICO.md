# Tor Manager for PICO

Connect the provisioned board to the router with Ethernet and to the PC
with a USB data cable. Open `Tor.Desktop` (`Tor.Desktop.exe` on Windows).
The Board page waits for the USB interface and shows Tor bootstrap. Enter the
one-time code supplied with the board. Open **Peers** to add a contact,
verify its certificate fingerprint and exchange messages.

The CLI uses the same private profile as the GUI. Use either application
for an active Peers session.

```text
tor-manager-cli device status
tor-manager-cli device pair
tor-manager-cli peer add LABEL ONION FINGERPRINT --confirmed
tor-manager-cli peer send LABEL "message"
tor-manager-cli peer listen LABEL
```

On Windows run `tor-manager-cli.exe` from CMD. On Linux run
`./tor-manager-cli` in a terminal. The code for `device pair` is entered
interactively. Compare the contact fingerprint over a trusted channel
before using `--confirmed`. The receiver must have its app listening
for the selected contact. The delivery status is based on the receiver's ACK.

The release targets Windows 11 x64 and Ubuntu 24.04 LTS x64. It includes
the .NET runtime. A Linux desktop needs its normal graphical and system
libraries. Product readiness requires the physical qualification recorded
in the project progress log.
