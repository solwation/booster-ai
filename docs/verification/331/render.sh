#!/usr/bin/env bash
# Renders the update bar's phases (#331) headless, Swedish light and English dark. Run from this folder after a Release build.
set -eu
dll=../../../src/BoosterAI/bin/Release/net10.0/BoosterAI.dll
for phase in downloading unknown-size stalled installing restarting failed network done not-applied; do
  dotnet "$dll" --screenshot "update-$phase-light-sv.png" --theme light --config neutral-sv.json --fake-update 0.66.0 --fake-update-phase "$phase" --height 360
  dotnet "$dll" --screenshot "update-$phase-dark-en.png" --theme dark --config neutral-en.json --fake-update 0.66.0 --fake-update-phase "$phase" --height 360
done
