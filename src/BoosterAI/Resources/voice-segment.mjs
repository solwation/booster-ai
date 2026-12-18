// Silence-based splitting of long dictations (#621). Whisper sees at most 30 s at a time; transformers.js's
// fixed-stride chunking cuts mid-word and merges overlapping chunk texts heuristically, which cost extra word
// errors on long clips. Instead, cut at the quietest short window between minSeconds and maxSeconds into each
// remaining stretch and transcribe every segment on its own. Pure and dependency-free so it can be unit tested.
export const SEGMENT_DEFAULTS = Object.freeze({ maxSeconds: 28, minSeconds: 12, windowSeconds: 0.3 });

// Returns [start, end) sample ranges that cover the audio exactly once, in order, each at most maxSeconds long.
export function speechSegments(audio, sampleRate, options = {}) {
  const { maxSeconds, minSeconds, windowSeconds } = { ...SEGMENT_DEFAULTS, ...options };
  if (!(sampleRate > 0) || !(maxSeconds > 0) || !(minSeconds >= 0) || minSeconds >= maxSeconds || !(windowSeconds > 0))
    throw new Error('Invalid segment options');
  const length = audio?.length ?? 0;
  const max = Math.floor(maxSeconds * sampleRate);
  if (length <= max) return length ? [[0, length]] : [];
  // 10 ms frame energies with a prefix sum, so every candidate window costs O(1).
  const frame = Math.max(1, Math.round(sampleRate / 100));
  const frames = Math.ceil(length / frame);
  const prefix = new Float64Array(frames + 1);
  for (let f = 0; f < frames; f++) {
    let sum = 0;
    for (let i = f * frame, end = Math.min(length, i + frame); i < end; i++) sum += audio[i] * audio[i];
    prefix[f + 1] = prefix[f] + sum;
  }
  const windowFrames = Math.max(1, Math.round(windowSeconds * sampleRate / frame));
  const min = Math.floor(minSeconds * sampleRate);
  const segments = [];
  let start = 0;
  while (length - start > max) {
    // Keep the tail at least minSeconds long when possible, so no tiny last segment invites hallucinations.
    let lo = start + min, hi = Math.min(start + max, length - min);
    if (hi < lo) hi = start + max;
    const firstFrame = Math.ceil(lo / frame), lastFrame = Math.floor(hi / frame) - windowFrames;
    let cut = start + max, best = Infinity;
    for (let f = firstFrame; f <= lastFrame; f++) {
      const energy = prefix[f + windowFrames] - prefix[f];
      if (energy < best) { best = energy; cut = (f + (windowFrames >> 1)) * frame; }
    }
    cut = Math.min(start + max, Math.max(start + 1, cut));
    segments.push([start, cut]);
    start = cut;
  }
  segments.push([start, length]);
  return segments;
}

// Minimum segment length (0.2 s at 16 kHz) and mean-square energy for speech; matches VoiceAudioBuffer.IsSilent (#629).
export const MIN_SEGMENT_SAMPLES = 3200;
export const MIN_SEGMENT_ENERGY = 0.000001;
// Whisper's decoder window is 448 tokens; 256 leaves room for brisk 24–28 s Swedish segments without truncation (#629).
export const MAX_NEW_TOKENS = 256;

export function isSilentSegment(segment) {
  if (!segment || segment.length < MIN_SEGMENT_SAMPLES) return true;
  let energy = 0;
  for (let i = 0; i < segment.length; i++) energy += segment[i] * segment[i];
  return energy / segment.length < MIN_SEGMENT_ENERGY;
}

// Transcribes each spoken segment with its own silence and confidence guard (#629).
export async function transcribeSegments(audio, {
  segments = speechSegments(audio, 16000),
  model,
  confidence,
  cancelProcessor,
  isCancelled = () => false,
}) {
  const texts = [];
  for (const [start, end] of segments) {
    if (isCancelled()) return { type: 'cancelled' };
    const segment = audio.subarray(start, end);
    if (isSilentSegment(segment)) continue;
    confidence.begin();
    const processors = confidence.processors();
    if (cancelProcessor) processors.push(cancelProcessor);
    const result = await model(segment, {
      language: 'swedish',
      task: 'transcribe',
      logits_processor: processors,
      max_new_tokens: MAX_NEW_TOKENS,
      return_timestamps: false,
    });
    if (isCancelled()) return { type: 'cancelled' };
    if (!confidence.keep()) continue;
    const text = String(result?.text ?? '').trim();
    if (text) texts.push(text);
  }
  if (isCancelled()) return { type: 'cancelled' };
  return { type: 'result', text: texts.join(' ').slice(0, 32000) };
}
