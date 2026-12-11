# Hover in every graph (#479)

| Capture | Graphs with hover |
| --- | --- |
| [Usage view, Swedish dark](usage-sv-dark.png) · [English light](usage-en-light.png) | Token histogram (bar, interval and token count) and usage chart (line, a dot per curve, each curve's value) |
| [Resources, Swedish dark](resources-sv-dark.png) · [English light](resources-en-light.png) | Resource histograms CPU, memory, GPU (outlined bar, interval and peak with unit) and the performance sparklines (line, dot and one-line time and value label) |
| [Statistics, Swedish dark](statistics-sv-dark.png) · [English light](statistics-en-light.png) | Token histogram and the quota chart at the right edge (box flipped left) |
| [Status popup, Swedish dark](popup-sv-dark.png) · [English light](popup-en-light.png) | The popup's usage chart |

All readings, accounts and project names are invented. Render with the Release build from the repository root
(`--fake-chart-hover F` sets every visible graph's hover at fraction F of its range):

```sh
app=src/BoosterAI/bin/Release/net10.0/BoosterAI
dir=docs/verification/479
for run in "sv dark" "en light"; do set -- $run
  TZ=Europe/Stockholm "$app" --screenshot "$dir/usage-$1-$2.png" --config "$dir/neutral-$1.json" --theme $2 --width 1100 --height 1050 --fake-usage-view --fake-chart-hover 0.62
  TZ=Europe/Stockholm "$app" --screenshot "$dir/resources-$1-$2.png" --config "$dir/neutral-$1.json" --theme $2 --width 1100 --height 880 --fake-resource-history linux --fake-resources --fake-chart-hover 0.62
  TZ=Europe/Stockholm "$app" --screenshot "$dir/statistics-$1-$2.png" --config "$dir/neutral-$1.json" --theme $2 --width 1100 --height 1050 --fake-account-statistics quota --fake-chart-hover 0.97
  TZ=Europe/Stockholm "$app" --screenshot "$dir/popup-$1-$2.png" --config "$dir/neutral-$1.json" --theme $2 --fake-usage-history --fake-peek 0 --fake-chart-hover 0.4
done
```
