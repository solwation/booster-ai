// A lightweight parent stays responsive while native ONNX inference runs in its owned child.
// Closing the desktop's stdin releases the child even across the Windows/WSL boundary.
import { fork, spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
import fs from 'node:fs/promises';
import { DEFAULT_MODEL, dependencyFingerprint, canReuseDependencies, recordDependencies, resolveVoiceModel } from './voice-prepare.mjs';
const directory = path.dirname(fileURLToPath(import.meta.url));
const prepare = process.argv[2] === 'prepare';
const send = value => process.stdout.write(JSON.stringify(value) + '\n');
let child = null, stopping = false, busy = false;
function killChild() {
  if (!child || child.exitCode !== null || child.signalCode !== null) return;
  // Both npm and inference own a separate process group. Kill the group, then reap the child.
  try { process.kill(-child.pid, 'SIGKILL'); } catch { try { child.kill('SIGKILL'); } catch {} }
}
function stop() {
  if (stopping) return;
  stopping = true;
  if (!child || child.exitCode !== null || child.signalCode !== null) process.exit(0);
  child.once('close', () => process.exit(0));
  killChild();
}
process.on('SIGTERM', stop);
process.on('SIGINT', stop);
process.stdout.on('error', stop);
const input = createInterface({ input: process.stdin, crlfDelay: Infinity });
input.on('close', stop);
input.on('line', line => {
  if (line.length > 10241000) { send({ type: 'error' }); return stop(); }
  try {
    const job = JSON.parse(line);
    if (job.type === 'quit') return stop();
    // Cancels the running job only; the job still answers once, with 'cancelled' or its result (#613).
    if (job.type === 'cancel') { if (busy && child?.connected) child.send({ type: 'cancel' }); return; }
    if (prepare || busy || !child?.connected || job.type !== 'transcribe') throw new Error();
    busy = true;
    child.send({ audio: job.audio });
  } catch { send({ type: 'error' }); }
});
async function run(command, args) {
  await new Promise((resolve, reject) => {
    child = spawn(command, args, {
      cwd: directory, detached: true, stdio: ['ignore', 'ignore', 'ignore'],
      env: { ...process.env, npm_config_update_notifier: 'false', ONNXRUNTIME_NODE_INSTALL: 'skip' },
    });
    child.once('error', reject);
    child.once('close', code => code === 0 ? resolve() : reject(new Error()));
  });
}
async function verifyDependencies() {
  await run(process.execPath, ['--input-type=module', '-e', "await import('@huggingface/transformers')"]);
}
async function install() {
  send({ type: 'progress', stage: 'checking' });
  const fingerprint = await dependencyFingerprint(directory);
  let reusable = false;
  if (await canReuseDependencies(directory, fingerprint)) {
    try { await verifyDependencies(); reusable = true; await recordDependencies(directory, fingerprint); } catch { if (stopping) return; }
  }
  if (!reusable && !stopping) {
    // Invalidate before npm modifies its tree. Only a successful import may create a new marker.
    await fs.rm(path.join(directory, 'dependencies-ready'), { force: true });
    send({ type: 'progress', stage: 'dependencies' });
    await run('npm', ['ci', '--no-audit', '--no-fund']);
    if (stopping) return;
    await verifyDependencies();
    if (stopping) return;
    await recordDependencies(directory, fingerprint);
  }
  if (stopping) return;
  send({ type: 'progress', stage: 'model' });
}
try {
  if (Number(process.versions.node.split('.')[0]) < 22) { send({ type: 'node' }); process.exit(1); }
  const modelId = resolveVoiceModel(process.argv[3] || DEFAULT_MODEL).id;
  if (prepare) await install();
  if (!stopping) {
    const workerArgs = [prepare ? 'prepare' : 'run', modelId];
    const heapMb = modelId === 'medium' ? 2048 : 1024;
    child = fork(path.join(directory, 'voice-worker.mjs'), workerArgs, {
      cwd: directory, detached: true, stdio: ['ignore', 'ignore', 'ignore', 'ipc'],
      execArgv: [`--max-old-space-size=${heapMb}`],
    });
    child.on('message', message => {
      if (message.type === 'result' || message.type === 'cancelled' || message.type === 'error') busy = false;
      send(message);
    });
    child.once('error', () => { send({ type: 'error' }); stop(); });
    child.once('close', code => { if (!stopping) process.exit(code === 0 && prepare ? 0 : 1); });
  }
} catch (error) { if (!stopping) { send({ type: error?.code === 'ENOENT' ? 'node' : 'error' }); stop(); } }
