# Standalone terminal panes

Both images use the Windows headless renderer, the dark theme and the neutral
projects from `docs/verification/432/neutral-en.json`. Set `Language` to `sv` or
`en` in a temporary copy. Use the same dimensions and layout for both images.

```text
BoosterAI --screenshot shell-sv.png --theme dark --width 1560 --height 670 --config neutral-sv.json --fake-terminal-layout split-h --fake-terminal-view shell --fake-shell-menu
BoosterAI --screenshot shell-en.png --theme dark --width 1560 --height 670 --config neutral-en.json --fake-terminal-layout split-h --fake-terminal-view shell --fake-terminal-switch
```

The left pane shows an invented WSL home prompt. The Swedish image opens the
shell selector and the English image opens the pane content selector. The
neighboring pane shows an independent project tab.

The automated transport tests start interactive shells, check their home
directory and window size, and close sessions with live child processes.
Windows runners with a configured WSL distribution can include the WSL test
by setting `BOOSTERAI_TEST_WSL_PANE=1` and `BOOSTERAI_TEST_WSL_DISTRO` to its
registered name.
