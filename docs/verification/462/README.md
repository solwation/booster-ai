# Agent card statistics (#462)

All responses, counts, quota readings, accounts and project names in these captures are invented. The account page includes all logged models initially and explains its local source and recent period even when no response counts are available.

| Capture | Scenario |
| --- | --- |
| [Swedish statistics](statistics-sv.png) | Dark theme with several measured models and tab matches |
| [English statistics](statistics-en.png) | Light theme with several measured models and tab matches |
| [Swedish empty history](statistics-empty-sv.png) | The recent period has no measured successful responses; source explanation remains visible |
| [English empty history](statistics-empty-en.png) | Empty history stays distinct from a source read error |

Render with the Release build from the repository root:

```sh
app=src/BoosterAI/bin/Release/net10.0/BoosterAI
report=docs/verification/462
TZ=Europe/Stockholm "$app" --screenshot "$report/statistics-sv.png" --config "$report/neutral-sv.json" --theme dark --width 1100 --height 830 --fake-account-statistics codex
TZ=Europe/Stockholm "$app" --screenshot "$report/statistics-en.png" --config "$report/neutral-en.json" --theme light --width 1100 --height 830 --fake-account-statistics codex
TZ=Europe/Stockholm "$app" --screenshot "$report/statistics-empty-sv.png" --config "$report/neutral-sv.json" --theme dark --width 950 --height 500 --fake-account-statistics empty
TZ=Europe/Stockholm "$app" --screenshot "$report/statistics-empty-en.png" --config "$report/neutral-en.json" --theme light --width 950 --height 500 --fake-account-statistics empty
```
