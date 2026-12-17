import { test } from 'node:test';
import assert from 'node:assert/strict';
import { SEGMENT_DEFAULTS, speechSegments } from '../../src/BoosterAI/Resources/voice-segment.mjs';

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
