import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { dependencyFingerprint, dependenciesRecorded, canReuseDependencies, recordDependencies, modelProgress } from '../../src/BoosterAI/Resources/voice-prepare.mjs';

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
