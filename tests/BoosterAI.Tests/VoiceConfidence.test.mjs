import { test } from 'node:test';
import assert from 'node:assert/strict';
import { probability, chosenLogProbability, keepTranscript, confidenceProbe } from '../../src/BoosterAI/Resources/voice-confidence.mjs';

test('stable probabilities tolerate large logits and reject missing scores', () => {
  assert.equal(probability([1000, 1000], 0, 2, 1), .5);
  assert.equal(probability([-Infinity, -Infinity], 0, 2, 1), null);
  assert.ok(Math.abs(chosenLogProbability([1000, 1000]) + Math.log(2)) < 1e-10);
});
test('only consistently non-speech with weak decoding is suppressed', () => {
  assert.equal(keepTranscript([.9], [-2, -1.5]), false);
  assert.equal(keepTranscript([.9], [-.2]), true);
  assert.equal(keepTranscript([.9, .1], [-2]), true);
  assert.equal(keepTranscript([], [-2]), true);
  assert.equal(keepTranscript([.9], []), true);
});
test('confidence instrumentation does not modify model output or logits', async () => {
  const output = { logits: { dims: [1, 2, 3], data: [0, 10, 0, 0, 0, 0] } };
  const model = { generation_config: { no_timestamps_token_id: 2 }, forward: async () => output };
  class Processor {}
  class Processors extends Array {}
  const probe = confidenceProbe(model, Processor, Processors);
  probe.begin();
  assert.equal(await model.forward({}), output);
  const logits = [{ data: [0, 0, 0, 0] }];
  assert.equal(probe.processors()[0]._call([], logits), logits);
  assert.equal(probe.keep(), false);
  probe.begin();
  assert.equal(probe.keep(), true);
});
