# WSL update reminder

Neutral headless captures from the Release build on Linux. No window is shown,
no network call is made and no WSL update is installed. The sample versions,
projects and error text are invented. The UI is Windows-only in normal use;
these switches expose the same view model for headless rendering on either OS.

```sh
BoosterAI --screenshot wsl-update-sv.png --theme dark --width 1100 --height 620 --config neutral-sv.json --fake-wsl-update offer
BoosterAI --screenshot wsl-update-en.png --theme light --width 1100 --height 620 --config neutral-en.json --fake-wsl-update offer
BoosterAI --screenshot wsl-update-failed-sv.png --theme dark --width 900 --height 620 --config neutral-sv.json --fake-wsl-update failed
BoosterAI --screenshot wsl-update-confirm-sv.png --window wsl-update --theme dark --config neutral-sv.json
```

The reminder, its Update now/Later actions, the manual command and all failure
buttons fit at the normal minimum width of 900 pixels. The confirmation explains
saving ongoing WSL work and possible servicing/restart effects; Cancel is the
safe default. No restart, shutdown or elevation is performed by this feature.

Automated `WslUpdateTests` replace both command execution and network lookup.
They verify localized/NUL-containing version output, stable-only releases,
four-part version comparison, daily persistence and Later across a config
round-trip, decline, update exit status plus installed-version verification,
timeout, offline/missing WSL, other platforms, coalescing and cancellation.
