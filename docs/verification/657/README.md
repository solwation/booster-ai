# #657 close button modes

Rendered headless on Linux (WSL) with `--screenshot` from `neutral-en.json` / `neutral-sv.json`
(the #432 neutral config with `CheckForUpdates` off):

- `settings-general-{en,sv}-{light,dark}.png`: Settings > General with the new *Close button (X)* /
  *Stäng-knappen (X)* picker with no choice in the config, so it shows the Linux default *Quit*
  (*Avsluta*); the Windows default is *Minimize to the taskbar*. On Linux the picker offers
  *Quit* and *Minimize to the taskbar* only; *Hide in the system tray* is listed on Windows.
- `exit-question-{en,sv}-light.png`: the exit question, whose default button follows the setting
  (*Minimize to the taskbar* here; *Minimize to the system tray* in the tray mode on Windows).
