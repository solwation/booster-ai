// Embedded read-aloud (#706): installs the engine and one pinned voice ("prepare"), or synthesizes text read from stdin ("run").
// The text arrives only on stdin and is never logged, written to disk or sent anywhere. Closing stdin ends this process and
// everything it started, also across the Windows/WSL boundary.
import { spawn } from 'node:child_process';
import { createRequire } from 'node:module';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { dependencyFingerprint, dependenciesRecorded, downloadVoice, recordDependencies, resolveSpeechVoice, toPcm16,
  voiceDirectory, voiceFileProblems } from './speech-prepare.mjs';

const directory = path.dirname(fileURLToPath(import.meta.url));
const CACHE_DIR = path.join(directory, 'models');
const MAX_TEXT = 20000;
const prepare = process.argv[2] === 'prepare';
const send = value => process.stdout.write(JSON.stringify(value) + '\n');
const abort = new AbortController();
let child = null, stopping = false, busy = false, cancelled = false;

function stop() {
  if (stopping) return;
  stopping = true;
  abort.abort();
  if (child && child.exitCode === null && child.signalCode === null) {
    try { process.kill(-child.pid, 'SIGKILL'); } catch { try { child.kill('SIGKILL'); } catch {} }
  }
  process.exit(0);
}
process.on('SIGTERM', stop);
process.on('SIGINT', stop);
process.stdout.on('error', stop);

function run(command, args) {
  return new Promise((resolve, reject) => {
    child = spawn(command, args, {
      cwd: directory, detached: true, stdio: ['ignore', 'ignore', 'ignore'],
      env: { ...process.env, npm_config_update_notifier: 'false' },
    });
    child.once('error', reject);
    child.once('close', code => { child = null; code === 0 ? resolve() : reject(new Error('npm failed')); });
  });
}

async function install() {
  send({ type: 'progress', stage: 'checking' });
  const fingerprint = await dependencyFingerprint(directory);
  if (await dependenciesRecorded(directory, fingerprint)) {
    try { loadEngine(); return; } catch { /* Reinstall a damaged tree below. */ }
  }
  await fs.rm(path.join(directory, 'dependencies-ready'), { force: true });
  send({ type: 'progress', stage: 'dependencies' });
  await run('npm', ['ci', '--no-audit', '--no-fund', '--omit=dev']);
  if (stopping) return;
  loadEngine();
  await recordDependencies(directory, fingerprint);
}

function loadEngine() {
  return createRequire(path.join(directory, 'package.json'))('sherpa-onnx-node');
}

async function loadVoice(sherpa, spec) {
  const root = voiceDirectory(CACHE_DIR, spec);
  return sherpa.OfflineTts.createAsync({
    model: {
      vits: { model: path.join(root, spec.model), tokens: path.join(root, 'tokens.txt'), dataDir: path.join(root, 'espeak-ng-data') },
      numThreads: Math.min(4, Math.max(1, Math.floor(os.availableParallelism() / 2))),
      provider: 'cpu',
      debug: false,
    },
    maxNumSentences: 1,
  });
}

async function speak(tts, text) {
  cancelled = false;
  const audio = await tts.generateAsync({ text, sid: 0, speed: 1.0, onProgress: () => !cancelled });
  if (cancelled) return send({ type: 'cancelled' });
  const samples = audio?.samples;
  if (!samples?.length) return send({ type: 'error' });
  send({ type: 'audio', rate: audio.sampleRate, pcm: toPcm16(samples).toString('base64') });
}

try {
  if (Number(process.versions.node.split('.')[0]) < 22) { send({ type: 'node' }); process.exit(1); }
  const spec = resolveSpeechVoice(process.argv[3]);
  const input = createInterface({ input: process.stdin, crlfDelay: Infinity });
  input.on('close', stop);
  if (prepare) {
    await install();
    if (!stopping) await downloadVoice(CACHE_DIR, spec, send, abort.signal);
    if (!stopping) {
      // A successful load proves the engine, the voice and its phoneme data work together offline.
      await loadVoice(loadEngine(), spec);
      send({ type: 'prepared' });
      process.exit(0);
    }
  } else {
    globalThis.fetch = () => { throw new Error('Offline synthesis forbids network requests.'); };
    // A missing or damaged file is reported, never deleted (#774): BoosterAI then shows the voice as incomplete.
    if ((await voiceFileProblems(CACHE_DIR, spec)).length) { send({ type: 'incomplete' }); process.exit(1); }
    const tts = await loadVoice(loadEngine(), spec);
    input.on('line', line => {
      if (line.length > MAX_TEXT * 6 + 100) { send({ type: 'error' }); return stop(); }
      let job;
      try { job = JSON.parse(line); } catch { return send({ type: 'error' }); }
      if (job?.type === 'cancel') { if (busy) cancelled = true; return; }
      if (busy || job?.type !== 'speak' || typeof job.text !== 'string' || !job.text.trim() || job.text.length > MAX_TEXT)
        return send({ type: 'error' });
      busy = true;
      speak(tts, job.text).catch(() => send({ type: 'error' })).finally(() => { busy = false; });
    });
    send({ type: 'ready' });
  }
} catch (error) {
  if (!stopping) { send({ type: error?.code === 'ENOENT' ? 'node' : 'error' }); process.exit(1); }
}
