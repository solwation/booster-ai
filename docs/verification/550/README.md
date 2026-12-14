# Voice latency follow-up (#550)

The local model now warms while capture starts. A preview is allowed up to two
seconds to finish before cancellation, preserving its loaded model for the final
pass. A stopped preview that was still waiting for warmup never decodes its old
snapshot. The model stays owned by the popup and is reused for **Record again**;
closing the popup cancels and reaps it. Audio capture still stops immediately.

A neutral replay compared v0.104.0 (`1a13236`) with `74c2599`. Both used the same
four-second excerpt of the public
[JFK sample](https://huggingface.co/datasets/Xenova/transformers.js-docs/resolve/main/jfk.wav),
converted to mono 16 kHz Float32. The replay used the real VoicePromptViewModel,
100 ms ticks, real local inference and the Windows filesystem model cache through
WSL. It did not open a microphone or send any prompt. A second recording reused
the same popup. Both versions returned the same 25-character final text.

| Recording | Wait after Stop before | Wait after Stop after |
| --- | ---: | ---: |
| First, model initially unloaded | 8.57 s | 4.32 s |
| Record again in the same popup | 7.93 s | 1.61 s |

These are observations on one machine, not latency guarantees or recognition
quality scores. The first model load still takes time. Independent model-only
probes observed 4.44–4.56 s startup from the Windows cache versus 1.43–1.47 s from
an ext4 cache, and 1.21–2.35 s inference. No cache location or model was changed.

Deterministic tests cover concurrent warmup/capture, stopping during warmup,
bounded preview cancellation, fast previews retaining the process, serial final
inference, redo ownership and closing during warmup. Real inference subprocesses
exited after each replay; private logs retain timings without user recordings.
