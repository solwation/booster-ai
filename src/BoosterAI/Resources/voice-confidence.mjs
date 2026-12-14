// Conservative Whisper silence guard: suppress only when every chunk is likely non-speech
// AND the decoder's chosen tokens have low confidence. No phrase blacklist or user vocabulary.
export function probability(values, offset, length, token) {
  let maximum = -Infinity;
  for (let i = offset; i < offset + length; i++) maximum = Math.max(maximum, values[i]);
  if (!Number.isFinite(maximum)) return null;
  let denominator = 0;
  for (let i = offset; i < offset + length; i++) denominator += Math.exp(values[i] - maximum);
  return Math.exp(values[offset + token] - maximum) / denominator;
}
export function chosenLogProbability(values) {
  let maximum = -Infinity;
  for (const value of values) maximum = Math.max(maximum, value);
  if (!Number.isFinite(maximum)) return null;
  let denominator = 0;
  for (const value of values) denominator += Math.exp(value - maximum);
  return -Math.log(denominator);
}
export function keepTranscript(noSpeech, tokenScores) {
  if (!noSpeech.length || !tokenScores.length) return true;
  return !(noSpeech.every(value => value > 0.6)
    && tokenScores.reduce((sum, value) => sum + value, 0) / tokenScores.length < -1);
}
export function confidenceProbe(model, LogitsProcessor, LogitsProcessorList) {
  let noSpeech = [], tokenScores = [];
  const silenceToken = model.generation_config?.no_timestamps_token_id - 1;
  const forward = model.forward.bind(model);
  model.forward = async inputs => {
    const output = await forward(inputs);
    const [, sequence, vocabulary] = output.logits.dims;
    if (sequence > 1 && Number.isInteger(silenceToken) && silenceToken > 0 && silenceToken < vocabulary) {
      const value = probability(output.logits.data, 0, vocabulary, silenceToken);
      if (value !== null) noSpeech.push(value);
    }
    return output;
  };
  class Measure extends LogitsProcessor {
    _call(ids, logits) {
      const value = chosenLogProbability(logits[0].data);
      if (value !== null) tokenScores.push(value);
      return logits;
    }
  }
  return {
    begin() { noSpeech = []; tokenScores = []; },
    processors() { const list = new LogitsProcessorList(); list.push(new Measure()); return list; },
    keep() { return keepTranscript(noSpeech, tokenScores); },
  };
}
