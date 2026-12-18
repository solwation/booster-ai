# Voice follow-up verification (#551, #552)

All screenshots use invented recipients, synthetic audio/transcription and the
headless Avalonia harness. They open no microphone, agent CLI or desktop window.

- `voice-review-{sv,en}-{500,650}.png`: frozen recipient color/icon/model and a
  12-second countdown on the send button, at minimum and normal popup widths.
- `voice-recipients-{sv,en}-{500,650}.png`: the open recipient list. Opening it
  cancels the countdown, so the button correctly returns to manual Send.
- `voice-delay-settings-{sv,en}.png`: enabled automatic sending with a configured
  integer delay of 19 seconds. The accepted range is 1–60; old configs default to
  five seconds and automatic sending remains off by default.

Reproduce the focused verification and captures from the repository root:

```sh
BOOSTERAI_VOICE_FOLLOWUP_EVIDENCE=/tmp/voice-evidence setsid --wait dotnet test tests/BoosterAI.Tests -c Release --filter 'FullyQualifiedName~VoiceCountdownTests|FullyQualifiedName~VoiceRecipientTests|FullyQualifiedName~VoicePromptTests|FullyQualifiedName~VoiceUiTests|FullyQualifiedName~VoiceTransportTests|FullyQualifiedName~ConfigMergeTests|FullyQualifiedName~LocTests' --nologo
dotnet build src/BoosterAI -c Release --no-restore --nologo
```

Verification: 80 focused tests passed; Release build had no warnings or errors.
The follow-up review correction passed 62 theme-token and recipient-image tests;
the recipient stripe uses the shared `RadiusSmall` token.
The screenshots are rerendered from the tests at 100% zoom. The open-list image
renders the popup separately, then closes it and repaints the underlying window
before composition. Opening the list has already cancelled the countdown, so
that base retains the manual Send label. The dropdown naturally covers the
status heading and the first transcript lines beneath it.

Guide note for integration: Settings → Voice now offers **Delay (1–60 seconds)**
(`VoiceAutoSubmitSeconds`, default 5). After final transcription and optional AI
refinement, the remaining seconds appear on Send itself. A key, click, edit or
recipient change cancels automatic sending for that message. The recipient list
shows project color, the running Agent's icon, project/subtab name and running
model. Pending row choices do not relabel the actual recipient, and restarted or
closed sessions remain invalid rather than redirecting to a new session.

The separate `voice.rewrite.missing`, `.authentication`, `.cli` and `.model`
translations belong to #553; no rewrite execution changes are included here.
