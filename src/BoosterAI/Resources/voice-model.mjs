// Public Swedish KB-Whisper model, Apache-2.0. All model components use the same immutable revision.
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { AutoTokenizer, AutoProcessor, WhisperForConditionalGeneration, AutomaticSpeechRecognitionPipeline, env } from '@huggingface/transformers';
export const MODEL = 'KBLab/kb-whisper-base';
export const REVISION = '1499d2d2f0c7ed545bd6f2eec85287cf8d8c8b38';
export async function loadModel(download = false, progress_callback = undefined) {
  env.cacheDir = path.join(path.dirname(fileURLToPath(import.meta.url)), 'models');
  env.allowRemoteModels = download;
  env.allowLocalModels = true;
  if (!download) globalThis.fetch = () => { throw new Error('Offline inference forbids network requests.'); };
  // Explicit components avoid pipeline auto-discovery consulting remote file lists.
  const source = download ? MODEL : path.join(env.cacheDir, MODEL, REVISION);
  const options = { progress_callback, revision: REVISION, dtype: 'q8', device: 'cpu', local_files_only: !download,
    session_options: { intraOpNumThreads: 2, interOpNumThreads: 1 } };
  const tokenizer = await AutoTokenizer.from_pretrained(source, options);
  const processor = await AutoProcessor.from_pretrained(source, options);
  const model = await WhisperForConditionalGeneration.from_pretrained(source, options);
  return new AutomaticSpeechRecognitionPipeline({ task: 'automatic-speech-recognition', tokenizer, processor, model });
}
