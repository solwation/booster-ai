<p align="center"><img src="assets/boosterai.png" alt="BoosterAI icon" width="128"></p>

# BoosterAI

Start your projects together and run AI agents in a shared workspace on Windows or Linux, with an unsigned macOS preview. BoosterAI supports Claude Code, Codex, AGY, Aider, Open Interpreter and OpenHands.

🎬 **Intro video:** **[Watch the 37-second tour](https://solwation.github.io/booster-ai/)** ([WebM](docs/intro.webm))<br>
🌐 **Website & Interactive Previews:** **[Browse screenshots](https://solwation.github.io/booster-ai/#screenshots)**<br>
📦 **Download:** **[Latest Release (Windows, Linux & macOS preview)](https://github.com/solwation/booster-ai/releases/latest)**  
✨ **What's new:** **[Release history with screenshots](https://solwation.github.io/booster-ai/releases.html)**

![The BoosterAI start window](docs/screenshot-dark.png)

<details>
<summary>Preview the terminal, AI summary and Statistics pane</summary>

![Three terminals and a Statistics pane showing resource and quota history](docs/showcase/statistics-en.png)

![Expanded AI summary with a mute button above individual pane updates](docs/showcase/summary-en.png)

![BoosterAI embedded CLI terminal view](docs/terminal-cli.png)

</details>

<details>
<summary>Preview account statistics, resource history and standalone shells</summary>

![Today's usage bars and measured tokens per account, model and working-folder tab](docs/showcase/tokens-en.png)

![CPU, memory and GPU readings and history](docs/showcase/resources-en.png)

![A standalone shell beside a project agent pane](docs/showcase/shell-en.png)

</details>

## Highlights

- **Project tabs.** Start your saved projects together. Group subtabs in the same folder and give each its own agent, model and account. [Project tab guide](docs/DETAILS.md#multiple-tabs-for-one-project)
- **Voice prompts.** Click the microphone or hold the key shown beside it (F8 by default) to dictate Swedish locally. Review and edit the text, choose the receiving tab, and optionally improve it with the agent chosen under Settings → AI assistance (**Voice improvement**, off by default), using trimmed context from that tab. The correction can ask up to three clarifying questions, a second press on the talk key records a spoken correction, and **Original | AI** switches between the transcript and the AI version. The voice window shows recording time, level and every step in one voice area, key hints in its footer and a fill on **Send** while automatic sending counts down. Microphone selection, startup warmup and optional automatic sending after 1–60 seconds are in Settings → Voice. [Voice guide](docs/DETAILS.md#voice-prompts)
- **AI monitoring.** Turn on **AI monitoring** under Settings → AI assistance (off by default, with a warning that it may cause additional token usage) and the Claude Code or Codex assistant chosen there summarizes how the open tabs are going from a trimmed context with secrets masked. After the first overview, summaries use project names and focus on what changed since the last successful update. It runs when a tab asks a question, waits for approval, is done or blocked, and every 10 minutes (5–60) while a tab works. A violet star marks the latest summary at the top of the terminal view and in detached windows. Each pane keeps its own status. Hover over the summary to read the full text, see the countdown, refresh it or mute read-aloud. Questions and approvals can mark a tab while the summary stays compact. Reported issue counts help the assistant explain changes. The terminal shows [active issue numbers](docs/releases/0.136.0/tip-en.png) next to the tab name. The Statistics pane lists the counts together. BoosterAI checks that the same request is still open when the summary arrives. Terminal text alone cannot trigger a question alert. Click × to collapse the details in terminal view or close the notice on the main page. The sparkle button opens the details again. A tab that needs your answer or seems to have a problem gets an **AI** marker that takes you to it, and one notification through your usual notification settings. Off means nothing is read and no tokens are used. **Read messages aloud (experimental)** can read new summaries and alerts with a local Swedish or English voice that, by default, matches the language of each message. It is off by default. Choose **Male** or **Female** under **Voice** for both languages. Adjust **Voice volume** independently of sound effects and use **Preview voice** to try it. A built-in Piper voice, downloaded per language after your approval, sounds the same on every computer; the system voices are an alternative. [Voice setup](docs/DETAILS.md#read-messages-aloud-experimental) · [AI monitoring](docs/DETAILS.md#ai-monitoring) · [AI assistance](docs/DETAILS.md#ai-assistance)
- **[Webpage pane](docs/DETAILS.md#webpage-pane).** On Windows with WebView2, choose **Webpage** in a multi-pane layout to open a site beside your terminal. BoosterAI remembers one address across restarts.
- **Embedded terminal.** On Windows, [hidden tabs start directly in WSL](docs/DETAILS.md#the-ghost-wsl-window) without opening Windows Terminal. Arrange up to six panes in a wide grid or eight in a tall 2×4 grid, drag a pane's handle onto another pane to swap them, and maximize one when you need the space. Drag a divider to resize adjacent panes or an intersection to change both dimensions. The main window keeps your proportions across restarts until you switch layouts. Drag a pane out of the window, or choose **⋮ > Open in its own window**, to move an agent to [a separate window](docs/releases/0.130.0/window.png) on another monitor, with its own layout. Drag a pane onto a pane of another BoosterAI window to move it there, or swap the two; Issueflow and Statistics panes move too. Use Ctrl+Alt+PgUp/PgDn (or Ctrl+Alt+Left/Right, which GNOME on Ubuntu keeps for workspaces) to cycle through tabs not shown in other panes, a terminal and (in multi-pane layouts) **Empty pane** and **Statistics**. With three terminals in a 2×2 grid, choose [**Statistics**](docs/showcase/statistics-en.png) in the fourth pane to see CPU, memory, GPU and [active issues per Orchestra session](docs/DETAILS.md#tab-status-channel). Open **Filters** to narrow the quota chart by agent, model or tab. Scroll down for shared quotas and the models used today. Use images or full-screen terminal apps. [Terminal guide](docs/DETAILS.md#terminal-view-in-boosterai)
- **Issueflow on Windows.** In [Settings → General → Issueflow](docs/releases/0.127.0/settings-en.png), validate and save your GitHub personal access token. Choose [**Issueflow.** below **Statistics**](docs/releases/0.127.0/menu-en.png) in a multi-pane terminal to follow your issues next to a running agent; the pane keeps its place, zoom and view when you go back to the main page, while issue details and comments open in their own windows. BoosterAI also passes Issueflow’s notifications on to Windows, uses the issues in the AI summary, and [lists a tab’s issues with their comments](docs/releases/0.130.0/issues-en.png) when you click an issue number in the terminal header. [Sign-in and permissions](docs/DETAILS.md#issueflow-pane) · [How they work together](docs/DETAILS.md#issues-from-issueflow-in-boosterai) Hover over a number to see the title, progress and remaining time when the loaded Issueflow board has an estimate. The main page lists issues with title and progress [under the tab](docs/releases/0.134.1/issues-en.png).
- **Agent questions.** A question from a tab you can see in a pane opens at once in the middle of the window, with wrapped choices to compare. Close it to answer later from the pane header. Read formatted explanations and use Shift+Enter for a second line. A brief shimmer at the top shows when the CLI tool reads your reply. New status messages from visible panes appear there too. [Questions and receipts](docs/DETAILS.md#tab-status-channel)
- **Messages between tabs.** A main tab and its subtabs can exchange messages. To reach another project, ask your agent to list running tabs and request contact. You decide whether those two tabs can talk until BoosterAI restarts. If the receiving agent misses the first message, BoosterAI can remind it once. For an unread follow-up, ask the sender to request a reminder without resending the message (for example, `boosterai-tab bump --to main`). Restart existing tabs to use the new command. [Read what they wrote](docs/releases/0.134.1/messages-en.png) from the line under the main tab. [How it works](docs/DETAILS.md#tab-status-channel)
- **Status and performance.** See which agents are working, waiting or done, with an optional system notification when a tab finishes its work. Hover for CPU, memory and GPU history or open the full charts. Boost periods are marked on the same timeline. [Resource history](docs/DETAILS.md#resource-history) · [Done notifications](docs/DETAILS.md#notification-when-a-tab-is-done-620)
- **Boost.** Let a hard-working tab go ahead of the others while the computer is under heavy load. BoosterAI can ask first or start by itself, and one tab has the boost at a time. A boost lasts at least 15 minutes, or the time you choose (Windows with WSL). The [BoosterAI logo](docs/verification/741/pane-en.png) replaces the performance indicator in the project list and terminal during a boost. Click the logo to stop the boost. [Boost guide](docs/DETAILS.md#boost)
- **Usage and settings per agent.** Click an agent’s box under the tab list to see its levels, set its permissions (Auto Approve, YOLO) and open its other settings. Compare input and output tokens as lines or stacked bars, see today’s usage bars and the **Today** period, filter by model or tab, check the account’s quota history below and log in to the account again when its login has expired. [Account statistics](docs/DETAILS.md#account-usage-statistics)
- **Accounts and quotas.** Keep separate Claude Code and Codex accounts, refresh plan limits automatically even with no running tabs, and receive warnings before quotas run out. Claude Code, Codex and AGY use background account-status reads without spending model tokens. The agents are told how much is left while they work. [Account guide](docs/DETAILS.md#accounts-per-agent) · [Orchestra quota signals](docs/DETAILS.md#quota-lifecycle)
- **Models and context.** Click Agent and Model in the dashboard or terminal for one visual picker with accounts, quota and effort level. Claude's models come from Claude Code's own catalog, so new ones appear without a BoosterAI update. Idle Claude Code and Codex tabs switch model or effort live without restarting; other changes offer an immediate restart confirmation. Carry context between agents, set a context budget or find local models. [Agent and model picker](docs/DETAILS.md#the-agent-list) · [Context budgets](docs/DETAILS.md#auto-compaction-budgets)
- **Start commands.** Run a saved command or skill when a tab starts. Use `/orkester` to work through a shared issue queue. [Start commands](docs/DETAILS.md#the-start-command) · [Orchestra](docs/DETAILS.md#the-orchestra-choice)
- **WSL on Windows.** Check WSL at startup and while tabs run. Optionally restart WSL after two timeouts, resume confirmed conversations and verify tab startup. Retry, copy diagnostics or confirm a WSL restart from the main page. BoosterAI cleans up verified leftover tab clients after a WSL restart and asks before closing uncertain ones. See memory usage and follow WSL and package updates in one window. [WSL recovery](docs/DETAILS.md#wsl-check-before-a-start) · [WSL updates](docs/DETAILS.md#wsl-updates)
- **Save and resume.** Ask supported agents to save their work and context with **Close all**. BoosterAI also remembers the main window’s placement and zoom, with menus and popups scaling to match. Change [window zoom](docs/DETAILS.md#window-zoom) under **Settings → Appearance**, with Ctrl +/−, Ctrl and the mouse wheel, or a two-finger pinch. [Session guide](docs/DETAILS.md#watching-the-tabs) · [Window placement](docs/DETAILS.md#boosterai-window-size)

## Quick Install

Download from [Releases](https://github.com/solwation/booster-ai/releases/latest); everything is self-contained (no .NET runtime required).

Optional local voice input needs Node.js 22+ and npm (in the selected WSL distribution on Windows). Choose between KB-Whisper Base (~186 MB), Small (~411 MB, default) and Medium (~990 MB) in Settings → Voice, or select the optional voice preparation step in Windows setup. Preparation shows download progress and continues when Settings closes; completed downloads and already installed models are reused. The default Small model and runtime need about 900 MB on disk. To free space, **Remove** deletes a single downloaded model or built-in read-aloud voice after a confirmation; it can be downloaded again.

### Windows 11

1. Download `BoosterAI-Setup-<version>-win-x64.exe` from the [latest release](https://github.com/solwation/booster-ai/releases/latest) and run it. No administrator rights are needed.
2. Choose your language, appearance and the AI CLI for newly found projects. In *Find projects*, choose a base folder to search and select the projects to add. You can skip either step to keep your current settings or projects.
3. Click *Install*. BoosterAI installs for your user in `%LOCALAPPDATA%\Programs\BoosterAI`, creates Start menu and desktop shortcuts, then starts in the background. Use *Open BoosterAI* on the finish page to open its window.

<details>
<summary>Preview the setup guide's project search</summary>

![The setup guide with a base folder and selected projects](docs/showcase/projects-en.png)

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

### macOS (preview, unsigned)
Download `BoosterAI-<version>-osx-arm64.zip` (Apple Silicon) or `BoosterAI-<version>-osx-x64.zip` (Intel), move `BoosterAI.app` to *Applications*, then Control-click it and choose **Open** the first time (on macOS 15+: **System Settings → Privacy & Security → Open Anyway**). Tabs run in the embedded terminal when python3 is available (Command Line Tools), otherwise in Terminal windows, and they get your login shell's PATH (zsh), also when BoosterAI starts from the Dock; voice input works on Apple Silicon (not on Intel Macs). The update bar updates `BoosterAI.app` in place and restarts it. See [macOS preview](docs/DEVELOPMENT.md#macos-preview-unsigned).

![BoosterAI's main window on macOS, rendered in CI](docs/screenshot-macos.png)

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
The five notification sounds use CC0 recordings of marimba, wood and glass. See [sound credits and previews](assets/sounds/README.md).
