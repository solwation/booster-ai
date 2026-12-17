# #615 Windows Terminal command check

- **Windows Terminal: passed** (run by the conductor at integration on 2026-12-17). Portable Windows Terminal 1.25.3131.0 ran on a private desktop with the foreground window unchanged, using [CommandCheck](CommandCheck/Program.cs) built with Windows .NET 10 from a copy of main `856ef732`.
- The real tracked script for a claude tab on Standard Modell and effort contains no `;`. A neutral fake `claude` first on PATH recorded `CLAUDE_CODE_EFFORT_LEVEL=auto` and the arguments `--dangerously-skip-permissions --model default --settings <session>/tab1.claude.json`. The terminal was closed afterwards.
- Result: [windows-command.json](windows-command.json).
