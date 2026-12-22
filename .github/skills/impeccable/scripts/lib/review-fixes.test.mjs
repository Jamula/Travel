import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import zlib from 'node:zlib';
import { spawn, spawnSync } from 'node:child_process';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { walkDir } from '../detector/node/file-system.mjs';
import { extractOriginal, extractVariant } from '../live-accept.mjs';
import { createManualEditRoutes } from '../live/manual-edit-routes.mjs';
import { countByPage, stageEntry } from '../live/manual-edits-buffer.mjs';
import {
  clearManualApplyTransaction,
  countManualApplyOps,
  isManualApplyTransactionOwnerActive,
  manualApplyTransactionPath,
  readManualApplyTransaction,
  rollbackApplySnapshot,
  rollbackManualApplyTransaction,
  snapshotApplyEventFiles,
  writeManualApplyTransaction,
} from '../live/manual-apply.mjs';
import { acquireSourceLockSync, sourceLockPath, withSourceLockSync } from '../live/source-lock.mjs';
import { resolveProjectSourcePath } from '../live/source-path.mjs';
import { runAgentProcess } from '../live-copy-edit-agent.mjs';
import {
  applySvelteKitLiveAdapter,
  buildSvelteLiveRootComponent,
  detectSvelteKitProject,
  removeSvelteKitLiveAdapter,
  patchSvelteLayout,
  unpatchSvelteLayout,
  SVELTE_LIVE_ROOT_COMPONENT,
  SVELTE_ROOT_MARKER,
} from '../live/sveltekit-adapter.mjs';
import {
  applyTanStackLiveAdapter,
  buildTanStackLiveRootComponent,
  detectTanStackStartProject,
  patchTanStackRoot,
  removeTanStackLiveAdapter,
  unpatchTanStackRoot,
} from '../live/tanstack-adapter.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const scripts = path.resolve(here, '..');

function fixture(t) {
  const root = fs.mkdtempSync(path.join(here, '.review-fixes-'));
  const project = path.join(root, 'project');
  fs.mkdirSync(project);
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  return { root, project };
}

function write(root, file, text) {
  const full = path.join(root, file);
  fs.mkdirSync(path.dirname(full), { recursive: true });
  fs.writeFileSync(full, text);
  return full;
}

function read(root, file) {
  return fs.readFileSync(path.join(root, file), 'utf8');
}

function deadPid() {
  const child = spawnSync(process.execPath, ['-e', ''], { encoding: 'utf8' });
  assert.equal(child.status, 0);
  return child.pid;
}

function setupTanstack(project, dependencies = { '@tanstack/react-start': '1' }) {
  write(project, 'package.json', JSON.stringify({ dependencies }));
  return write(project, 'src/routes/__root.tsx', "import { createRootRoute } from '@tanstack/react-router';\nexport function Root() { return <html><body><Scripts /></body></html>; }\n");
}

function setupSvelte(project) {
  write(project, 'package.json', JSON.stringify({ dependencies: { '@sveltejs/kit': '2' } }));
  write(project, 'src/app.html', '%sveltekit.head% %sveltekit.body%');
  return write(project, 'src/routes/+layout.svelte', '<script>\n  let { children } = $props();\n</script>\n{@render children?.()}\n');
}

function startQuestion(t, project) {
  write(project, 'question.json', JSON.stringify({ title: 'Review', options: [{ id: 'yes', label: 'Yes' }], reroll: true }));
  const child = spawn(process.execPath, [path.join(scripts, 'serve-question.mjs'), '--payload', 'question.json', '--no-open', '--timeout', '10'], {
    cwd: project,
    stdio: ['ignore', 'pipe', 'pipe'],
    env: { ...process.env, IMPECCABLE_QUESTION_DISABLED: '', IMPECCABLE_QUESTION_FORCE: '1' },
  });
  t.after(() => { if (child.exitCode === null) child.kill(); });
  let stdout = '';
  let stderr = '';
  child.stderr.on('data', (chunk) => { stderr += chunk; });
  const ready = new Promise((resolve, reject) => {
    child.on('error', reject);
    child.on('exit', (code) => { if (!stdout.includes('QUESTION URL:')) reject(new Error(`${code}: ${stderr}`)); });
    child.stdout.on('data', (chunk) => {
      stdout += chunk;
      const match = stdout.match(/QUESTION URL: (http:\/\/127\.0\.0\.1:\d+\/)/);
      if (match) resolve(match[1]);
    });
  });
  const exited = new Promise((resolve) => child.on('exit', (code) => resolve({ code, stdout, stderr })));
  return { ready, exited };
}

async function answer(url, origin, data) {
  return fetch(new URL('/answer', url), {
    method: 'POST',
    headers: { 'content-type': 'application/json', ...(origin ? { origin } : {}) },
    body: JSON.stringify(data),
  });
}

test('question answer rejects cross-origin, missing origin, and missing or wrong nonce before accepting the UI nonce', async (t) => {
  const { project } = fixture(t);
  const { ready, exited } = startQuestion(t, project);
  const url = await ready;
  const origin = new URL(url).origin;
  const page = await (await fetch(url)).text();
  const nonce = page.match(/const questionNonce = "([a-f0-9]{48})";/)?.[1];
  assert.ok(nonce);
  assert.match(page, /optionId, steer: steer\(\), nonce: questionNonce/);
  assert.match(page, /optionId: 'reroll', steer: steer\(\), nonce: questionNonce/);
  assert.equal((await answer(url, 'http://127.0.0.1:1', { optionId: 'yes', nonce })).status, 403);
  assert.equal((await answer(url, null, { optionId: 'yes', nonce })).status, 403);
  assert.equal((await answer(url, origin, { optionId: 'yes' })).status, 403);
  assert.equal((await answer(url, origin, { optionId: 'yes', nonce: '0'.repeat(48) })).status, 403);
  assert.equal((await answer(url, origin, { optionId: 'yes', nonce: '😀'.repeat(24) })).status, 403);
  assert.equal((await answer(url, origin, { optionId: 'yes', nonce, steer: 'keep it' })).status, 200);
  const result = await exited;
  assert.equal(result.code, 0);
  assert.match(result.stdout, /ANSWER: \{"optionId":"yes","steer":"keep it"\}/);
});

test('question nonce is distinct across servers and supports the localhost origin alias', async (t) => {
  const { project } = fixture(t);
  const first = startQuestion(t, project);
  const firstUrl = await first.ready;
  const firstPage = await (await fetch(firstUrl)).text();
  const nonce = firstPage.match(/const questionNonce = "([a-f0-9]{48})";/)[1];
  assert.equal((await answer(firstUrl, 'http://localhost:' + new URL(firstUrl).port, { optionId: 'yes', nonce })).status, 200);
  await first.exited;
  const second = startQuestion(t, project);
  const secondUrl = await second.ready;
  const secondPage = await (await fetch(secondUrl)).text();
  assert.notEqual(secondPage.match(/const questionNonce = "([a-f0-9]{48})";/)[1], nonce);
  assert.equal((await answer(secondUrl, new URL(secondUrl).origin, { optionId: 'yes', nonce })).status, 403);
  assert.equal((await answer(secondUrl, new URL(secondUrl).origin, { optionId: 'yes', nonce: secondPage.match(/const questionNonce = "([a-f0-9]{48})";/)[1] })).status, 200);
  await second.exited;
});

test('detector directory scans discover Razor without changing explicit file behavior', async (t) => {
  const { project } = fixture(t);
  const razor = write(project, 'Pages/Home.razor', '<p style="font-family: Inter">Home</p>\n');
  write(project, 'Pages/Other.RAZOR', '<p style="font-family: Inter">Other</p>\n');
  write(project, 'Pages/ignored.txt', '<p style="font-family: Inter">Ignored</p>\n');
  assert.deepEqual(walkDir(project).sort(), [path.join(project, 'Pages', 'Home.razor'), path.join(project, 'Pages', 'Other.RAZOR')].sort());
  const child = spawnSync(process.execPath, [path.join(scripts, 'detect.mjs'), '--json', project], { cwd: project, encoding: 'utf8' });
  assert.equal(child.status, 2, child.stderr);
  const directoryFindings = JSON.parse(child.stdout);
  assert.ok(directoryFindings.some((finding) => finding.file?.endsWith('Home.razor')));
  assert.ok(!directoryFindings.some((finding) => finding.file?.endsWith('ignored.txt')));
  const explicit = spawnSync(process.execPath, [path.join(scripts, 'detect.mjs'), '--json', razor], { cwd: project, encoding: 'utf8' });
  assert.equal(explicit.status, 2, explicit.stderr);
  assert.deepEqual(JSON.parse(explicit.stdout), directoryFindings.filter((finding) => finding.file?.endsWith('Home.razor')));
});

test('variant extraction ignores CSS inside multiline style elements', () => {
  const lines = [
    '<div data-impeccable-variant="original">',
    '<style',
    '  data-impeccable-css="abc">',
    '  p::after { content: "</div>"; }',
    '</style>',
    '<p>Original</p>',
    '</div>',
    '<div data-impeccable-variant="1">',
    '<p>Start</p><style',
    '  title="a > b">',
    '  p::after { content: "</div>"; }',
    '</style><p>End</p>',
    '</div>',
  ];
  const block = { start: 0, end: lines.length - 1 };
  assert.equal(extractOriginal(lines, block).join('\n').trim(), '<p>Original</p>');
  assert.deepEqual(extractVariant(lines, block, 1), ['<p>Start</p> <p>End</p>']);
});

test('image CLI sends only the selected prompt and saves only a validated PNG', (t) => {
  const { root, project } = fixture(t);
  const prompt = write(project, 'prompt.txt', 'only this prompt');
  const output = path.join(project, 'result.png');
  const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGOQD+gDAAGPAP4smeNqAAAAAElFTkSuQmCC', 'base64');
  const crc32 = (bytes) => {
    let crc = 0xffffffff;
    for (const byte of bytes) {
      crc ^= byte;
      for (let bit = 0; bit < 8; bit++) crc = (crc & 1) ? (0xedb88320 ^ (crc >>> 1)) : (crc >>> 1);
    }
    return (crc ^ 0xffffffff) >>> 0;
  };
  const idatData = zlib.deflateSync(Buffer.from([5, 0, 0, 0]));
  const idatChunk = Buffer.alloc(12 + idatData.length);
  idatChunk.writeUInt32BE(idatData.length, 0);
  idatChunk.write('IDAT', 4, 'ascii');
  idatData.copy(idatChunk, 8);
  idatChunk.writeUInt32BE(crc32(idatChunk.subarray(4, 8 + idatData.length)), 8 + idatData.length);
  const idatOffset = 33;
  const idatEnd = idatOffset + 12 + png.readUInt32BE(idatOffset);
  const invalidScanline = Buffer.concat([png.subarray(0, idatOffset), idatChunk, png.subarray(idatEnd)]);
  const preload = write(root, 'fetch.mjs', `process.umask(0o027);
  globalThis.fetch = async (url, options) => {
    const body = JSON.parse(options.body);
    if (url !== 'https://api.openai.com/v1/images/generations' || options.redirect !== 'error' ||
        body.prompt !== 'only this prompt' || body.model !== 'gpt-image-2' || body.output_format !== 'png') throw new Error('wrong request');
    return { ok: true, json: async () => ({ data: [{ b64_json: process.env.IMAGE_TEST_RESPONSE }] }) };
  };`);
  const run = (bytes) => spawnSync(process.execPath, ['--import', pathToFileURL(preload).href, path.join(scripts, 'generate-image.mjs'), '--prompt-file', prompt, '--out', output], {
    cwd: project,
    encoding: 'utf8',
    env: { ...process.env, OPENAI_API_KEY: 'test-key', IMPECCABLE_IMAGE_GEN_FAKE: '', IMAGE_TEST_RESPONSE: bytes.toString('base64') },
  });
  const child = run(png);
  assert.equal(child.status, 0, child.stderr);
  assert.deepEqual(fs.readFileSync(output), png);
  if (process.platform !== 'win32') {
    assert.equal(fs.statSync(output).mode & 0o777, 0o640);
    fs.chmodSync(output, 0o664);
    const replacement = run(png);
    assert.equal(replacement.status, 0, replacement.stderr);
    assert.equal(fs.statSync(output).mode & 0o777, 0o664);
  }
  const withoutImageData = Buffer.concat([png.subarray(0, 33), png.subarray(-12)]);
  const damaged = Buffer.from(png);
  damaged[44] ^= 1;
  for (const bytes of [Buffer.from('not an image'), withoutImageData, damaged, invalidScanline]) {
    const invalid = run(bytes);
    assert.equal(invalid.status, 1);
    assert.match(invalid.stderr, /expected a valid PNG/);
    assert.deepEqual(fs.readFileSync(output), png);
  }
});

test('source lock keeps a replacement acquired after a stale read and serializes live contenders', (t) => {
  const { project } = fixture(t);
  const lock = sourceLockPath('src/Page.html', project);
  fs.mkdirSync(path.dirname(lock), { recursive: true });
  fs.writeFileSync(lock, JSON.stringify({ pid: deadPid(), token: 'stale' }));
  const originalLink = fs.linkSync;
  let replaced = false;
  fs.linkSync = (source, destination) => {
    if (!replaced && String(destination).includes('.retire-') && !String(destination).includes('.owner-')) {
      replaced = true;
      fs.unlinkSync(lock);
      fs.writeFileSync(lock, JSON.stringify({ pid: process.pid, token: 'replacement' }));
    }
    return originalLink(source, destination);
  };
  try {
    assert.throws(() => acquireSourceLockSync('src/Page.html', 'contender', { cwd: project }), { code: 'SOURCE_LOCKED' });
  } finally { fs.linkSync = originalLink; }
  assert.equal(replaced, true);
  assert.equal(JSON.parse(fs.readFileSync(lock, 'utf8')).token, 'replacement');
  fs.unlinkSync(lock);
  const release = acquireSourceLockSync('src/Page.html', 'first', { cwd: project });
  assert.throws(() => acquireSourceLockSync('src/Page.html', 'second', { cwd: project }), { code: 'SOURCE_LOCKED' });
  const moduleUrl = pathToFileURL(path.join(scripts, 'live', 'source-lock.mjs')).href;
  const child = spawnSync(process.execPath, ['--input-type=module', '-e', `import { acquireSourceLockSync } from ${JSON.stringify(moduleUrl)}; try { acquireSourceLockSync('src/Page.html', 'child', { cwd: ${JSON.stringify(project)} }); } catch (err) { console.log(err.code); }`], { encoding: 'utf8' });
  assert.equal(child.status, 0, child.stderr);
  assert.equal(child.stdout.trim(), 'SOURCE_LOCKED');
  assert.equal(withSourceLockSync('src/Other.html', 'other', () => 42, { cwd: project }), 42);
  release();
  fs.writeFileSync(lock, JSON.stringify({ pid: deadPid(), token: 'dead' }), { flag: 'wx' });
  assert.equal(withSourceLockSync('src/Page.html', 'third', () => 7, { cwd: project }), 7);
  fs.writeFileSync(lock, JSON.stringify({ pid: 0, token: 'invalid-owner' }), { flag: 'wx' });
  assert.equal(withSourceLockSync('src/Page.html', 'fourth', () => 8, { cwd: project }), 8);
});

function manualController(project, transactionDir, calls = []) {
  return {
    readTransaction: () => readManualApplyTransaction(project, transactionDir),
    rollbackTransaction: (opts) => {
      calls.push(opts);
      return rollbackManualApplyTransaction({ cwd: project, transactionDir, ...opts });
    },
    countOps: countManualApplyOps,
    writeTransaction: (opts) => writeManualApplyTransaction({ cwd: project, transactionDir, ...opts }),
    clearTransaction: (id) => clearManualApplyTransaction(project, id, transactionDir),
  };
}

function manualRoute(project, transactionDir, calls = []) {
  return createManualEditRoutes({
    cwd: project,
    getToken: () => 'token',
    manualApply: manualController(project, transactionDir, calls),
    getManualEditStatus: () => countByPage(project),
    recordManualEditActivity: () => {},
    env: { IMPECCABLE_LIVE_COPY_AGENT: 'mock', IMPECCABLE_LIVE_COPY_AGENT_MOCK_DELAY_MS: '150', IMPECCABLE_LIVE_COPY_AGENT_MOCK_RESULT: '{"status":"error","message":"intentional"}' },
  });
}

function request(route, search = 'token=token&pageUrl=/&async=1') {
  let status;
  let body;
  const res = {
    writeHead(code) { status = code; },
    end(value) { body = JSON.parse(value); },
  };
  assert.equal(route({ method: 'POST' }, res, new URL('http://localhost/manual-edit-commit?' + search)), true);
  return { status, body };
}

function routeRequest(route, pathname, payload = {}, search = 'token=token&pageUrl=/') {
  let status;
  let body;
  const events = {};
  const req = { method: 'POST', on(event, callback) { events[event] = callback; } };
  const res = { writeHead(code) { status = code; }, end(value) { body = value ? JSON.parse(value) : null; } };
  assert.equal(route(req, res, new URL('http://localhost/' + pathname + '?' + search)), true);
  if (events.data) events.data(JSON.stringify(payload));
  if (events.end) events.end();
  return { status, body };
}

function stage(project) {
  write(project, 'src/Page.html', '<p>old</p>');
  stageEntry(project, {
    id: 'entry-1',
    pageUrl: '/',
    element: {},
    ops: [{ ref: 'ref', tag: 'p', originalText: 'old', newText: 'new', sourceHint: { file: 'src/Page.html', line: 1 } }],
  });
}

test('manual Apply serializes the project before recovery and transaction, including concurrent repair', async (t) => {
  const { root, project } = fixture(t);
  const transactionDir = path.join(root, 'transactions');
  stage(project);
  const calls = [];
  const route = manualRoute(project, transactionDir, calls);
  assert.equal(request(route).status, 202);
  assert.ok(readManualApplyTransaction(project, transactionDir));
  const second = request(route);
  assert.deepEqual(second, { status: 409, body: { error: 'manual_edit_commit_in_progress' } });
  assert.deepEqual(request(route, 'token=token&pageUrl=/&repair=1'), { status: 409, body: { error: 'manual_edit_commit_in_progress' } });
  assert.equal(calls.length, 1);
  await new Promise((resolve) => setTimeout(resolve, 250));
  assert.equal(readManualApplyTransaction(project, transactionDir), null);
  assert.equal(request(route).status, 202);
  await new Promise((resolve) => setTimeout(resolve, 250));
});

test('manual Apply does not treat an existing directory link as a missing file', (t) => {
  const { root, project } = fixture(t);
  const transactionDir = path.join(root, 'transactions');
  const directory = path.join(project, 'directory');
  const link = path.join(project, 'linked.html');
  fs.mkdirSync(directory);
  const batch = { entries: [{ ops: [{ sourceHint: { file: 'linked.html' } }] }] };
  const snapshot = snapshotApplyEventFiles(batch, project);
  assert.deepEqual(snapshot.get('linked.html'), { exists: false, content: '' });
  fs.symlinkSync(directory, link, process.platform === 'win32' ? 'junction' : 'dir');
  assert.equal(snapshotApplyEventFiles(batch, project).has('linked.html'), false);
  assert.throws(() => writeManualApplyTransaction({ cwd: project, transactionDir, batch }), /requires a regular file/);
  const rollback = rollbackApplySnapshot(batch, snapshot, [], undefined, project);
  assert.equal(rollback.rollbackFailures[0]?.file, 'linked.html');
  assert.equal(fs.lstatSync(link).isSymbolicLink(), true);
});

test('manual Apply preserves active transactions and recovers only an inactive owner', (t) => {
  const { root, project } = fixture(t);
  const transactionDir = path.join(root, 'transactions');
  stage(project);
  const transaction = writeManualApplyTransaction({ cwd: project, transactionDir, pageUrl: '/', batch: { entries: [{ id: 'entry-1', ops: [{ sourceHint: { file: 'src/Page.html' } }] }] } });
  assert.equal(isManualApplyTransactionOwnerActive(transaction), true);
  write(project, 'src/Page.html', '<p>writer active</p>');
  assert.deepEqual(request(manualRoute(project, transactionDir)), { status: 409, body: { error: 'manual_edit_transaction_active' } });
  assert.equal(read(project, 'src/Page.html'), '<p>writer active</p>');
  assert.equal(readManualApplyTransaction(project, transactionDir).id, transaction.id);
  const file = manualApplyTransactionPath(project, transactionDir);
  fs.writeFileSync(file, JSON.stringify({ ...transaction, ownerPid: deadPid() }));
  const rollback = rollbackManualApplyTransaction({ cwd: project, transactionDir, pageUrl: '/', recover: true });
  assert.deepEqual(rollback.rolledBackFiles, [path.join('src', 'Page.html')]);
  assert.equal(read(project, 'src/Page.html'), '<p>old</p>');
  assert.equal(readManualApplyTransaction(project, transactionDir), null);
});

test('stash, repair rollback and discard cannot mutate while Apply holds the project lock', (t) => {
  const { root, project } = fixture(t);
  const transactionDir = path.join(root, 'transactions');
  stage(project);
  const calls = [];
  const route = manualRoute(project, transactionDir, calls);
  const release = acquireSourceLockSync('manual-edit-commit', 'apply', { cwd: project });
  try {
    assert.deepEqual(routeRequest(route, 'manual-edit-stash', {
      token: 'token', id: 'abcdef12', pageUrl: '/', element: {},
      ops: [{ ref: 'ref', tag: 'p', originalText: 'old', newText: 'new' }],
    }), { status: 409, body: { error: 'manual_edit_commit_in_progress' } });
    assert.deepEqual(routeRequest(route, 'manual-edit-repair-decision', { token: 'token', action: 'rollback', pageUrl: '/' }),
      { status: 409, body: { error: 'manual_edit_commit_in_progress' } });
    assert.deepEqual(routeRequest(route, 'manual-edit-discard'), { status: 409, body: { error: 'manual_edit_commit_in_progress' } });
    assert.equal(calls.length, 0);
    assert.equal(countByPage(project).totalCount, 1);
  } finally { release(); }
});

test('source endpoint rejects symlinks escaping the canonical project root', (t) => {
  const { root, project } = fixture(t);
  const outside = path.join(root, 'outside');
  fs.mkdirSync(outside);
  fs.writeFileSync(path.join(outside, 'secret.txt'), 'outside');
  write(project, 'src/Page.html', 'inside');
  assert.equal(resolveProjectSourcePath(project, 'src/Page.html').path, fs.realpathSync(path.join(project, 'src/Page.html')));
  assert.equal(resolveProjectSourcePath(project, '../outside/secret.txt').status, 400);
  fs.symlinkSync(outside, path.join(project, 'linked'), process.platform === 'win32' ? 'junction' : 'dir');
  assert.equal(resolveProjectSourcePath(project, 'linked/secret.txt').status, 403);
});

test('copy-edit timeout terminates the process tree before rejecting', async (t) => {
  const { project } = fixture(t);
  const marker = path.join(project, 'late-write');
  const pidFile = path.join(project, 'child-pid');
  const script = path.join(project, 'worker.cjs');
  write(project, 'worker.cjs', `
const { spawn } = require('node:child_process');
const fs = require('node:fs');
const child = spawn(process.execPath, ['-e', 'setTimeout(() => require("node:fs").writeFileSync(process.argv[1], "late"), 1800)', process.argv[2]], { stdio: 'ignore' });
fs.writeFileSync(process.argv[3], String(child.pid));
setInterval(() => {}, 1000);
`);
  t.after(() => {
    if (fs.existsSync(pidFile)) {
      try { process.kill(Number(fs.readFileSync(pidFile, 'utf8')), 'SIGKILL'); } catch {}
    }
  });
  await assert.rejects(runAgentProcess(process.execPath, [script, marker, pidFile], '', {
    cwd: project, env: process.env, logPath: path.join(project, 'worker.log'), timeoutMs: 200,
  }), /timed out/);
  await new Promise((resolve) => setTimeout(resolve, 1900));
  assert.equal(fs.existsSync(marker), false);
});

test('TanStack multiline final import inserts after its declaration and cleanup round-trips', () => {
  const content = "import React from 'react';\nimport {\n  createRootRoute,\n  type RootRouteOptions,\n} from '@tanstack/react-router';\n\nexport const root = 1;\n";
  const patched = patchTanStackRoot(content, '../impeccable/ImpeccableLiveRoot');
  assert.ok(patched.indexOf("import ImpeccableLiveRoot from '../impeccable/ImpeccableLiveRoot';") > patched.indexOf("} from '@tanstack/react-router';"));
  assert.equal(unpatchTanStackRoot(patched), content);
  const noSemicolon = "import {\n  a,\n}\nfrom 'a'\nexport const root = 1;\n";
  assert.equal(patchTanStackRoot(noSemicolon, './live'), "import {\n  a,\n}\nfrom 'a'\nimport ImpeccableLiveRoot from './live';\nexport const root = 1;\n");
  const dynamic = "import ('./side-effect');\nimport.meta.url;\n";
  assert.equal(patchTanStackRoot(dynamic, './live'), "import ImpeccableLiveRoot from './live';\n" + dynamic);
});

test('managed adapter imports survive formatter quote and semicolon changes', () => {
  const tanstack = 'import ImpeccableLiveRoot from "../impeccable/ImpeccableLiveRoot"\nexport const root = 1;\n';
  assert.equal(patchTanStackRoot(tanstack, '../impeccable/ImpeccableLiveRoot'), tanstack);
  assert.equal(unpatchTanStackRoot(tanstack, '../impeccable/ImpeccableLiveRoot'), 'export const root = 1;\n');
  const svelte = '<script>\n  import ImpeccableLiveRoot from "$lib/impeccable/ImpeccableLiveRoot.svelte"\n</script>\n';
  assert.equal(patchSvelteLayout(svelte), patchSvelteLayout(patchSvelteLayout(svelte)));
  assert.doesNotMatch(unpatchSvelteLayout(svelte), /ImpeccableLiveRoot/);
});

test('TanStack rejects Solid Start and preserves a component collision during cleanup', (t) => {
  const { project } = fixture(t);
  setupTanstack(project, { '@tanstack/solid-start': '1' });
  assert.equal(detectTanStackStartProject(project), null);
  setupTanstack(project);
  const detected = detectTanStackStartProject(project);
  assert.ok(detected);
  assert.equal(applyTanStackLiveAdapter({ cwd: project, project: detected, port: 1234 }).inserted, true);
  const root = read(project, detected.rootRoute);
  write(project, detected.componentFile, '/* impeccable-live-tanstack is mentioned by a user */\nexport default function User() {}');
  assert.equal(removeTanStackLiveAdapter({ cwd: project, project: detected }).error, 'tanstack_component_conflict');
  assert.equal(read(project, detected.rootRoute), root);
  assert.match(read(project, detected.componentFile), /User/);
  assert.equal(applyTanStackLiveAdapter({ cwd: project, project: detected, port: 1234 }).error, 'tanstack_component_conflict');
  assert.equal(read(project, detected.rootRoute), root);
  write(project, detected.componentFile, buildTanStackLiveRootComponent(1234));
  assert.equal(removeTanStackLiveAdapter({ cwd: project, project: detected }).removed, true);
  assert.equal(fs.existsSync(path.join(project, detected.componentFile)), false);
  assert.doesNotMatch(read(project, detected.rootRoute), /ImpeccableLiveRoot/);
});

test('SvelteKit marks managed roots, rejects user collisions, and preserves them during cleanup', (t) => {
  const { project } = fixture(t);
  setupSvelte(project);
  assert.ok(detectSvelteKitProject(project));
  const initialLayout = read(project, 'src/routes/+layout.svelte');
  write(project, SVELTE_LIVE_ROOT_COMPONENT, '<script>export let user = true;</script>');
  assert.equal(applySvelteKitLiveAdapter({ cwd: project, port: 1234 }).error, 'sveltekit_component_conflict');
  assert.equal(read(project, 'src/routes/+layout.svelte'), initialLayout);
  assert.equal(read(project, SVELTE_LIVE_ROOT_COMPONENT), '<script>export let user = true;</script>');
  assert.equal(removeSvelteKitLiveAdapter({ cwd: project }).error, 'sveltekit_component_conflict');
  assert.equal(read(project, 'src/routes/+layout.svelte'), initialLayout);
  assert.equal(read(project, SVELTE_LIVE_ROOT_COMPONENT), '<script>export let user = true;</script>');
  fs.unlinkSync(path.join(project, SVELTE_LIVE_ROOT_COMPONENT));
  assert.equal(applySvelteKitLiveAdapter({ cwd: project, port: 1234 }).inserted, true);
  assert.ok(read(project, SVELTE_LIVE_ROOT_COMPONENT).startsWith(SVELTE_ROOT_MARKER));
  assert.equal(applySvelteKitLiveAdapter({ cwd: project, port: 5678 }).inserted, false);
  assert.match(read(project, SVELTE_LIVE_ROOT_COMPONENT), /5678/);
  assert.equal(removeSvelteKitLiveAdapter({ cwd: project }).removed, true);
  assert.equal(fs.existsSync(path.join(project, SVELTE_LIVE_ROOT_COMPONENT)), false);
  assert.doesNotMatch(read(project, 'src/routes/+layout.svelte'), /ImpeccableLiveRoot/);
  write(project, 'src/routes/+layout.svelte', '<script>\n  import ImpeccableLiveRoot from \'$lib/impeccable/ImpeccableLiveRoot.svelte\';\n</script>\n');
  const userLayout = read(project, 'src/routes/+layout.svelte');
  assert.equal(removeSvelteKitLiveAdapter({ cwd: project }).removed, false);
  assert.equal(read(project, 'src/routes/+layout.svelte'), userLayout);
  assert.match(buildSvelteLiveRootComponent(1234), new RegExp(SVELTE_ROOT_MARKER));
});
