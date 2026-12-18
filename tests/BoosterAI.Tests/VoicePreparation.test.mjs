import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { dependencyFingerprint, dependenciesRecorded, canReuseDependencies, recordDependencies, modelProgress, DEFAULT_MODEL, VOICE_MODELS, resolveVoiceModel, verifyModelFiles } from '../../src/BoosterAI/Resources/voice-prepare.mjs';

test('progress reports real transfer bytes and keeps unknown totals unknown', () => {
  assert.deepEqual(modelProgress({status:'progress',file:'onnx/encoder.onnx',loaded:10,total:20}),
    {type:'progress',stage:'model',file:'encoder.onnx',loaded:10,total:20});
  assert.equal(modelProgress({status:'progress',loaded:10,progress:80}).total, undefined);
  assert.equal(modelProgress({status:'progress',loaded:20,total:10}).total, undefined);
  assert.equal(modelProgress({status:'ready'}), null);
});
test('successful dependency marker is reused but lock changes and interrupted writes are not', async () => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'booster-voice-dependencies-'));
  try {
    await fs.writeFile(path.join(directory,'package-lock.json'), JSON.stringify({packages:{}}));
    const fingerprint = await dependencyFingerprint(directory);
    assert.equal(await dependenciesRecorded(directory,fingerprint), false);
    await fs.writeFile(path.join(directory,'dependencies-ready.tmp'), fingerprint);
    assert.equal(await dependenciesRecorded(directory,fingerprint), false);
    await recordDependencies(directory,fingerprint);
    assert.equal(await canReuseDependencies(directory,fingerprint), true);
    await fs.writeFile(path.join(directory,'package-lock.json'), JSON.stringify({packages:{changed:{version:'2'}}}));
    assert.equal(await canReuseDependencies(directory,await dependencyFingerprint(directory)), false);
  } finally { await fs.rm(directory,{recursive:true,force:true}); }
});
test('pre-marker installs can reuse their matching npm tree, never mismatched packages', async () => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'booster-voice-legacy-'));
  try {
    const packages = {'node_modules/@huggingface/transformers':{version:'4.3.2',integrity:'synthetic-integrity'}};
    await fs.mkdir(path.join(directory,'node_modules'));
    await fs.writeFile(path.join(directory,'package-lock.json'),JSON.stringify({packages}));
    await fs.writeFile(path.join(directory,'node_modules/.package-lock.json'),JSON.stringify({packages}));
    const fingerprint=await dependencyFingerprint(directory);
    assert.equal(await canReuseDependencies(directory,fingerprint),true);
    packages['node_modules/@huggingface/transformers'].version='wrong';
    await fs.writeFile(path.join(directory,'node_modules/.package-lock.json'),JSON.stringify({packages}));
    assert.equal(await canReuseDependencies(directory,fingerprint),false);
  } finally { await fs.rm(directory,{recursive:true,force:true}); }
});

import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';

async function supervisorFixture() {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'booster-voice-supervisor-'));
  for (const file of ['voice-supervisor.mjs','voice-prepare.mjs'])
    await fs.copyFile(fileURLToPath(new URL('../../src/BoosterAI/Resources/'+file,import.meta.url)),path.join(directory,file));
  const packages={'node_modules/@huggingface/transformers':{version:'4.3.2',integrity:'synthetic-integrity'}};
  await fs.writeFile(path.join(directory,'package-lock.json'),JSON.stringify({packages}));
  await fs.writeFile(path.join(directory,'voice-worker.mjs'), `
    const fs = await import('node:fs/promises');
    await fs.mkdir('models', {recursive:true});
    await fs.writeFile('models/completed-fixture', 'cached synthetic model');
    if (process.env.VOICE_FIXTURE_FAIL === 'yes') {
      process.send({type:'error'},()=>process.exit(1));
    } else {
      process.send({type:'progress',stage:'model',file:'synthetic.onnx',loaded:10,total:20});
      process.send({type:'progress',stage:'verifying'});
      process.send({type:'prepared'},()=>process.exit(0));
    }
  `);
  await fs.writeFile(path.join(directory,'npm'), `#!${process.execPath}
    const fs = require('node:fs');
    fs.appendFileSync('npm-count', 'install\\n');
    if (process.env.VOICE_FIXTURE_PAUSE === 'yes') {
      fs.writeFileSync('npm-pid', String(process.pid));
      setInterval(()=>{},1000);
    } else {
      fs.mkdirSync('node_modules/@huggingface/transformers',{recursive:true});
      fs.writeFileSync('node_modules/@huggingface/transformers/package.json',JSON.stringify({name:'@huggingface/transformers',type:'module',exports:'./index.js'}));
      fs.writeFileSync('node_modules/@huggingface/transformers/index.js','export const fixture = true;');
      fs.writeFileSync('node_modules/.package-lock.json',fs.readFileSync('package-lock.json'));
    }
  `);
  await fs.chmod(path.join(directory,'npm'),0o700);
  return directory;
}
async function executeSupervisor(directory, env = {}, cancelAfterDependencies = false) {
  const child = spawn(process.execPath,[path.join(directory,'voice-supervisor.mjs'),'prepare'], {
    cwd:directory, env:{...process.env,...env,PATH:directory+path.delimiter+process.env.PATH}, stdio:['pipe','pipe','pipe'],
  });
  let output='', errors='';
  child.stdout.on('data',data=>{ output+=data; }); child.stderr.on('data',data=>{ errors+=data; });
  const closed = new Promise((resolve,reject)=>{ child.once('close',resolve); child.once('error',reject); });
  try {
    if (cancelAfterDependencies) {
      const limit=Date.now()+5000;
      while (Date.now()<limit) {
        try { await fs.access(path.join(directory,'npm-pid')); break; } catch {}
        await new Promise(resolve=>setTimeout(resolve,10));
      }
      await fs.access(path.join(directory,'npm-pid'));
      child.stdin.end();
    }
    const code = await Promise.race([closed,new Promise((_,reject)=>{ const timer=setTimeout(()=>reject(new Error('supervisor timeout')),10000);timer.unref(); })]);
    return {code,events:output.trim().split('\n').filter(Boolean).map(JSON.parse),errors};
  } finally {
    child.stdin.end();
    if (child.exitCode===null && child.signalCode===null) child.kill('SIGKILL');
    await closed;
  }
}
test('supervisor retries model failure without reinstalling completed dependencies or removing cache', {skip:process.platform==='win32'}, async () => {
  const directory=await supervisorFixture();
  try {
    const first=await executeSupervisor(directory,{VOICE_FIXTURE_FAIL:'yes'});
    assert.notEqual(first.code,0);
    assert.equal(first.events.some(event=>event.stage==='dependencies'),true);
    const second=await executeSupervisor(directory);
    assert.equal(second.code,0);
    assert.equal(second.events.some(event=>event.stage==='dependencies'),false);
    assert.equal(second.events.some(event=>event.loaded===10 && event.total===20),true);
    assert.equal(await fs.readFile(path.join(directory,'npm-count'),'utf8'),'install\n');
    assert.equal(await fs.readFile(path.join(directory,'models/completed-fixture'),'utf8'),'cached synthetic model');
  } finally { await fs.rm(directory,{recursive:true,force:true}); }
});
test('cancelled npm stage is reaped and never marked ready', {skip:process.platform==='win32'}, async () => {
  const directory=await supervisorFixture();
  try {
    await executeSupervisor(directory,{VOICE_FIXTURE_PAUSE:'yes'},true);
    const pid=Number(await fs.readFile(path.join(directory,'npm-pid'),'utf8'));
    assert.throws(()=>process.kill(pid,0),{code:'ESRCH'});
    assert.equal(await dependenciesRecorded(directory,await dependencyFingerprint(directory)),false);
  } finally { await fs.rm(directory,{recursive:true,force:true}); }
});

test('voice model catalog defaults to small, pins all revisions and verifies checksums', async () => {
  assert.equal(DEFAULT_MODEL, 'small');
  assert.equal(resolveVoiceModel(undefined).id, 'small');
  assert.equal(resolveVoiceModel('').id, 'small');
  assert.equal(resolveVoiceModel('base').repo, 'KBLab/kb-whisper-base');
  assert.equal(resolveVoiceModel('base').revision, '1499d2d2f0c7ed545bd6f2eec85287cf8d8c8b38');
  assert.equal(resolveVoiceModel('small').repo, 'KBLab/kb-whisper-small');
  assert.equal(resolveVoiceModel('small').revision, '3564d61a42fc210ceaa55a22a96dd64478959c78');
  assert.equal(resolveVoiceModel('medium').repo, 'KBLab/kb-whisper-medium');
  assert.equal(resolveVoiceModel('medium').revision, '0abe10b9d7f75d0902656e5c06c5c4d549604dc5');
  assert.throws(() => resolveVoiceModel('large-v3'));
  for (const id of ['base', 'small', 'medium']) {
    assert.equal(Object.keys(VOICE_MODELS[id].files).length, 7);
    for (const meta of Object.values(VOICE_MODELS[id].files)) {
      assert.match(meta.sha256, /^[0-9a-f]{64}$/);
      assert.ok(meta.size > 0);
    }
  }

  const { createHash } = await import('node:crypto');
  const cacheDir = await fs.mkdtemp(path.join(os.tmpdir(), 'booster-voice-verify-'));
  try {
    const content = Buffer.from('synthetic-pinned-model-file');
    const sha256 = createHash('sha256').update(content).digest('hex');
    const syntheticModels = {
      small: {
        id: 'small',
        repo: 'KBLab/kb-whisper-small',
        revision: 'testrev',
        files: {
          'config.json': { size: content.length, sha256 },
          'onnx/encoder_model_quantized.onnx': { size: content.length, sha256 },
        },
      },
    };
    const root = path.join(cacheDir, 'KBLab', 'kb-whisper-small', 'testrev');
    await fs.mkdir(path.join(root, 'onnx'), { recursive: true });
    await fs.writeFile(path.join(root, 'config.json'), content);
    await fs.writeFile(path.join(root, 'onnx', 'encoder_model_quantized.onnx'), content);
    await verifyModelFiles(cacheDir, 'small', syntheticModels);

    // Corrupting a file fails verification and removes the corrupt file for clean retry.
    const corrupt = Buffer.from('synthetic-corrupted-XX-file');
    await fs.writeFile(path.join(root, 'onnx', 'encoder_model_quantized.onnx'), corrupt);
    await assert.rejects(() => verifyModelFiles(cacheDir, 'small', syntheticModels), /Checksum mismatch/);
    await assert.rejects(() => fs.access(path.join(root, 'onnx', 'encoder_model_quantized.onnx')));
  } finally {
    await fs.rm(cacheDir, { recursive: true, force: true });
  }
});

test('supervisor forwards selected model id to worker in prepare and run modes', {skip:process.platform==='win32'}, async () => {
  const directory = await supervisorFixture();
  try {
    await fs.writeFile(path.join(directory, 'voice-worker.mjs'), `
      const fs = await import('node:fs/promises');
      await fs.writeFile('worker-argv.json', JSON.stringify(process.argv.slice(2)));
      if (process.argv[2] === 'prepare') {
        process.send({ type: 'prepared' }, () => process.exit(0));
      } else {
        process.send({ type: 'ready' });
        process.on('message', () => process.send({ type: 'result', text: 'model:' + process.argv[3] }));
      }
    `);
    const prepChild = spawn(process.execPath, [path.join(directory, 'voice-supervisor.mjs'), 'prepare', 'medium'], {
      cwd: directory, env: { ...process.env, PATH: directory + path.delimiter + process.env.PATH }, stdio: ['pipe', 'pipe', 'pipe'],
    });
    const prepCode = await new Promise(resolve => prepChild.once('close', resolve));
    assert.equal(prepCode, 0);
    assert.deepEqual(JSON.parse(await fs.readFile(path.join(directory, 'worker-argv.json'), 'utf8')), ['prepare', 'medium']);

    const runChild = spawn(process.execPath, [path.join(directory, 'voice-supervisor.mjs'), 'run', 'base'], {
      cwd: directory, env: { ...process.env, PATH: directory + path.delimiter + process.env.PATH }, stdio: ['pipe', 'pipe', 'pipe'],
    });
    try {
      const firstLine = await new Promise((resolve, reject) => {
        let buf = '';
        runChild.stdout.on('data', chunk => {
          buf += chunk;
          const idx = buf.indexOf('\n');
          if (idx >= 0) resolve(buf.slice(0, idx));
        });
        runChild.once('error', reject);
      });
      assert.deepEqual(JSON.parse(firstLine), { type: 'ready' });
      assert.deepEqual(JSON.parse(await fs.readFile(path.join(directory, 'worker-argv.json'), 'utf8')), ['run', 'base']);
    } finally {
      runChild.stdin.end();
      await new Promise(resolve => runChild.once('close', resolve));
    }
  } finally {
    await fs.rm(directory, { recursive: true, force: true });
  }
});
test('voice inference threads follow the physical cores with a floor of 2 and a cap (#613)', async () => {
  const { voiceThreads, VOICE_THREAD_CAP } = await import('../../src/BoosterAI/Resources/voice-prepare.mjs');
  assert.equal(voiceThreads(1), 2);
  assert.equal(voiceThreads(2), 2);
  assert.equal(voiceThreads(4), 2);
  assert.equal(voiceThreads(8), 4);
  assert.equal(voiceThreads(12), 6);
  assert.equal(voiceThreads(16), Math.min(8, VOICE_THREAD_CAP));
  assert.equal(voiceThreads(64), VOICE_THREAD_CAP);
  assert.equal(voiceThreads(undefined), 2);
  assert.equal(voiceThreads(NaN), 2);
  assert.ok(VOICE_THREAD_CAP >= 2);
});
test('each voice model has its own thread cap: Base 4, Small and Medium 8 (#647)', async () => {
  const { voiceThreads, VOICE_THREAD_CAP } = await import('../../src/BoosterAI/Resources/voice-prepare.mjs');
  assert.deepEqual(Object.fromEntries(Object.entries(VOICE_MODELS).map(([id, spec]) => [id, spec.threadCap])), { base: 4, small: 8, medium: 8 });
  assert.equal(voiceThreads(4, 'base'), 2);
  assert.equal(voiceThreads(8, 'base'), 4);
  assert.equal(voiceThreads(12, 'base'), 4);
  assert.equal(voiceThreads(20, 'base'), 4);
  assert.equal(voiceThreads(undefined, 'base'), 2);
  for (const id of ['small', 'medium']) {
    assert.equal(voiceThreads(12, id), 6);
    assert.equal(voiceThreads(20, id), 8);
  }
  // The default model, and an unknown id, keep the shared cap.
  assert.equal(voiceThreads(20), voiceThreads(20, DEFAULT_MODEL));
  assert.equal(voiceThreads(64, 'unknown'), VOICE_THREAD_CAP);
});
test('the loader passes the resolved model to voiceThreads (#647)', async () => {
  const source = await fs.readFile(new URL('../../src/BoosterAI/Resources/voice-model.mjs', import.meta.url), 'utf8');
  assert.match(source, /intraOpNumThreads: voiceThreads\(os\.availableParallelism\(\), spec\.id\)/);
});
