# Resource history (#445)

| Capture | Scenario |
| --- | --- |
| [Swedish resource history](resources-sv.png) | Dark theme with whole-WSL GPU readings and a break between runs |
| [English resource history](resources-en.png) | Light theme with CPU and memory readings and unavailable GPU measurements |

Project names and readings are invented. Render with the Release build from the repository root.

```sh
app=src/BoosterAI/bin/Release/net10.0/BoosterAI
report=docs/verification/445
TZ=Europe/Stockholm "$app" --screenshot "$report/resources-sv.png" --config "$report/neutral-sv.json" --theme dark --width 1000 --height 680 --fake-resource-history wsl
TZ=Europe/Stockholm "$app" --screenshot "$report/resources-en.png" --config "$report/neutral-en.json" --theme light --width 1000 --height 680 --fake-resource-history unknown
```
