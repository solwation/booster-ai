// Only the supervisor owns this worker. Inference never reads recordings from disk.
import { loadModel } from './voice-model.mjs';
import { LogitsProcessor, LogitsProcessorList } from '@huggingface/transformers';
import { confidenceProbe } from './voice-confidence.mjs';
if (!process.send) throw new Error('Owned IPC is required.');
process.once('disconnect', () => process.exit(0));
const prepare = process.argv[2] === 'prepare';
try {
  const model = await loadModel(prepare);
  if (prepare) {
    await model.dispose();
    const offline = await loadModel(false);
    await offline.dispose();
    process.send({ type: 'prepared' }, () => process.exit(0));
  } else {
    const confidence = confidenceProbe(model.model, LogitsProcessor, LogitsProcessorList);
    process.send({ type: 'ready' });
    let busy = false;
    process.on('message', async job => {
      if (busy) return process.send({ type: 'error' });
      busy = true;
      try {
        if (typeof job.audio !== 'string' || job.audio.length > 10240000) throw new Error('Invalid audio');
        const bytes = Buffer.from(job.audio, 'base64');
        if (!bytes.length || bytes.length % 4 || bytes.length > 16000 * 120 * 4) throw new Error('Invalid audio');
        const audio = new Float32Array(bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.length));
        let energy = 0;
        for (const sample of audio) {
          if (!Number.isFinite(sample) || Math.abs(sample) > 1) throw new Error('Invalid sample');
          energy += sample * sample;
        }
        if (audio.length < 3200 || energy / audio.length < 0.000001) {
          process.send({ type: 'result', text: '' });
        } else {
          confidence.begin();
          const result = await model(audio, { language: 'swedish', task: 'transcribe',
            chunk_length_s: 25, stride_length_s: 3, logits_processor: confidence.processors(), max_new_tokens: 160, return_timestamps: false });
          process.send({ type: 'result', text: confidence.keep() ? String(result.text ?? '').trim().slice(0, 32000) : '' });
        }
      } catch { process.send({ type: 'error' }); }
      finally { busy = false; }
    });
  }
} catch { process.send({ type: 'error' }, () => process.exit(1)); }
