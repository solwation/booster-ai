# Terminal question flyout (#450)

The terminal header opens the question from its current tab in both single- and multi-pane layouts. The examples show the question, both answer options, and the free-text field.

- [Swedish, single pane, dark](terminal-question-sv.png)
- [English, two panes, light](terminal-question-en.png)

From the repository root, render the samples using the Release build.

```bash
src/BoosterAI/bin/Release/net10.0/BoosterAI --screenshot docs/verification/450/terminal-question-sv.png --config docs/verification/439/neutral-sv.json --theme dark --width 1160 --height 780 --fake-terminal-view 1 --fake-channel question
src/BoosterAI/bin/Release/net10.0/BoosterAI --screenshot docs/verification/450/terminal-question-en.png --config docs/verification/439/neutral-en.json --theme light --width 1440 --height 820 --fake-terminal-layout split-h --fake-terminal-view 1 --fake-channel question
```

The renderer writes a sample question to a temporary status channel and opens the actual flyout headlessly. The regression in `TerminalViewMessagesTests` also removes the inherited context from the question flyout's wrapper and clicks through both layouts. It covers question replacement, cancellation, switching tabs with the same question ID, a single response written to the current tab, and focus returning to the terminal.

## Reopened: empty flyout in trimmed releases

Published builds are trimmed (`TrimMode=full`). The embedded panel bound its questions with a reflection `Binding` to `TerminalQuestions`, a property no code read directly, so trimming removed it and the header flyout opened empty in v0.90.0 while Debug builds and tests worked. `tools/publish.sh linux-x64` reproduces it with the commands above (run `dist/linux-x64/BoosterAI` instead of the Release build). The panel now assigns the tab's questions directly. The regression theory also runs without the reflection bindings' property accessors, which fails on the old code.
