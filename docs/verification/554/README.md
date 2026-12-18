# Voice preparation progress and lifetime (#554)

Preparation belongs to the main view model, so closing and reopening Settings retains one job and its latest progress. Explicit Cancel and application exit cancel the owned process and await cleanup. The main-window close hook respects earlier tray/confirmation deferrals and keeps the UI dispatcher running while cleanup completes.

The runtime reports stages and the current file's actual downloaded/total bytes. Unknown totals remain indeterminate. Successful dependency installation is recorded with its lock-file/platform fingerprint and verified by importing the runtime before reuse. Model files use the library's temporary-file/atomic-rename cache behavior; completed files survive failed or cancelled preparation. Retrying an interrupted individual file may download that file again.

Worker validation: 49 focused .NET tests; 13 preparation tests rerun after final control-state assertions; 5 Node tests; Release build with no warnings or errors. Synthetic supervisor tests cover npm reuse after model failure, truthful byte progress, cancellation/reaping and absence of a false ready marker. Screenshots are neutral headless Settings views: Swedish 40% of a known 120 MiB file; English 48 MiB with unknown total. No microphone, user cache or actual Windows installation was used.
