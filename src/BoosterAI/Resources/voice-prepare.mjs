// Setup helpers remain independent of model imports so npm can be installed before loading the model.
import { createReadStream } from 'node:fs';
import fs from 'node:fs/promises';
import path from 'node:path';
import { createHash } from 'node:crypto';

export const DEFAULT_MODEL = 'small';
const SHARED_PREPROCESSOR_SHA256 = 'a6a76d28c93edb273669eb9e0b0636a2bddbb1272c3261e47b7ca6dfdbac1b8d';
const SHARED_TOKENIZER_SHA256 = 'b2eda7f36f7ca45f3be94a568f1623453b4246083013dfe5db3fe43b9b35dd1b';
const SHARED_TOKENIZER_CONFIG_SHA256 = '053e40687c8ad71e74ebab784a129d88b3e768ac156880d8542610b9153af307';

// Public Swedish KB-Whisper models, Apache-2.0. Every revision and file SHA-256 is pinned.
export const VOICE_MODELS = Object.freeze({
  base: Object.freeze({
    id: 'base',
    repo: 'KBLab/kb-whisper-base',
    revision: '1499d2d2f0c7ed545bd6f2eec85287cf8d8c8b38',
    // Most ONNX Runtime threads for one inference: Base is fastest with 4 (#647), Small and Medium with 8 (#613, #646).
    threadCap: 4,
    files: Object.freeze({
      'config.json': Object.freeze({ size: 3622, sha256: 'a405d001093c14cfabce8eaf303321d7ab848c13f16ff52ab138ab9788220bf7' }),
      'generation_config.json': Object.freeze({ size: 3753, sha256: '92e8ce35806d0760959690be2ae4ec1d3b9db8a43f3b55d01035e8f720b394b8' }),
      'preprocessor_config.json': Object.freeze({ size: 339, sha256: SHARED_PREPROCESSOR_SHA256 }),
      'tokenizer.json': Object.freeze({ size: 3931232, sha256: SHARED_TOKENIZER_SHA256 }),
      'tokenizer_config.json': Object.freeze({ size: 282604, sha256: SHARED_TOKENIZER_CONFIG_SHA256 }),
      'onnx/encoder_model_quantized.onnx': Object.freeze({ size: 23123019, sha256: 'f533d80430991d585941328a55307af6a8420496056b6674c6a6470011f73d0f' }),
      'onnx/decoder_model_merged_quantized.onnx': Object.freeze({ size: 158947697, sha256: 'bdc5a362ffbca77aad5afdc4ed8d98dc3b54b44fa648cb1895fdc3a0c2c9f79c' }),
    }),
  }),
  small: Object.freeze({
    id: 'small',
    repo: 'KBLab/kb-whisper-small',
    revision: '3564d61a42fc210ceaa55a22a96dd64478959c78',
    threadCap: 8,
    files: Object.freeze({
      'config.json': Object.freeze({ size: 3690, sha256: '140db3a6a718f234e0b6ddbd12841fde9180b97b8689840601d4f4acc8c1d4e1' }),
      'generation_config.json': Object.freeze({ size: 3911, sha256: '90d06484338974d48edd3c047c304e139e978d1b2b8fd6eef129f4261f52f12f' }),
      'preprocessor_config.json': Object.freeze({ size: 339, sha256: SHARED_PREPROCESSOR_SHA256 }),
      'tokenizer.json': Object.freeze({ size: 3931232, sha256: SHARED_TOKENIZER_SHA256 }),
      'tokenizer_config.json': Object.freeze({ size: 282604, sha256: SHARED_TOKENIZER_CONFIG_SHA256 }),
      'onnx/encoder_model_quantized.onnx': Object.freeze({ size: 92169288, sha256: '61b11cc46d251167fbeb6e423b9d4da8672f14e175afbd974204e534c61652a7' }),
      'onnx/decoder_model_merged_quantized.onnx': Object.freeze({ size: 314495772, sha256: 'd086c6efe30770ed137621c7999145cc757c171306a0e392cb7bb438ac4a08f0' }),
    }),
  }),
  medium: Object.freeze({
    id: 'medium',
    repo: 'KBLab/kb-whisper-medium',
    revision: '0abe10b9d7f75d0902656e5c06c5c4d549604dc5',
    threadCap: 8,
    files: Object.freeze({
      'config.json': Object.freeze({ size: 3592, sha256: '11dcf5ae76605d0870db8e1cbb5edcb2d150d61adec08160800bdd17240572c4' }),
      'generation_config.json': Object.freeze({ size: 3700, sha256: 'b6c99c4eb9645b4229d6d7ec6d662babdf16aafa6acee286897111077cd26bd8' }),
      'preprocessor_config.json': Object.freeze({ size: 339, sha256: SHARED_PREPROCESSOR_SHA256 }),
      'tokenizer.json': Object.freeze({ size: 3931232, sha256: SHARED_TOKENIZER_SHA256 }),
      'tokenizer_config.json': Object.freeze({ size: 282604, sha256: SHARED_TOKENIZER_CONFIG_SHA256 }),
      'onnx/encoder_model_quantized.onnx': Object.freeze({ size: 313154563, sha256: '8cff0cb27e74115473b506b7c50efe05db74117c4e674980a7e15417f6340d9b' }),
      'onnx/decoder_model_merged_quantized.onnx': Object.freeze({ size: 672556230, sha256: 'ca2315e8060b244493fc67a5134ba8584081dadbc06630585eff6a0ad8e4af5c' }),
    }),
  }),
});

export function resolveVoiceModel(modelId) {
  const key = modelId === undefined || modelId === null || modelId === '' ? DEFAULT_MODEL : String(modelId).trim().toLowerCase();
  if (!Object.hasOwn(VOICE_MODELS, key)) throw new Error(`Unsupported voice model: ${key}`);
  return VOICE_MODELS[key];
}

// ONNX Runtime threads for one inference (#613): about one per physical core (half the logical CPUs on SMT machines),
// at least 2 and at most the model's threadCap (VOICE_THREAD_CAP when it has none). Beyond 8 Whisper Small gains little and
// starves the rest of the desktop; Base is fastest with 4, more threads only add synchronisation overhead (#647).
export const VOICE_THREAD_CAP = 8;
export function voiceThreads(logicalCpus, modelId = DEFAULT_MODEL) {
  const cpus = Number.isFinite(logicalCpus) ? Math.floor(logicalCpus) : 0;
  const key = String(modelId ?? '').trim().toLowerCase();
  const cap = Object.hasOwn(VOICE_MODELS, key) ? VOICE_MODELS[key].threadCap ?? VOICE_THREAD_CAP : VOICE_THREAD_CAP;
  return Math.min(cap, Math.max(2, Math.floor(cpus / 2)));
}

function hashFile(filePath) {
  return new Promise((resolve, reject) => {
    const hash = createHash('sha256');
    const stream = createReadStream(filePath);
    stream.on('data', chunk => hash.update(chunk));
    stream.on('end', () => resolve(hash.digest('hex')));
    stream.on('error', reject);
  });
}

export async function verifyModelFiles(cacheDir, modelId, models = VOICE_MODELS) {
  const key = modelId === undefined || modelId === null || modelId === '' ? DEFAULT_MODEL : String(modelId).trim().toLowerCase();
  if (!Object.hasOwn(models, key)) throw new Error(`Unsupported voice model: ${key}`);
  const spec = models[key];
  const root = path.join(cacheDir, ...spec.repo.split('/'), spec.revision);
  for (const [relativePath, expected] of Object.entries(spec.files)) {
    const filePath = path.join(root, ...relativePath.split('/'));
    const stat = await fs.stat(filePath);
    if (stat.size !== expected.size) {
      await fs.rm(filePath, { force: true });
      throw new Error(`Unexpected file size for ${relativePath}`);
    }
    const digest = await hashFile(filePath);
    if (digest !== expected.sha256) {
      await fs.rm(filePath, { force: true });
      throw new Error(`Checksum mismatch for ${relativePath}`);
    }
  }
}

export async function dependencyFingerprint(directory) {
  const lock = await fs.readFile(path.join(directory, 'package-lock.json'));
  return createHash('sha256').update(lock).update(`${process.platform}:${process.arch}:${process.versions.modules}`).digest('hex');
}
export async function dependenciesRecorded(directory, fingerprint) {
  try { return (await fs.readFile(path.join(directory, 'dependencies-ready'), 'utf8')) === fingerprint; }
  catch { return false; }
}
export async function canReuseDependencies(directory, fingerprint) {
  try {
    const recorded = await fs.readFile(path.join(directory, 'dependencies-ready'), 'utf8');
    return recorded === fingerprint;
  } catch { /* Older successful installs have no marker; validate their npm lock before importing. */ }
  try {
    const wanted = JSON.parse(await fs.readFile(path.join(directory, 'package-lock.json'), 'utf8')).packages;
    const installed = JSON.parse(await fs.readFile(path.join(directory, 'node_modules/.package-lock.json'), 'utf8')).packages;
    if (!installed['node_modules/@huggingface/transformers']) return false;
    return Object.entries(installed).every(([name, value]) => wanted[name]?.version === value.version
      && wanted[name]?.integrity === value.integrity);
  } catch { return false; }
}
export async function recordDependencies(directory, fingerprint) {
  const file = path.join(directory, 'dependencies-ready');
  await fs.writeFile(file + '.tmp', fingerprint);
  await fs.rename(file + '.tmp', file);
}
export function modelProgress(event) {
  if (!event || !['initiate', 'download', 'progress', 'done'].includes(event.status)) return null;
  const file = typeof event.file === 'string' ? event.file.split(/[\\/]/).at(-1).slice(0, 160) : undefined;
  const loaded = Number.isSafeInteger(event.loaded) && event.loaded >= 0 ? event.loaded : undefined;
  const total = Number.isSafeInteger(event.total) && event.total > 0 && (loaded === undefined || event.total >= loaded) ? event.total : undefined;
  // Missing sizes, including cache hits, remain indeterminate. Never synthesize percentages from file counts.
  return { type: 'progress', stage: 'model', file, loaded, total };
}
