# WSL and apt live progress (#458)

The eight PNGs show each independent servicing row in Swedish and English, light and dark. They were rendered headlessly at 1100×850 with invented Atlas/Boreal projects and Ubuntu as the example distribution, and visually inspected. The output is synthetic; no WSL command, apt command, browser or visible window was launched. Each image shows only one servicing operation, preserving the real mutual exclusion.

Reproduce with a neutral config containing `Language` (`sv` or `en`), `CheckForUpdates: false`, `AutoUpdateClis: false`, `WslDistro: "Ubuntu"` and invented project tabs:

```sh
dotnet run --project src/BoosterAI -c Release -- \
  --screenshot docs/verification/458/apt-en-light.png --theme light \
  --config /tmp/neutral-en.json --fake-apt-update upgrading --width 1100 --height 850
```

Replace `--fake-apt-update upgrading` with `--fake-wsl-update updating` for the runtime row. Change the theme/config language for the other images. Normal main-window screenshots are unchanged because the progress surface appears only during or after explicitly approved servicing.

Verification covers split ANSI/OSC, CR/CRLF and partial lines, bounded multi-megabyte stdout/stderr with retained apt diagnostics, throttled publication, observed apt phases, WSL version verification, streaming before completion, failure/timeout preservation, disposal/cancellation and joined process cleanup. Headless UI input checks hover without focus changes, keyboard pin/Esc, automatic following and preserving a user's scrolled-up position. Existing confirmation, pinned-distribution and three-way servicing exclusion checks remain in the focused set. Process-pipe tests use only harmless `/bin/sh`/`printf`/`sleep` scripts. The opt-in real WSL transport test remains skipped.

The phase indicator is deliberately indeterminate: these commands have no reliable overall percentage. Runtime download/install is one command; its output remains visible before the separate installed-version verification phase.
