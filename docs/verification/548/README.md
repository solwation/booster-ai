# Shared Agent and Model picker (#548)

Neutral headless captures use the existing synthetic terminal and quota data. No
agent CLI, desktop terminal, real account or microphone is opened. The Swedish
and English config files differ only in language; project and account names are
invented.

From the repository root, after a Release build:

```sh
dotnet src/BoosterAI/bin/Release/net10.0/BoosterAI.dll --screenshot /tmp/picker-en.png --config docs/verification/548/neutral-en.json --theme dark --fake-terminal-view --fake-limits --fake-agent-menu --width 1440 --height 900
dotnet src/BoosterAI/bin/Release/net10.0/BoosterAI.dll --screenshot /tmp/terminal-en.png --config docs/verification/548/neutral-en.json --theme dark --fake-terminal-view --fake-limits --width 1440 --height 900
dotnet src/BoosterAI/bin/Release/net10.0/BoosterAI.dll --screenshot /tmp/multi-en.png --config docs/verification/548/neutral-en.json --theme dark --fake-terminal-layout grid-2x2 --fake-limits --width 1440 --height 860
```

The `--fake-agent-menu` and main-page `--fake-agent-list` flags now capture the
shared picker window itself. Use `neutral-sv.json` for Swedish. The picker
includes both known and unknown account quotas, the current selection and model
choices; the narrow-pane test captures keep quota meters on their own row.

`AgentModelPickerTests.ConfirmationAndNarrowPaneRemainReadable` optionally writes
`restart-{sv,en}.png` and `narrow-{sv,en}.png` when
`BOOSTERAI_PICKER_EVIDENCE` names an evidence directory. These tests use an
invented idle tab and never execute its restart.

Focused verification covers detached drafts, atomic agent/account/model apply,
idle and busy confirmation, cancellation, queued restarts, inactive rows,
independent subtabs, missing accounts, model-specific quota, stale tab/session/
CLI/mirror-stream generations, both UI entry points, initial focus and Escape.
Starting tabs must finish first. A running project shell must be closed before
choosing its next Agent; the standalone-shell selector keeps its separate flow.
