# WSL maintenance restart

Neutral headless images, generated with the Release build. No WSL update, shutdown,
terminal process or agent was started for these images. Both languages were inspected:
confirmation, cancellable waiting and partial startup recovery with retry.

```sh
BoosterAI --screenshot confirm-sv.png --window maintenance-restart --config neutral-sv.json
BoosterAI --screenshot waiting-sv.png --fake-maintenance-restart waiting --config neutral-sv.json
BoosterAI --screenshot result-sv.png --fake-maintenance-restart partial --config neutral-sv.json
```

Use `neutral-en.json` and `-en.png` for the English versions.

Regression coverage uses fake servicing/stop/start/probe, synthetic per-track session
metadata and isolated `/proc`/rollout fixtures. It covers distinct same-directory
conversation UUIDs, a final CPU/log/question check, activity during capture, cancellation
while saving, closure during waiting, partial agent/shell failures, retry without
another shutdown or duplicate launch, unchanged native panes/focus and disposal.
