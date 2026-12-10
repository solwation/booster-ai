# WSL distribution package servicing

Neutral headless captures from the Release build on Linux, using the checked-in
invented Atlas/Boreal/Cirrus/Delta configuration. The normal feature is Windows-only.
No capture or automated test refreshes real apt indexes, installs packages, requests
elevation or starts a Windows Terminal window.

```sh
BoosterAI --screenshot packages-sv.png --fake-apt-update stale --fake-wsl-update offer --width 1160 --height 850 --config neutral-sv.json
BoosterAI --screenshot packages-en.png --fake-apt-update available --fake-wsl-update offer --width 1160 --height 850 --theme dark --config neutral-en.json
BoosterAI --screenshot confirm-sv.png --window apt-update --theme dark --config neutral-sv.json
BoosterAI --screenshot confirm-en.png --window apt-update --theme light --config neutral-en.json
BoosterAI --screenshot failed-sv.png --fake-apt-update failed --width 900 --height 700 --theme dark --config neutral-sv.json
```

The main captures distinguish Microsoft's WSL runtime from distribution packages,
including stale/unknown indexes versus verified available upgrades. The confirmation
names the configured distribution, root execution, changed configuration-file
preservation and possible Linux-service restarts. The manual fallback is interactive;
BoosterAI itself never collects a password or automatically restarts a system.

`AptUpdateTests` replace every WSL command, including refresh and upgrade. They cover
fresh/stale/unknown indexes, malformed checks, unsupported/missing distributions,
backoff, Later, JSON cache roundtrip, configuration merging, explicit approval and
decline, pinned distributions, late responses, app/runtime/package mutual exclusion,
locks/network/permission errors, strict refresh failures and passive-check warnings with exit zero, timeout,
cancellation and disposal. Exit tests distinguish a user's close or tray Quit from
an OS/application shutdown or programmatic close. The real process runner retains
its existing process-tree kill and wait in `finally`; Linux timeout additionally
bounds disconnected remote servicing. An interrupted package manager still needs
manual inspection and possibly recovery; no rollback is promised.
