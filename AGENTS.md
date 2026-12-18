# Agent entry point

BoosterAI is an Avalonia (.NET 10) desktop app that opens working tabs with an AI CLI
in each, on Windows (Windows Terminal + WSL) and Linux, with an unsigned macOS preview
([macOS preview](docs/DEVELOPMENT.md#macos-preview-unsigned)). See [README.md](README.md).

The icon's source is `assets/boosterai*.svg`; regenerate `assets/boosterai.png`,
`.ico` and `.icns` with `dotnet run --project tools/IconRender`, never by editing them directly.

Read and follow [.orchestra/project.md](.orchestra/project.md): issues, labels,
verification, Windows install and delivery to `main`. For Windows SDK setup and
test prerequisites, see [Development](docs/DEVELOPMENT.md#build-from-source). At conductor startup,
always review and import a newer stable Orchestra release per the project policy without asking.
Tests that start shells or tab scripts must leave no process behind: wait for them, kill
leftovers with `Kill(entireProcessTree: true)` in `finally`, and in tab-lib.sh never pass
`$BASHPID` on a line ending in `&` (it expands in the background child, not the caller).
The user writes Swedish; reply in Swedish. Code, comments and docs are English; UI text is Swedish.

UI glossary (one word per concept, never "tabb" or "LLM" for the agent): Swedish **Agent** (claude, codex ...), **Modell**, **Flik**, **Underflik** (plural underflikar); English Agent, Model, Tab, Subtab. Counted nouns use `Loc.FormatCount` with `.one`/`.other` keys.

Apply the core's [chat intake](.orchestra/shared/ORCHESTRA.md#turn-chat-requests-into-work)
to change requests: create or reuse issues and resolve them within the requested
scope, even when no run is active or a previous idle watch ended. Reuse an active
conductor and respect explicit deferrals; scoped requests do not enable queue timers.

When the user writes `/orkester` or `$orkester`, run the orchestra for the requested
scope through [.claude/commands/orkester.md](.claude/commands/orkester.md) (Claude) or
[.agents/skills/orkester/SKILL.md](.agents/skills/orkester/SKILL.md) (Codex and others).
Finished worker handoffs follow the shared
[integration procedure](.orchestra/shared/ORCHESTRA.md#handoff-for-integration):
keep their owner and evidence while waiting, without an active worker slot.
Reading or maintaining these files does not start an unattended queue session.

**Release only when the backlog is empty**, in or outside an orchestra session: if your work
closes the last open work issue (nothing open but #1, counting issues other sessions hold) and
user-facing commits exist after the latest tag, tag the next version yourself per
[Releasing](.orchestra/project.md#releasing). No one else is guaranteed to be waiting to do it.
While any other work issue is open, do not release, even when your own queue is empty.
