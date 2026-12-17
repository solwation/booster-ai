// Only the supervisor owns this worker. Inference never reads recordings from disk.
import { CACHE_DIR, loadModel } from './voice-model.mjs';
import { DEFAULT_MODEL, modelProgress, resolveVoiceModel, verifyModelFiles } from './voice-prepare.mjs';
import { LogitsProcessor, LogitsProcessorList } from '@huggingface/transformers';
import { confidenceProbe } from './voice-confidence.mjs';
import { speechSegments } from './voice-segment.mjs';
if (!process.send) throw new Error('Owned IPC is required.');
process.once('disconnect', () => process.exit(0));
const prepare = process.argv[2] === 'prepare';
const modelId = resolveVoiceModel(process.argv[3] || DEFAULT_MODEL).id;
try {
  let lastProgress = 0;
  const report = prepare ? event => {
    const update = modelProgress(event);
    if (!update) return;
    if (event.status === 'progress' && Date.now() - lastProgress < 100) return;
    lastProgress = Date.now();
    process.send(update);
  } : undefined;
  const model = await loadModel(prepare, report, modelId);
  if (prepare) {
    await model.dispose();
    process.send({ type: 'progress', stage: 'verifying' });
    await verifyModelFiles(CACHE_DIR, modelId);
    const offline = await loadModel(false, undefined, modelId);
    await offline.dispose();
    process.send({ type: 'prepared' }, () => process.exit(0));
  } else {
    const confidence = confidenceProbe(model.model, LogitsProcessor, LogitsProcessorList);
    // A released push-to-talk key cancels a running preview without unloading the model (#613).
    // The check runs before every decoder step; the encoder pass itself cannot be interrupted.
    let busy = false, cancelled = false;
    class CancelledError extends Error {}
    class Cancel extends LogitsProcessor {
      _call(ids, logits) { if (cancelled) throw new CancelledError(); return logits; }
    }
    process.send({ type: 'ready' });
    process.on('message', async job => {
      if (job?.type === 'cancel') { if (busy) cancelled = true; return; }
      if (busy) return process.send({ type: 'error' });
      busy = true; cancelled = false;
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
          const processors = confidence.processors();
          processors.push(new Cancel());
          // Long dictations are cut in pauses into segments that fit one Whisper window, instead of the
          // pipeline's fixed 25 s chunks with 3 s stride, which added word errors at chunk seams (#621).
          const texts = [];
          for (const [start, end] of speechSegments(audio, 16000)) {
            if (cancelled) break;
            const result = await model(audio.subarray(start, end), { language: 'swedish', task: 'transcribe',
              logits_processor: processors, max_new_tokens: 160, return_timestamps: false });
            texts.push(String(result.text ?? '').trim());
          }
          const text = texts.filter(Boolean).join(' ');
          process.send(cancelled ? { type: 'cancelled' } : { type: 'result', text: confidence.keep() ? text.slice(0, 32000) : '' });
        }
      } catch (error) { process.send({ type: error instanceof CancelledError ? 'cancelled' : 'error' }); }
      finally { busy = false; }
    });
  }
} catch { process.send({ type: 'error' }, () => process.exit(1)); }
