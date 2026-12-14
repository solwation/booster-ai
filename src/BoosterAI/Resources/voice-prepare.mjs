// Setup helpers remain independent of model imports so npm can be installed before loading the model.
import fs from 'node:fs/promises';
import path from 'node:path';
import { createHash } from 'node:crypto';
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
