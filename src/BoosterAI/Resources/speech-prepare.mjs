// Embedded read-aloud voices (#706). Setup helpers import no native code, so npm can install the engine first.
// Piper voices (see docs/DETAILS.md for individual credits and licenses) as converted for sherpa-onnx (same weights plus model metadata), with the
// espeak-ng-data files the Swedish and English voices need (espeak-ng is GPL-3.0-or-later). Every revision, size and SHA-256 is pinned.
import { createReadStream, createWriteStream } from 'node:fs';
import fs from 'node:fs/promises';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { pipeline } from 'node:stream/promises';
import { Readable, Transform } from 'node:stream';

const ESPEAK_FILES = Object.freeze({
  'espeak-ng-data/phondata': Object.freeze({ size: 550424, sha256: '4e0288957874029a8c3c9f41a8f517ad4bf18127046decbdd4b9d1d6807ce3a3' }),
  'espeak-ng-data/phonindex': Object.freeze({ size: 39074, sha256: '3ca7b8fa3b42624e4b0f152707e7a39245fce569aa99ea47c055d9e622fcf0c4' }),
  'espeak-ng-data/phontab': Object.freeze({ size: 55796, sha256: '886f3fa402cb0ba73d483aa8ad000af47a6b7cc06293c75a97913fba68a530f6' }),
  'espeak-ng-data/intonations': Object.freeze({ size: 2040, sha256: '3f8af65fd3eda9759a10f021d61361c120871f463515229c925995c7f90918cc' }),
  'espeak-ng-data/sv_dict': Object.freeze({ size: 47836, sha256: '565f058b14f1c89c6bfa44fc3700793886a39c7818f1037ad1f4961fa7517509' }),
  'espeak-ng-data/en_dict': Object.freeze({ size: 166944, sha256: '71bd330ba8a2e3e8076e631508208ef49449d6147c17b7bd2b4b1e1468292e35' }),
  'espeak-ng-data/lang/gmq/sv': Object.freeze({ size: 25, sha256: '02727d3b25fc82409bd2cd1ebb444fdb2d5d3f3de7f76b95fc9ed9164c3e59c3' }),
  'espeak-ng-data/lang/gmw/en': Object.freeze({ size: 140, sha256: '4605d5330801de3641c6e366d15f129ea1f5ffbce8722642aba01ace07ab9c83' }),
});

export const SPEECH_VOICES = Object.freeze({
  sv: Object.freeze({
    id: 'sv',
    repo: 'csukuangfj/vits-piper-sv_SE-nst-medium',
    revision: '04df2eea5794c14b235bb25f35f69bf4f7d5592d',
    model: 'sv_SE-nst-medium.onnx',
    files: Object.freeze({
      'sv_SE-nst-medium.onnx': Object.freeze({ size: 63104654, sha256: '61dd6f6a45801fb51117a74cff17957428d7156d747b163fa1fbb9c1df26278d' }),
      'tokens.txt': Object.freeze({ size: 763, sha256: '42d1a69ed2b91a51928a711aa228ed9f3dc021c6d359a3e9c4f37eb1d20f80bd' }),
      ...ESPEAK_FILES,
    }),
  }),
  en: Object.freeze({
    id: 'en',
    repo: 'csukuangfj/vits-piper-en_US-ljspeech-medium',
    revision: '34f390d13b9edbaa30c339127de0f9c4c5948c90',
    model: 'en_US-ljspeech-medium.onnx',
    files: Object.freeze({
      'en_US-ljspeech-medium.onnx': Object.freeze({ size: 63531507, sha256: '8ceba58a4b540d4e7e7e24ad079cf0d92762a4fd334e059f12940787c6c37b3d' }),
      'tokens.txt': Object.freeze({ size: 940, sha256: 'ef3a7e4a8d1af0c9d4dc45aaae1a6242ebe24a7ed6f3d025a49eb29682784c6d' }),
      ...ESPEAK_FILES,
    }),
  }),
  'sv-female': Object.freeze({
    id: 'sv-female',
    repo: 'csukuangfj2/vits-piper-sv_SE-alma-medium',
    revision: '234f11acf206105e310f6067fef12773c4da4cfa',
    model: 'sv_SE-alma-medium.onnx',
    files: Object.freeze({
      'sv_SE-alma-medium.onnx': Object.freeze({ size: 63434768, sha256: '7308cc65b47570d31966eaa46c6477662d7457a3a10f5c603825e5a790e70912' }),
      'tokens.txt': Object.freeze({ size: 763, sha256: '42d1a69ed2b91a51928a711aa228ed9f3dc021c6d359a3e9c4f37eb1d20f80bd' }),
      ...ESPEAK_FILES,
    }),
  }),
  'en-male': Object.freeze({
    id: 'en-male',
    repo: 'csukuangfj/vits-piper-en_US-joe-medium',
    revision: 'cda0697165d154bb152754dcdf4ea4ad13650e37',
    model: 'en_US-joe-medium.onnx',
    files: Object.freeze({
      'en_US-joe-medium.onnx': Object.freeze({ size: 63201425, sha256: 'c9dc0dd883bd662937e8986af97efb25636c557469bde904dc4fcc9344cd2918' }),
      'tokens.txt': Object.freeze({ size: 899, sha256: 'da19d3f9a439574f66c072baafced1d1c79f42d8c5981619ea9274a7ab0dbba5' }),
      'espeak-ng-data/lang/gmw/en-US': Object.freeze({ size: 257, sha256: '41534c2a22df5dd4f1052ff9e1a33a3ea7bff5a26b5c02bdad5ba8ddb7524704' }),
      ...ESPEAK_FILES,
    }),
  }),
});

export function resolveSpeechVoice(id) {
  const key = String(id ?? '').trim().toLowerCase();
  if (!Object.hasOwn(SPEECH_VOICES, key)) throw new Error(`Unsupported speech voice: ${key}`);
  return SPEECH_VOICES[key];
}

export function voiceDirectory(cacheDir, spec) {
  return path.join(cacheDir, ...spec.repo.split('/'), spec.revision);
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

/** 'ok', 'missing' or 'damaged' (wrong size or SHA-256). A read error is thrown, never taken for a damaged file. */
async function fileState(filePath, expected) {
  let stat;
  try { stat = await fs.stat(filePath); }
  catch (error) { if (error?.code === 'ENOENT' || error?.code === 'ENOTDIR') return 'missing'; throw error; }
  if (!stat.isFile() || stat.size !== expected.size) return 'damaged';
  return await hashFile(filePath) === expected.sha256 ? 'ok' : 'damaged';
}

async function fileMatches(filePath, expected) {
  try { return await fileState(filePath, expected) === 'ok'; } catch { return false; }
}

/**
 * The voice's files that are missing or damaged. Nothing is deleted (#774): a check at worker start that hit a passing read
 * error (a file held by a virus scanner on the Windows side, say) used to delete a downloaded 63 MB model while its prepared
 * marker stayed. A preparation replaces a damaged file anyway, by renaming a verified download over it.
 */
export async function voiceFileProblems(cacheDir, spec) {
  const root = voiceDirectory(cacheDir, spec);
  const problems = [];
  for (const [relativePath, expected] of Object.entries(spec.files)) {
    const state = await fileState(path.join(root, ...relativePath.split('/')), expected);
    if (state !== 'ok') problems.push({ file: relativePath, state });
  }
  return problems;
}

export async function verifyVoiceFiles(cacheDir, spec) {
  const problems = await voiceFileProblems(cacheDir, spec);
  if (problems.length) throw Object.assign(new Error(`Voice files ${problems[0].state}: ${problems[0].file}`), { code: 'VOICE_INCOMPLETE' });
}

/**
 * Downloads the missing or damaged files of one voice from its pinned revision. Every file lands under a temporary name and
 * is renamed only after its size and SHA-256 match, so an interrupted download never leaves a file that looks complete.
 */
export async function downloadVoice(cacheDir, spec, report, signal, fetchImpl = globalThis.fetch) {
  const root = voiceDirectory(cacheDir, spec);
  const entries = Object.entries(spec.files);
  const total = entries.reduce((sum, [, file]) => sum + file.size, 0);
  let done = 0, last = 0;
  const progress = (file, force) => {
    if (!force && Date.now() - last < 100) return;
    last = Date.now();
    report?.({ type: 'progress', stage: 'model', file: file.split('/').at(-1).slice(0, 160), loaded: done, total });
  };
  for (const [relativePath, expected] of entries) {
    const target = path.join(root, ...relativePath.split('/'));
    if (await fileMatches(target, expected)) { done += expected.size; progress(relativePath, true); continue; }
    await fs.mkdir(path.dirname(target), { recursive: true });
    const url = `https://huggingface.co/${spec.repo}/resolve/${spec.revision}/${relativePath.split('/').map(encodeURIComponent).join('/')}`;
    const response = await fetchImpl(url, { signal, redirect: 'follow' });
    if (!response.ok || !response.body) throw new Error(`Download failed for ${relativePath}`);
    const partial = target + '.part';
    const hash = createHash('sha256');
    let size = 0;
    const meter = new Transform({
      transform(chunk, _, callback) {
        size += chunk.length;
        if (size > expected.size) return callback(new Error(`Unexpected file size for ${relativePath}`));
        hash.update(chunk); done += chunk.length; progress(relativePath, false);
        callback(null, chunk);
      },
    });
    try {
      await pipeline(Readable.fromWeb(response.body), meter, createWriteStream(partial), { signal });
      if (size !== expected.size || hash.digest('hex') !== expected.sha256) throw new Error(`Checksum mismatch for ${relativePath}`);
      await fs.rename(partial, target);
    } catch (error) {
      await fs.rm(partial, { force: true });
      throw error;
    }
    progress(relativePath, true);
  }
  report?.({ type: 'progress', stage: 'verifying' });
  await verifyVoiceFiles(cacheDir, spec);
}

/** Interleaved signed 16-bit little-endian PCM, the format every host player accepts. */
export function toPcm16(samples) {
  const pcm = Buffer.alloc(samples.length * 2);
  for (let i = 0; i < samples.length; i++) {
    const value = Number.isFinite(samples[i]) ? Math.max(-1, Math.min(1, samples[i])) : 0;
    pcm.writeInt16LE(Math.round(value * 32767), i * 2);
  }
  return pcm;
}

export async function dependencyFingerprint(directory) {
  const lock = await fs.readFile(path.join(directory, 'package-lock.json'));
  return createHash('sha256').update(lock).update(`${process.platform}:${process.arch}:${process.versions.modules}`).digest('hex');
}
export async function dependenciesRecorded(directory, fingerprint) {
  try { return (await fs.readFile(path.join(directory, 'dependencies-ready'), 'utf8')) === fingerprint; }
  catch { return false; }
}
export async function recordDependencies(directory, fingerprint) {
  const file = path.join(directory, 'dependencies-ready');
  await fs.writeFile(file + '.tmp', fingerprint);
  await fs.rename(file + '.tmp', file);
}
