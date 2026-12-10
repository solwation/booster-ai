# Inactive terminal pane dimming (#457)

Inactive terminal content blends 12% toward the current theme's terminal background.
The pane's header and focus frame stay unchanged. Hovering anywhere over the pane,
including its header, fades the shade to zero in 120 ms; leaving restores it if the
pane is still inactive. The active pane and single-pane view remain clear.
The shade does not participate in hit testing or keyboard focus.

## Visual checks

Inspected all four neutral `layout-{light,dark}-{sv,en}.png` images: the upper-left
pane is active, other panes have a subtle reduction in contrast, and content stays
readable in both themes. Active header and outline remain distinct. The expanded
layout menu in `../../terminal-layout-menu.png` remains unaffected. Updated that
image and `../../terminal-layouts.png`, used by the README and website.

Reproduce from the repository root after a Release build:

```sh
dotnet src/BoosterAI/bin/Release/net10.0/BoosterAI.dll \
  --screenshot docs/verification/457/layout-light-sv.png \
  --theme light --config docs/verification/457/neutral-sv.json \
  --fake-terminal-layout grid-2x2 --fake-limits --fake-channel status \
  --width 1440 --height 860
```

Substitute theme and config for the other three images. The representative English
dark layout uses the same command; add `--fake-layout-menu` for the menu image.
No shell, real terminal window, browser or desktop focus change is involved.

## Interaction checks

`TerminalPaneDimmingTests` uses real headless pointer movement, clicks and Ctrl+Tab
in both themes. It checks active/inactive opacity, header hover without focus
changes, intermediate enter/leave opacity, reversal during a transition without
jumping to either endpoint, clicks and keyboard choosing the focused pane, active
pane clarity after pointer leave, and a switch to the single-pane layout followed
by pointer enter/leave. Original 120 ms duration is asserted; test-local transitions
are stretched to one second to expose intermediate frames reliably on a busy host.
The new tests start no processes. Existing full-suite tests cover terminal selection,
header menus, questions and layout behavior.

Windows CI and release delivery belong to the integrating conductor. No native
Windows desktop interaction is claimed by this worker.

## Results

- `dotnet build src/BoosterAI -c Release`: passed, 0 warnings, 0 errors.
- Focused dimming interaction tests: 2 passed, 0 failed (both themes).
- `dotnet test tests/BoosterAI.Tests`: 2,947 passed, 3 skipped, 0 failed;
  2,950 total, approximately 6.9 minutes. The skips require Windows transports.
- `git diff --check`: passed.

The first full-suite runner received SIGTERM before producing a result, matching a
previous host runner interruption. The final complete run used an isolated Python
supervisor, a 900-second limit, and cleanup restricted to that runner's descendants.
It exited 0 with a complete TRX result. No production change was needed for the
runner interruption. Initial timing assertions missed intermediate frames on this
host; stretching only the test-local transition exposed both directions and reversal.

Review also tightened the interaction test fixture to dispose its `MainViewModel`
when each case ends, including failure paths. The two focused cases passed again
after that fixture-only correction; production code is unchanged from the full run.
