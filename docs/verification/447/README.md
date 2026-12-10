# Stable status popup actions (#447)

[English status and usage history](pinned-status-en.png) and [Swedish status with a quota reset action](pinned-reset-sv.png) use invented tabs and account readings.

The regression test opens the pinned status popup by keyboard and presses **Usage and history** with the pointer. The first resource reading adds a live row before the pointer releases at the same position. Before the fix the release missed the moved button. The test checks both placement sides, normal focus traversal, and an off-button release that cancels the gesture. It also checks a narrower status cell when the restart control appears on the row. Terminal menu and modal confirmation tests use pointer press and release as well. They open the restart dialog with the restart button or by choosing a new model in the terminal header, then check that the dialog retains focus and queues one restart after a live tab update.

```sh
app=src/BoosterAI/bin/Release/net10.0/BoosterAI
report=docs/verification/447
"$app" --screenshot "$report/pinned-status-en.png" --config docs/verification/439/neutral-en.json --theme light --fake-peek-pinned 0 --fake-resources --fake-usage-history
"$app" --screenshot "$report/pinned-reset-sv.png" --config docs/verification/439/neutral-sv.json --theme dark --fake-peek-pinned 1 --fake-credits reset --fake-usage-history
```
