# Maintenance output pin state (#463)

These neutral screenshots were rendered and inspected from source revision `ddac8b2` using its Release build. They show invented WSL maintenance output; no WSL check, update or package servicing ran. The layout and text are unchanged; interaction regressions verify that Start, Reset and a replacement data context do not inherit an earlier operation's pinned state. Existing hover, focus, Escape and scroll behavior remains covered.

```sh
src/BoosterAI/bin/Release/net10.0/BoosterAI --screenshot docs/verification/463/output-sv.png --config docs/verification/463/neutral-sv.json --fake-wsl-update updating --theme light --width 1100 --height 850
src/BoosterAI/bin/Release/net10.0/BoosterAI --screenshot docs/verification/463/output-en.png --config docs/verification/463/neutral-en.json --fake-wsl-update updating --theme dark --width 1100 --height 850
```
