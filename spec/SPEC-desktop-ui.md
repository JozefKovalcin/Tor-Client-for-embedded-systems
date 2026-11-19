# Tor Manager desktop interface

Implements the approved desktop UI scope in the project capability map.
Use the existing Avalonia shell as the reference for navigation, command
availability and labels. Apply the same presentation on Windows and Linux.

- Put the connection diagram first on the live Dashboard. Distinguish the
  local authenticated process, Tor circuit and authenticated remote session.
  Give each stage an icon and a textual state. The peer stage only lights up
  for an authenticated connection. Keep Demo explicitly marked.
- Keep Start, Stop and runtime verification next to the diagram. Keep
  runtime details, errors, task outcome and SOCKS controls discoverable.
- Give navigation and frequent actions consistent icons with text labels.
  Support light and dark appearance, visible keyboard focus and scrolling
  within the supported minimum window size.
- Show the exact bootstrap percentage when reported. Keep determinate task
  progress when a total exists. Show the active phase and an indeterminate
  bar during Developer operations without a reported total. Keep the
  current result and available cancellation next to the progress.

Source changes belong in `desktop/Tor.Desktop`. Use the existing command
bindings and state projections. Add coverage for the status projections
where the existing fixtures can exercise them. Run `python3 scripts/check.py`
on Windows and Ubuntu 24.04. Open the compiled app to check focus, scaling,
both themes, the live Dashboard and Developer pages at desktop widths.

The scope is presentation and verification of the existing PolicyKit path.
Preserve the native build recipes, package approval gate, public Tor
protocol and private state format.
