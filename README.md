<p align="center"><img src="assets/boosterai.png" alt="BoosterAI icon" width="128"></p>

# BoosterAI

Start your whole working day with one click: BoosterAI opens every project you work on as a dedicated terminal tab with an AI coding CLI (`claude`, `codex`, `agy`, `aider`, `interpreter`, or `openhands`) already running. Work directly inside BoosterAI's embedded terminal view (single pane or 2–6 pane layouts), pick models and accounts per tab to balance your token budget, see each agent's status and plan limits without switching windows, and automate your daily multi-agent workflow on Windows and Linux.

🌐 **Website & Interactive Previews:** **[Browse screenshots](https://solwation.github.io/booster-ai/#screenshots)**<br>
📦 **Download:** **[Latest Release (Windows & Linux)](https://github.com/solwation/booster-ai/releases/latest)**  
✨ **What's new:** **[Release history with screenshots](https://solwation.github.io/booster-ai/releases.html)**

![The BoosterAI start window](docs/screenshot-dark.png)

<details>
<summary>Preview the embedded CLI view &amp; 4-pane (2×2) layout</summary>

![BoosterAI 4-pane 2x2 embedded terminal layout](docs/terminal-layouts.png)

![BoosterAI embedded CLI terminal view](docs/terminal-cli.png)

</details>

<details>
<summary>Preview account statistics, resource history and standalone shells</summary>

![Measured tokens per account, model and working-folder tab](docs/releases/0.98.0/statistics-en.png)

![Recent CPU, memory and GPU readings](docs/releases/0.98.0/linked-resources-en.png)

![A standalone shell beside a project agent pane](docs/releases/0.87.0/shell-en.png)

</details>

## Highlights

- **One click, all your workspaces:** Opens each repository in its own color-coded tab in the right directory. Add subtabs sharing a folder for multi-agent workflows from a row's **⋯** menu; a project and its subtabs show as one colour-tinted group, and a tab that has not been opened yet (such as a new subtab) starts on its own from its row (▷) into the open terminal window; while tabs run, ticking a tab starts it there too and unticking closes it. **Hide unchecked**, left of Settings, hides the rows you have not ticked (a running tab and the project row of a shown subtab always stay); it is off by default and remembered. On Windows, terminal tabs follow the row order: a tab opened later lands at its row's place, and reordering rows moves the open tabs ([details](docs/DETAILS.md#terminal-tab-order)).
- **Model control & context handover:** Pick a model per tab. For Claude, an optional advisor model (`--advisor`; Opus or Fable) is one setting for every Claude tab and subtab in Settings → AI agents → Claude, whatever the account; it is sent only beside a Sonnet or Haiku model so the cost is not doubled, and *off* (the default) also disables a saved Claude advisor ([details](docs/DETAILS.md#multiple-tabs-for-one-project)). Interactive Claude, Codex and Aider tabs can resume after a model change when no other tab shares their CLI and folder; when switching agent, account or model without keeping the conversation, BoosterAI can hand over a short context digest to the new agent — including previous and new agent, account, model, previous quota and estimated remaining quota/context window tokens so the new agent can tell a switch happened if the old one paused on quota exhaustion (Ask, Always or Never in Settings → General; see the [conversation limits](docs/DETAILS.md#multiple-tabs-for-one-project)).
- **Agent overview:** Recognize each CLI by its icon; manage installation, permissions and context in separate settings sections. Choosing a permission alias asks for confirmation at once, and *Done* asks before discarding unsaved context or memory-limit changes. [Details](docs/DETAILS.md#agent-versions-and-permission-modes)
- **Quota signals for the orchestra:** A running tab can receive a checkpoint warning. BoosterAI keeps confirmed quota pauses and recovery in a local event feed that survives tab closure and app restarts. [Quota lifecycle](docs/DETAILS.md#quota-lifecycle).
- **Several accounts:** Keep a private and a work login for Claude Code (`CLAUDE_CONFIG_DIR`) or Codex (`CODEX_HOME`). Add accounts and log in to each in Settings → AI agents, where every account, the default one too, shows whether it is logged in and how much of its 5-hour and weekly limits (and Codex credits, or a Claude spend limit in dollars, optionally also shown in SEK, EUR or another currency) it has used, as far as the agent has reported it locally (on the main page each Claude, Codex or AGY row's Usage column shows two meters, 5 hours on top and the week below, each with a clock or calendar icon and its own used percentage (*62%*), in the warning colour from 80 % with a warning icon in the Agent box; the open Agent list is a roster of the installed agents, grouped per agent with a divider line between agents, that shows each account's windows with used share and reset time, credits or spend limit, login status, how many tabs use it and which entry has used the least, and a tab's status popup shows both windows in a small table with the used percentage, a meter and the reset time); the default account can be renamed (for example *Private*). On the main page the Agent, Model and Start command boxes show only their value until you point at or focus them, which keeps the list calm. Agent and account are chosen in one **Agent** box, and a small label after the agent shows which account a tab uses (visible in the picture above). Selecting Fable on a Claude tab switches its weekly meter to the account’s Fable quota. The status popup shows the Fable quota and the shared weekly quota together. [How accounts work](docs/DETAILS.md#accounts-per-agent).
- **Context budgets:** Choose Off, Clear when idle or Summarize in Memory and context → Context. Summarize offers Auto or Manual budgets; the illustrated Auto guide explains model capacity and task reserves. Tune individual agents in Manual. [How budgets work](docs/DETAILS.md#auto-compaction-budgets).
- **Local models:** Open Settings → AI agents → **Local models** to compare downloadable models, get a hardware-based starting suggestion and download a chosen model through a local Ollama server. Agent programs and model downloads have separate interfaces. Existing exact-model assessment remains available on the agent pages. [Evidence and limits](docs/DETAILS.md#local-model-hardware-advice).
- **Status Peek:** The narrow Status column shows each tab as a coloured dot (with the used plan share *62%* when the agent has no usage meters, or *!* on an error), and the Usage column beside it shows the 5-hour and weekly meters with their percentages on every row, so project names get the room. Hover the dot for a compact popup with the status, current load and five minutes of CPU, memory and available GPU history, or hover the meters for the agent, its account and the account's plan limits (for Codex also its remaining resets), ending in a chart of the account's usage over time (5 hours, week and, where present, Fable or spend limit) with dashed lines where a tab on it started and its pace in the last hour against its normal ([details](docs/DETAILS.md#usage-history)); click the dot to see only the tab's CPU, memory and GPU readings for the last 1, 5 or 30 minutes, or click the meters for measured tokens of the tab's selected agent/model and the account's reported quotas and history (up to 14 days). Enter/Space on either column opens its respective view, and the status dot and meters in a terminal pane's header open the same views. Hover any graph there (or move along it with the arrow keys) to mark the position and read the absolute values with units. Use **Back**, Esc or Backspace to return ([resource history](docs/DETAILS.md#resource-history), [usage detail view](docs/DETAILS.md#usage-detail-view)) &mdash; never break focus to check if an agent is done. A tab whose processes use the CPU while its agent waits (a build, a test run) shows *Working* instead of *Idle*, the dot of a working tab sits inside a turning arc, a slow quarter, a half or a fast three quarters by how hard its processes work, and Claude, Codex and AGY tabs can report live status lines and answerable questions via the [tab status channel](docs/DETAILS.md#tab-status-channel). Clicking a live tab's row (or pressing Enter on it) opens it in BoosterAI's embedded terminal view (or switches Windows Terminal when *Show the WSL window behind BoosterAI* is enabled). When a Claude tab stops at a permission prompt, its row gets a fuchsia *!* badge and *Waiting for approval*, with one notification per prompt whose click goes to the tab ([details](docs/DETAILS.md#waiting-for-approval)). The row of the tab that has the keyboard focus in the terminal gets an accent tint, outline and left bar, and *You're typing…* follows its name while you type there ([details](docs/DETAILS.md#active-tab-and-typing)). When a plan window passes a chosen share used (95 % by default, Settings → General), a non-modal bar at the top says which agent, account and window, without taking focus. Under the tab list, when there is room, one box per available agent and configured account shows its quotas, even when no tab uses it (5 h, week, Fable, credits) as meters with when each resets (*resets in 2h 35m (13:20)*) and today's part as the meter's last segment in its own colour, and marks the least used one ([details](docs/DETAILS.md#accounts-per-agent)).
- **Account usage statistics:** Open a usage card beneath the tab list to explore measured Claude or Codex tokens over time. The chart opens with separate **Input** and **Output** lines. Select **Bars** to stack them by time bucket. Filter by period, model, token direction and tab matched by its working folder. The page works with zero running tabs. Account quota history appears directly beneath the token chart. Choose which quota windows appear, or click a status dot to filter resource history by CPU, memory or GPU. [Details](docs/DETAILS.md#account-usage-statistics).
- **Terminal inside BoosterAI & multi-pane layouts:** Click a running tab's project name to read and type in its agent right in BoosterAI's window, live, in BoosterAI's light or dark colours (a real terminal emulator: colours, full-screen programs, wide characters, scrollback, copy and paste, images included; during startup or restart a calm BoosterAI logo splash shows instead of an error). Use the **Layout** dropdown to view 1, 2 (side by side or stacked), 3 (1 + 2), 4 (2×2) or 6 (3×2) running tabs simultaneously (plus portrait-screen layouts: 3 or 4 stacked, 2×3 and 2×4), with a clear top bar and window zoom controls (`− 100 % +`) centred in it — each pane with its own quiet hover-only tab picker (swap running tabs, pick **Empty pane**, or pick an inactive tab below the divider to tick and start it directly into that pane), quiet agent/account/model menu (`Ctrl+Shift+A`), **↻** restart button, **Clear / Summarize** controls for supported agents, including Codex (even on a busy tab: wait until idle or interrupt now), mini usage meters and live agent status line with a compact clickable `[?] There is a question` flyout indicator so open questions from Claude, Codex and AGY keep full terminal height. Inactive panes are subtly dimmed; hovering over a pane smoothly restores its clarity without moving keyboard focus. The active pane and a single pane always stay clear. Multi-pane layouts remember which tab sat in each pane across reopen and restart, and automatically adapt to window size and zoom without overwriting your saved preference (when the window grows and more tabs run than the layout holds, it switches to a layout that shows more of them, landscape or portrait by the window's shape). Ctrl+click a printed HTTP/HTTPS link to open it in your default browser (Windows browser for WSL panes), including links wrapped across rows and the OSC 8 hyperlinks Codex prints (also markdown links that show only their text); while Ctrl is held every such link in the pane is underlined and the pointer over one becomes a hand. Every key goes to the focused agent, Esc included; **Back** or `Ctrl+Shift+W` returns, `Ctrl+Tab` (`Ctrl+PgUp`/`PgDn`) switches tabs in 1-pane mode (with the main page in the cycle) or moves focus between panes in multi-pane mode, and `F1` or `?` opens the keyboard shortcuts flyout. On Windows the WSL window is a ghost that never shows: every way of showing a tab opens it here (Settings → Memory and context → WSL & environment → *Show the WSL window behind BoosterAI* brings Windows Terminal back). Quitting asks while tabs run, offering to minimize to the system tray instead; *Quit* saves and closes the tabs and their window. [Details](docs/DETAILS.md#terminal-view-in-boosterai) Choose **Terminal** in a pane’s tab picker for a shell at home (WSL, CMD or PowerShell on Windows, Bash on Linux).
- **Start commands:** Start each tab with `/orkester` or one of your own commands: the **Start command** list shows the slash commands, skills and workflows found for the tab's agent and folder (project, user and plugin), with optional arguments and **Run once** (both in the row menu) for any of them. [Details](docs/DETAILS.md#the-start-command)
- **Orchestra on demand:** Native integration with [Dirigenten och orkestern](https://github.com/solwation/dirigenten-och-orkestern) for unattended autonomous queue execution. Reload an idle Claude orchestra in its existing conversation without restarting its tab. Its status refreshes automatically.
- **WSL updates:** On Windows, one quiet daily update prompt lists what needs updating, Microsoft’s WSL runtime and/or the apt packages in your selected Linux distribution, with **Now** and **Later**. **Now** opens an update window over BoosterAI that locks the rest of the window until the update ends: it asks for approval once, then updates WSL and refreshes package lists and upgrades installed packages as root (preserving changed configuration files) in one sequence with shared progress and live output, and shows the outcome with **Close**. Live, read-only stdout/stderr is shown in the window while it runs. Actual phases are shown with an indeterminate indicator; no percentage is invented. Old indexes and failed checks are shown honestly; **Later** snoozes the notice for a day. When an update requests a WSL restart, choose **Restart now** after the interruption warning, or **Wait until idle** with cancellation. BoosterAI saves recovery information first and reopens the same affected tabs; partial startup failures have a retry. A Windows reboot requirement is shown separately. [Details](docs/DETAILS.md#wsl-updates)
- **WSL check before a start:** When WSL does not answer, no tab starts; a banner gives the cause and offers **Restart WSL**, **Try again** and a copyable diagnostic. [Details](docs/DETAILS.md#wsl-check-before-a-start)
- **WSL memory guard:** Live RAM telemetry, 30-minute min/avg/max tracking, and memory cap tuning directly in Settings.
- **Window placement, zoom & borderless full screen:** The main window restores its saved size, placement and normal or maximized mode after startup or an update. Make BoosterAI's own windows (the main list, embedded terminal view, usage detail view, settings and dialogs) larger or smaller (50–200 %) with `Ctrl +` / `Ctrl −` / `Ctrl 0` or the − 100 % + control at the bottom left, separately from the tabs' font size. On a screen with sparser pixels than your densest one it zooms out automatically, so text keeps about the same size ([details](docs/DETAILS.md#window-zoom)). Press `F11` (or click the fullscreen toggle in the title bar or view header) for borderless full screen across the main list, terminal view and usage view ([details](docs/DETAILS.md#borderless-full-screen)).
- **Graceful end-of-day close:** *Close all* requests saving, committing and pushing from Claude, Codex, AGY and Aider. Other CLIs and ambiguous shared-folder sessions need [manual handling](docs/DETAILS.md#watching-the-tabs). It also keeps a short digest of each agent's context, so the next *Start all*, after a restart of BoosterAI or the computer, can let the agents continue where they left off ([details](docs/DETAILS.md#watching-the-tabs)).

*For an interactive walkthrough and detailed feature guides, visit the [BoosterAI website](https://solwation.github.io/booster-ai/).*

## Quick Install

Download from [Releases](https://github.com/solwation/booster-ai/releases/latest); everything is self-contained (no .NET runtime required).

### Windows 11

1. Download `BoosterAI-Setup-<version>-win-x64.exe` from the [latest release](https://github.com/solwation/booster-ai/releases/latest) and run it. No administrator rights are needed.
2. Choose your language, appearance and the AI CLI for newly found projects. In *Find projects*, choose a base folder to search and select the projects to add. You can skip either step to keep your current settings or projects.
3. Click *Install*. BoosterAI installs for your user in `%LOCALAPPDATA%\Programs\BoosterAI`, creates Start menu and desktop shortcuts, then starts in the background. Use *Open BoosterAI* on the finish page to open its window.

<details>
<summary>Preview the setup guide's project search</summary>

![The setup guide with a base folder and selected projects](docs/setup/setup-projects-en-dark.png)

</details>

**Upgrading:** run a newer setup directly; there is no need to uninstall first. Existing projects and settings are kept unless you choose to change or add them in the guide. **Uninstalling:** remove BoosterAI through Windows Settings → Apps → Installed apps. Your configuration and projects are kept for a later reinstall.

For scripted or IT deployment, see [Setup mode](docs/DEVELOPMENT.md#setup-mode-windows) for silent `--quiet` installation and uninstallation.

Alternatively, extract `BoosterAI-*-win-x64.zip` and run the installer script in PowerShell:
```powershell
powershell -ExecutionPolicy Bypass -File install-windows.ps1
```
> **Code signing:** Windows releases are signed by **Svep Design Center AB**. SmartScreen can still warn about a new release while it builds reputation; check the publisher before choosing **More info** &rarr; **Run anyway**.

### Linux (Bash)
Extract `BoosterAI-*-linux-x64.tar.gz` and run the installer:
```sh
tar -xzf BoosterAI-*-linux-x64.tar.gz
BoosterAI-*-linux-x64/install-linux.sh
```

## Documentation & More

- **[Website](https://solwation.github.io/booster-ai/)**: Features overview, screenshots, and visual tour.
- **[What's new](https://solwation.github.io/booster-ai/releases.html)**: Every release, newest first, with screenshots, how to use each feature and the full list of changes (Swedish and English). In the app, *Show more* in the update bar and the version in the bottom-left corner show the same news inside BoosterAI, with *Open in browser* for this page.
- **[Details](docs/DETAILS.md)**: Deep dive into platform architecture, settings, configuration, tab recovery, and background updating.
- **[Development](docs/DEVELOPMENT.md)**: Building from source, testing, headless screenshot rendering, and release process.
- **[Contributing](AGENTS.md)**: Issue workflow, orchestra coordination, and development guidelines.

## License

[MIT](LICENSE)

### Third-party licences

The app embeds fonts and agent icons under their own licences. The release zip and tar.gz ship the texts
under `licenses/fonts/` (`OFL.txt` for IBM Plex Sans/Mono, SIL OFL 1.1; `LICENSE-BoosterAISymbols.txt` for
`BoosterAISymbols-Regular.ttf`, derived from DejaVu Sans Mono, Bitstream Vera licence) and
`licenses/agent-icons/`. The texts are also embedded in the exe/binary itself (Avalonia resources `Assets/Fonts/` and
`Assets/Agents/`), so the standalone setup exe carries them too; they are also in the repository under [`assets/fonts/`](assets/fonts/) and [`assets/agents/`](assets/agents/).
The notification sounds in [`assets/sounds/`](assets/sounds/) are synthesised from sine waves by `tools/make-sounds.py` (no third-party audio) and are MIT like the rest of the repository.
