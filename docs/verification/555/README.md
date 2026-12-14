# Optional voice preparation in setup (#555)

The Install step offers an unchecked voice preparation option, including when earlier settings steps were skipped. It uses the same local runtime as Settings and the configured WSL distribution. The text explains the approximate 670 MB disk footprint and WSL/Node prerequisites. No additional operating-system prerequisite is installed silently.

The base app installation completes first. The optional phase displays stages and file-level percentages only when both byte counts are known. Its Skip action waits for cancellation cleanup before showing Done. A voice error or cancellation preserves a successful base install and points to Settings for retry. Closing setup while an operation is active remains blocked; the explicit Skip action cancels only optional preparation.

Validation: 154 focused installer, localization and theme tests passed. Seven new voice-wizard cases cover default opt-out, skipped settings, configured distribution, base-install failure, safe optional failure, duplicate invocation, truthful progress, cancellation cleanup and success. The neutral headless screenshots below cover Swedish and English; choice views were captured from the trimmed Linux package, with the option unchecked by default; no microphone, user cache or actual Windows installation was used.

- `setup-voice-choice-sv.png`, `setup-voice-choice-en.png`: explicit option and size/prerequisite explanation.
- `setup-voice-progress-sv.png`, `setup-voice-progress-en.png`: synthetic 50/100 MiB model file, progress and explicit Skip action.
