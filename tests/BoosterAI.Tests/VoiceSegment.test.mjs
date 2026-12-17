import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  MAX_NEW_TOKENS,
  MIN_SEGMENT_SAMPLES,
  SEGMENT_DEFAULTS,
  isSilentSegment,
  speechSegments,
  transcribeSegments,
} from '../../src/BoosterAI/Resources/voice-segment.mjs';
import { confidenceProbe } from '../../src/BoosterAI/Resources/voice-confidence.mjs';

const rate = 16000;
// Synthetic "speech": a loud tone everywhere except the given silent [startSeconds, endSeconds) gaps.
function dictation(seconds, gaps = []) {
  const audio = new Float32Array(Math.round(seconds * rate));
  for (let i = 0; i < audio.length; i++) audio[i] = 0.3 * Math.sin(i / 7);
  for (const [a, b] of gaps) audio.fill(0, Math.round(a * rate), Math.round(b * rate));
  return audio;
}
function assertCovers(segments, length, maxSeconds) {
  assert.equal(segments[0][0], 0);
  assert.equal(segments.at(-1)[1], length);
  for (let i = 0; i < segments.length; i++) {
    const [start, end] = segments[i];
    assert.ok(end > start);
    assert.ok(end - start <= maxSeconds * rate, `segment ${i} is ${(end - start) / rate}s`);
    if (i) assert.equal(start, segments[i - 1][1]);
  }
}

test('the chosen configuration keeps every segment within one Whisper window', () => {
  assert.deepEqual({ ...SEGMENT_DEFAULTS }, { maxSeconds: 28, minSeconds: 12, windowSeconds: 0.3 });
  assert.ok(SEGMENT_DEFAULTS.maxSeconds <= 30);
  assert.ok(Object.isFrozen(SEGMENT_DEFAULTS));
});
test('short dictations stay whole so their transcription is unchanged', () => {
  const audio = dictation(SEGMENT_DEFAULTS.maxSeconds);
  assert.deepEqual(speechSegments(audio, rate), [[0, audio.length]]);
  assert.deepEqual(speechSegments(dictation(5), rate), [[0, 5 * rate]]);
  assert.deepEqual(speechSegments(new Float32Array(0), rate), []);
});
test('long dictations are cut inside pauses, not mid-speech', () => {
  const audio = dictation(60, [[19, 19.6], [41, 41.5]]);
  const segments = speechSegments(audio, rate);
  assertCovers(segments, audio.length, SEGMENT_DEFAULTS.maxSeconds);
  assert.equal(segments.length, 3);
  for (const cut of segments.slice(1).map(([start]) => start / rate))
    assert.ok((cut >= 19 && cut <= 19.6) || (cut >= 41 && cut <= 41.5), `cut at ${cut}s`);
});
test('the quietest pause wins and the tail is not left tiny', () => {
  const audio = dictation(35, [[14, 14.5], [26, 27]]);
  for (let i = 14 * rate; i < 14.5 * rate; i++) audio[i] = 0.01;
  const segments = speechSegments(audio, rate);
  assertCovers(segments, audio.length, SEGMENT_DEFAULTS.maxSeconds);
  // 26-27 s is quieter but would leave an 8 s tail; the tail must stay at least minSeconds long.
  assert.equal(segments.length, 2);
  assert.ok(segments[0][1] >= 14 * rate && segments[0][1] <= 14.5 * rate);
});
test('continuous speech without pauses is still split at the maximum length', () => {
  const audio = dictation(100);
  const segments = speechSegments(audio, rate);
  assertCovers(segments, audio.length, SEGMENT_DEFAULTS.maxSeconds);
  assert.ok(segments.length >= 4);
});
test('invalid options are rejected', () => {
  assert.throws(() => speechSegments(dictation(1), rate, { minSeconds: 30, maxSeconds: 20 }));
  assert.throws(() => speechSegments(dictation(1), 0));
});
test('silent or too-short segments are skipped without calling the model (#629)', async () => {
  assert.equal(isSilentSegment(new Float32Array(rate)), true);
  assert.equal(isSilentSegment(new Float32Array(MIN_SEGMENT_SAMPLES - 1).fill(0.3)), true);
  assert.equal(isSilentSegment(new Float32Array(rate).fill(0.0001)), true);
  assert.equal(isSilentSegment(new Float32Array(MIN_SEGMENT_SAMPLES).fill(0.1)), false);

  // 45 s audio: spoken first half, silent second half (below energy threshold).
  const audio = dictation(45, [[20, 45]]);
  audio.fill(0.0001, 20 * rate, 45 * rate);
  const segments = speechSegments(audio, rate);
  assert.equal(segments.length, 2);
  // Also include a too-short segment explicitly to verify length filtering.
  const withShort = [segments[0], [0, MIN_SEGMENT_SAMPLES - 1], segments[1]];

  const seen = [];
  let begins = 0;
  const confidence = {
    begin() { begins++; },
    processors() { return []; },
    keep() { return true; },
  };
  const reply = await transcribeSegments(audio, {
    segments: withShort,
    confidence,
    model: async (segment, options) => {
      seen.push({ length: segment.length, options });
      return { text: '  Första meningen.  ' };
    },
  });
  assert.deepEqual(reply, { type: 'result', text: 'Första meningen.' });
  assert.equal(seen.length, 1);
  assert.equal(begins, 1);
  assert.equal(seen[0].options.max_new_tokens, 256);
  assert.equal(seen[0].options.language, 'swedish');
  assert.equal(seen[0].options.task, 'transcribe');
  assert.equal(seen[0].options.return_timestamps, false);
});
test('low-confidence segments are dropped individually without affecting spoken segments (#629)', async () => {
  // Real confidenceProbe integration: segment 1 is spoken, segment 2 is a hallucination with high no-speech
  // and weak token scores, segment 3 is spoken again.
  const audio = dictation(60, [[19, 19.6], [41, 41.5]]);
  const segments = speechSegments(audio, rate);
  assert.equal(segments.length, 3);

  const scenarios = [
    { noSpeechLogit: -10, tokenLogits: [10, 0, 0, 0], text: 'Första delen.' },
    { noSpeechLogit: 10, tokenLogits: [0, 0, 0, 0], text: 'Tack för att du tittade.' },
    { noSpeechLogit: -10, tokenLogits: [10, 0, 0, 0], text: 'Tredje delen.' },
  ];
  let step = 0;
  const underlying = {
    generation_config: { no_timestamps_token_id: 2 },
    forward: async ({ noSpeechLogit }) => ({
      logits: { dims: [1, 2, 3], data: [0, noSpeechLogit, 0, 0, 0, 0] },
    }),
  };
  class Processor {}
  class Processors extends Array {}
  const confidence = confidenceProbe(underlying, Processor, Processors);
  const cancelProcessor = { _call: (_ids, logits) => logits };
  const processorCounts = [];

  const reply = await transcribeSegments(audio, {
    segments,
    confidence,
    cancelProcessor,
    model: async (_segment, options) => {
      const current = scenarios[step++];
      assert.equal(options.max_new_tokens, MAX_NEW_TOKENS);
      assert.equal(options.max_new_tokens, 256);
      processorCounts.push(options.logits_processor.length);
      assert.equal(options.logits_processor.at(-1), cancelProcessor);
      await underlying.forward({ noSpeechLogit: current.noSpeechLogit });
      const logits = [{ data: current.tokenLogits }];
      for (const processor of options.logits_processor) processor._call([], logits);
      return { text: current.text };
    },
  });

  assert.equal(step, 3);
  assert.deepEqual(processorCounts, [2, 2, 2]);
  assert.deepEqual(reply, { type: 'result', text: 'Första delen. Tredje delen.' });
});
test('cancellation mid-loop stops remaining segments and reports cancelled (#629)', async () => {
  const audio = dictation(60, [[19, 19.6], [41, 41.5]]);
  const segments = speechSegments(audio, rate);
  assert.equal(segments.length, 3);

  let cancelled = false;
  let calls = 0;
  const confidence = { begin() {}, processors() { return []; }, keep() { return true; } };
  const reply = await transcribeSegments(audio, {
    segments,
    confidence,
    isCancelled: () => cancelled,
    model: async () => {
      calls++;
      if (calls === 1) cancelled = true;
      return { text: 'Del ' + calls };
    },
  });
  assert.equal(calls, 1);
  assert.deepEqual(reply, { type: 'cancelled' });

  // Also verify cancellation via cancelProcessor throwing mid-decode stops later segments.
  class CancelledError extends Error {}
  let decodeCalls = 0;
  let cancelFlag = false;
  const cancelProcessor = {
    _call(_ids, logits) {
      if (cancelFlag) throw new CancelledError();
      return logits;
    },
  };
  await assert.rejects(
    () => transcribeSegments(audio, {
      segments,
      confidence,
      cancelProcessor,
      isCancelled: () => cancelFlag,
      model: async (_segment, options) => {
        decodeCalls++;
        if (decodeCalls === 2) cancelFlag = true;
        for (const processor of options.logits_processor) processor._call([], [{ data: [1] }]);
        return { text: 'Del ' + decodeCalls };
      },
    }),
    CancelledError,
  );
  assert.equal(decodeCalls, 2);
});
test('max_new_tokens is 256 within Whisper decoder window (#629)', () => {
  assert.equal(MAX_NEW_TOKENS, 256);
  assert.ok(MAX_NEW_TOKENS < 448);
});
