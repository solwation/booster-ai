# #288 verification: status reminder and stale status

## What changed

- `bin/boosterai-remind` (POSIX `sh`, written into every session folder next to `bin/boosterai-tab`) and a
  `PostToolUse` hook `boosterai-remind 2>/dev/null || exit 0` in `tabN.claude.json` / `tabN.claude-plain.json`
  of tabs started with the status channel on. After a tool call, when neither `tabN.events` nor `tabN.remind`
  changed within 3 min, it prints `hookSpecificOutput.additionalContext` with the reminder and touches
  `tabN.remind`: at most one reminder per 3 min per tab, nothing typed into the terminal.
- Codex: no reminder (see Limits).
- Main window: a status older than 3 min, or (after 20 s) one that disagrees with the tab's activity, is dimmed
  (faint text, faded icon) with its age at the right; the tooltip says why and the accessible name says
  *stale status*. Blocked and tabs with open questions are never stale.
- `--fake-channel stale-status` screenshot stage; docs in `docs/DETAILS.md` (Tab status channel) and
  `docs/DEVELOPMENT.md`.

## Checks

RUN_RESULTS

## Screenshots (headless, neutral config `neutral-en.json` / `neutral-sv.json`)

`BoosterAI --screenshot <file> --window main --theme light|dark --config neutral-<lang>.json --fake-channel stale-status`

Rows: Atlas *Done* 14 min old (stale, age), Atlas-api *Blocked* 9 min old (never stale, unchanged), Boreal
*Working* 12 min old on a working tab (stale: older than the threshold), Cirrus *Working* 2 min old on an idle
tab (stale: disagrees with the tab).

| | Light | Dark |
| --- | --- | --- |
| sv | `stale-status-sv-light.png` | `stale-status-sv-dark.png` |
| en | `stale-status-en-light.png` | `stale-status-en-dark.png` |

`status-en-light.png` (`--fake-channel status`) for comparison: the current *Working* line on Boreal keeps its
normal look; the 6-minute-old *Done* is now stale.
