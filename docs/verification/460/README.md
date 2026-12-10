# Tab usage and resource separation (#460)

Neutral examples, rendered with the Release binary at `95d4747`. Both language pairs were inspected. No user log, account directory or running process is read by screenshot mode.

```sh
dotnet build src/BoosterAI -c Release
src/BoosterAI/bin/Release/net10.0/BoosterAI --screenshot docs/verification/460/usage-en.png --config docs/verification/460/neutral-en.json --fake-usage-view 0 --fake-limits --theme dark --width 1160 --height 1100
src/BoosterAI/bin/Release/net10.0/BoosterAI --screenshot docs/verification/460/status-en.png --config docs/verification/460/neutral-en.json --fake-resource-history wsl --fake-resources --theme dark --width 1160 --height 1100
```

The Swedish pair substitutes `-sv` and `--theme light`. `docs/usage-detail.png` is the English Usage image. The Usage image shows selected-model token history and the account's genuine shared quota structure, with no resource sections. Known quota windows explicitly show the remaining percentage; unknown windows and credit balances never receive invented remaining values. Status shows only resource history and live performance gauges. Sample token totals are invented; production uses the same account reader as the bottom agent cards, filtered to an explicit selected model.

Regression coverage: pointer and Enter/Space routes for both columns; back/escape/backspace and restored focus; exclusive visible sections; no token read in Status; model/agent/account changes; independent all-model advanced statistics; reported Fable quota only for a selected Fable model; resource history polling and zoom/fullscreen behavior.
