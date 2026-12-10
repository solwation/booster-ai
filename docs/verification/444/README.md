# Account usage statistics (#444)

| Capture | Scenario |
| --- | --- |
| [Swedish statistics](statistics-sv.png) | Dark theme with measured token history, model and tab breakdowns, and an unassigned group |
| [English statistics](statistics-en.png) | Light theme with the token report and the account quota chart expanded |
| [English empty report](statistics-empty-en.png) | Light theme with no measured token records in the period |

All responses, counts, quota readings, accounts and project names are invented. Render with the Release build from the repository root.

```sh
app=src/BoosterAI/bin/Release/net10.0/BoosterAI
report=docs/verification/444
TZ=Europe/Stockholm "$app" --screenshot "$report/statistics-sv.png" --config "$report/neutral-sv.json" --theme dark --width 1100 --height 780 --fake-account-statistics codex
TZ=Europe/Stockholm "$app" --screenshot "$report/statistics-en.png" --config "$report/neutral-en.json" --theme light --width 1100 --height 1050 --fake-account-statistics quota
TZ=Europe/Stockholm "$app" --screenshot "$report/statistics-empty-en.png" --config "$report/neutral-en.json" --theme light --width 900 --height 450 --fake-account-statistics empty
```
