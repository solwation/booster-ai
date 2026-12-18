// Public Swedish KB-Whisper models, Apache-2.0. All model components use the same immutable revision.
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { AutoTokenizer, AutoProcessor, WhisperForConditionalGeneration, AutomaticSpeechRecognitionPipeline, env } from '@huggingface/transformers';
import { DEFAULT_MODEL, VOICE_MODELS, resolveVoiceModel, voiceThreads } from './voice-prepare.mjs';
export { DEFAULT_MODEL, VOICE_MODELS, resolveVoiceModel };
export const MODEL = VOICE_MODELS[DEFAULT_MODEL].repo;
export const REVISION = VOICE_MODELS[DEFAULT_MODEL].revision;
export const CACHE_DIR = path.join(path.dirname(fileURLToPath(import.meta.url)), 'models');
export async function loadModel(download = false, progress_callback = undefined, modelId = DEFAULT_MODEL) {
  const spec = resolveVoiceModel(modelId);
  env.cacheDir = CACHE_DIR;
  env.allowRemoteModels = download;
  env.allowLocalModels = true;
  if (!download) globalThis.fetch = () => { throw new Error('Offline inference forbids network requests.'); };
  // Explicit components avoid pipeline auto-discovery consulting remote file lists.
  const source = download ? spec.repo : path.join(env.cacheDir, ...spec.repo.split('/'), spec.revision);
  const options = { progress_callback, revision: spec.revision, dtype: 'q8', device: 'cpu', local_files_only: !download,
    session_options: { intraOpNumThreads: voiceThreads(os.availableParallelism(), spec.id), interOpNumThreads: 1 } };
  const tokenizer = await AutoTokenizer.from_pretrained(source, options);
  const processor = await AutoProcessor.from_pretrained(source, options);
  const model = await WhisperForConditionalGeneration.from_pretrained(source, options);
  return new AutomaticSpeechRecognitionPipeline({ task: 'automatic-speech-recognition', tokenizer, processor, model });
}
