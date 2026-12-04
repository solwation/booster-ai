# #378 Context saved by Close all, offered by Start all

- **Tests:** `dotnet test tests/BoosterAI.Tests` 2459/2459 on Linux (WSL), with the new `ResumeContextTests`:
  - which tabs it applies to;
  - the save turn's digest step runs before `cli-exit`, keeping the turn's exit code;
  - Prepare, Find and Discard (same directory, at most 14 days old, used once);
  - the prompt and that it is never saved in the config;
  - the digest's close-mode header;
  - Start all for Ask (yes, no, unanswered), Always and Never;
  - the question's texts in sv and en;
  - Close all's confirmation bullet and *Stängd · kontext sparad*.
- **Command check:**
  - `--dry-run-close` (`dry-run-close.txt`) prints the save turn with the digest step and the Start all prompt.
  - `--dry-run` with `neutral-sv.json` ran with exit code 0.
  - One real Windows Terminal tab (`wt.exe -w bs-check-378 new-tab … wsl.exe … bash -lic`) printed the Start all prompt through wt's command line unchanged (diff against the expected text: identical) and closed itself.
- **Screenshots** (headless, with the neutral configs here):
  - `resume-sv.png` and `resume-en-dark.png`: `--window resume`.
  - `close-confirm-sv.png`: `--window close --section confirm`, with the new bullet.
  - `close-sv.png`: `--window close`, a row ending as *Stängd · kontext sparad*.
- **Limits:** a real Close all followed by a restart of BoosterAI and Start all with live claude/codex tabs was not run here. The digest script itself is #375's, which is tested with fixture transcripts. A single tab's own Start button does not offer the context.
