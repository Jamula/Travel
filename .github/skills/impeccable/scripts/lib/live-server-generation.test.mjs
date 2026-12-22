import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { promisify } from 'node:util';
import { postReply } from '../live-poll.mjs';
import { createLiveSessionStore } from '../live/session-store.mjs';
import { writeLiveServerInfo } from './impeccable-paths.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const server = path.resolve(here, '..', 'live-server.mjs');
const runCli = promisify(execFile);

const preload = `
import childProcess from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { syncBuiltinESMExports } from 'node:module';
import { promisify } from 'node:util';
const original = childProcess.execFile;
function gatedExec(file, args, options, callback) {
  if (typeof options === 'function') { callback = options; options = {}; }
  if (path.basename(args[0]) !== 'live-wrap.mjs') return original(file, args, options, callback);
  const id = args[args.indexOf('--id') + 1];
  fs.writeFileSync(path.join(process.cwd(), 'started-' + id), '');
  const timer = setInterval(() => {
    if (!fs.existsSync(path.join(process.cwd(), 'release-' + id))) return;
    clearInterval(timer);
    callback(null, JSON.stringify({ file: 'src/Page.html', sourceFile: 'src/Page.html', previewMode: 'source' }) + '\\n', '');
  }, 10);
  return {};
}
gatedExec[promisify.custom] = (...args) => new Promise((resolve, reject) => {
  gatedExec(...args, (error, stdout, stderr) => error ? reject(error) : resolve({ stdout, stderr }));
});
childProcess.execFile = gatedExec;
syncBuiltinESMExports();
`;

async function waitFor(check, description) {
  const deadline = Date.now() + 5000;
  while (Date.now() < deadline) {
    const value = await check();
    if (value) return value;
    await new Promise((resolve) => setTimeout(resolve, 15));
  }
  assert.fail('Timed out waiting for ' + description);
}

async function startServer(t, { legacyDeferred = false } = {}) {
  const root = fs.mkdtempSync(path.join(here, '.live-server-generation-'));
  const project = path.join(root, 'project');
  fs.mkdirSync(project);
  fs.mkdirSync(path.join(project, '.git'));
  const hook = path.join(root, 'preflight.mjs');
  fs.writeFileSync(hook, preload);
  let legacyFile;
  if (legacyDeferred) {
    const key = createHash('sha1').update(fs.realpathSync(project)).digest('hex').slice(0, 16);
    legacyFile = path.join(root, 'impeccable-live', key, 'deferred-svelte-component-accepts.json');
    fs.mkdirSync(path.dirname(legacyFile), { recursive: true });
    fs.writeFileSync(legacyFile, 'not a readable queue');
  }
  const child = spawn(process.execPath, ['--import', pathToFileURL(hook).href, server], {
    cwd: project,
    stdio: ['ignore', 'pipe', 'pipe'],
    env: { ...process.env, TMP: root, TEMP: root, TMPDIR: root },
  });
  let output = '';
  let errors = '';
  child.stdout.on('data', (chunk) => { output += chunk; });
  child.stderr.on('data', (chunk) => { errors += chunk; });
  const exited = new Promise((resolve) => {
    child.once('exit', resolve);
    child.once('error', resolve);
  });
  t.after(async () => {
    if (child.exitCode === null && child.signalCode === null) child.kill();
    await exited;
    fs.rmSync(root, { recursive: true, force: true });
  });
  const ready = await waitFor(() => {
    if (child.exitCode !== null) assert.fail('Live server exited: ' + errors);
    const port = output.match(/running on http:\/\/localhost:(\d+)/)?.[1];
    const token = output.match(/Token: ([^\s]+)/)?.[1];
    return port && token ? { port, token } : null;
  }, 'live server startup');
  const base = `http://127.0.0.1:${ready.port}`;
  const token = ready.token;
  async function request(route, data, query = {}) {
    const url = new URL(route, base);
    url.search = new URLSearchParams({ token, ...query });
    const response = await fetch(url, data ? {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ token, ...data }),
    } : {});
    assert.equal(response.status, 200);
    return response.json();
  }
  function poll(types = 'generate') {
    const result = request('/poll', null, { types, timeout: 4000, leaseMs: 30000 });
    result.catch(() => {});
    return result;
  }
  return { project, request, poll, base, token, legacyFile, readWarnings: () => errors };
}

test('live script declares integrity matching the lazy-loaded loopback assets', async (t) => {
  const { base, token } = await startServer(t);
  const live = await fetch(`${base}/live.js?${new URLSearchParams({ token })}`);
  assert.equal(live.status, 200);
  assert.match(live.headers.get('content-type'), /charset=utf-8/i);
  const source = await live.text();
  const integrity = JSON.parse(source.match(/__IMPECCABLE_ASSET_INTEGRITY__ = ([^\n]+);/)?.[1]);
  for (const origin of ['null', 'http://preview.local:5000']) {
    for (const route of ['/detect.js', '/modern-screenshot.js']) {
      const asset = await fetch(`${base}${route}`, { headers: { Origin: origin } });
      assert.equal(asset.status, 200);
      assert.match(asset.headers.get('content-type'), /charset=utf-8/i);
      assert.equal(asset.headers.get('access-control-allow-origin'), '*');
      assert.equal(integrity[route], `sha384-${createHash('sha384').update(Buffer.from(await asset.arrayBuffer())).digest('base64')}`);
    }
    const liveFromPreview = await fetch(`${base}/live.js?${new URLSearchParams({ token })}`, { headers: { Origin: origin } });
    assert.equal(liveFromPreview.headers.get('access-control-allow-origin'), null);
    await liveFromPreview.body.cancel();
  }
});

test('startup reports a legacy deferred accept queue without importing it', async (t) => {
  const { project, legacyFile, readWarnings } = await startServer(t, { legacyDeferred: true });
  await waitFor(() => readWarnings().includes('Legacy deferred Svelte accepts were not imported:'), 'legacy queue warning');
  assert.ok(readWarnings().includes(legacyFile));
  assert.equal(fs.readFileSync(legacyFile, 'utf8'), 'not a readable queue');
  assert.equal(fs.existsSync(path.join(project, '.impeccable', 'live', path.basename(legacyFile))), false);
});

test('live server rejects excess idle polls and releases capacity when they disconnect', async (t) => {
  const { base, token, request } = await startServer(t);
  const controller = new AbortController();
  t.after(() => controller.abort());
  const url = `${base}/poll?${new URLSearchParams({ token, timeout: '10000' })}`;
  const parked = Array.from({ length: 17 }, () => fetch(url, { signal: controller.signal }));
  assert.equal((await Promise.race(parked)).status, 429);
  controller.abort();
  await Promise.allSettled(parked);
  await waitFor(async () => !(await request('/status')).agentPolling, 'polls to disconnect');
  for (const timeout of [0, 100]) {
    assert.deepEqual(await request('/poll', null, { timeout }), { type: 'timeout' });
    assert.equal((await request('/status')).agentPolling, false);
  }
});

function journal(project, id) {
  return fs.readFileSync(path.join(project, '.impeccable', 'live', 'sessions', id + '.jsonl'), 'utf8')
    .trim().split('\n').map((line) => JSON.parse(line).event);
}

function generate(id) {
  return {
    type: 'generate', id, count: 3, action: 'bolder', pageUrl: '/',
    element: { id: 'target', tagName: 'p', outerHTML: '<p id="target">test</p>' },
  };
}

function release(project, id) {
  fs.writeFileSync(path.join(project, 'release-' + id), '');
}

async function started(project, id) {
  await waitFor(() => fs.existsSync(path.join(project, 'started-' + id)), 'preflight start');
}

test('poll reply and completion CLIs authenticate outside the JSON body', async (t) => {
  const { base, token, project, request } = await startServer(t);
  const generateId = 'aabbcc06';
  const completeId = 'aabbcc07';
  const cliOptions = { cwd: project, timeout: 5000 };
  await request('/events', generate(generateId));
  await request('/events', generate(completeId));
  const reply = (body, authorization) => fetch(`${base}/poll`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', ...(authorization && { Authorization: authorization }) },
    body,
  });

  const legacyBody = JSON.stringify({ token, id: completeId, type: 'complete' });
  const legacy = await reply(legacyBody);
  assert.equal(legacy.status, 401);
  await legacy.body.cancel();
  const wrongCredential = await reply('not JSON', 'Bearer invalid');
  assert.equal(wrongCredential.status, 401);
  await wrongCredential.body.cancel();
  const invalidBody = await reply('null', `Bearer ${token}`);
  assert.equal(invalidBody.status, 400);
  await invalidBody.body.cancel();
  const redundantToken = await reply(legacyBody, `Bearer ${token}`);
  assert.equal(redundantToken.status, 400);
  assert.match((await redundantToken.json()).error, /only in the Authorization header/);
  assert.deepEqual((await request('/status')).pendingEvents.map(entry => entry.id), [generateId, completeId]);

  await runCli(process.execPath, [path.join(here, '..', 'live-poll.mjs'), '--reply', generateId, 'done', '--file', 'src/Page.html'], cliOptions);
  assert.equal(journal(project, generateId).at(-1).type, 'agent_done');
  assert.deepEqual((await request('/status')).pendingEvents.map(entry => entry.id), [completeId]);

  const completeScript = path.join(here, '..', 'live-complete.mjs');
  const { stdout } = await runCli(process.execPath, [completeScript, '--id', completeId], cliOptions);
  assert.equal(JSON.parse(stdout).phase, 'completed');
  assert.equal(journal(project, completeId).at(-1).type, 'complete');
  assert.deepEqual((await request('/status')).pendingEvents, []);

  const unknownId = 'aabbcc08';
  await assert.rejects(runCli(process.execPath, [completeScript, '--id', unknownId], cliOptions),
    error => error.code === 1 && /unknown_poll_reply_id/.test(error.stderr));
  assert.equal(fs.existsSync(path.join(project, '.impeccable', 'live', 'sessions', `${unknownId}.jsonl`)), false);
});

test('poll replies reject non-loopback HTTP endpoints before sending credentials', async (t) => {
  const request = t.mock.method(globalThis, 'fetch', async () => Response.json({ ok: true }));
  for (const base of ['https://127.0.0.1:12345', 'http://example.test:12345', 'http://user:pass@127.0.0.1:12345']) {
    await assert.rejects(postReply(base, 'test-token', { id: 'aabbcc01', type: 'done' }), /require a loopback HTTP endpoint/);
  }
  assert.equal(request.mock.callCount(), 0);
});

test('poll replies require a positive acknowledgement and explain authentication failures', async (t) => {
  const base = 'http://127.0.0.1:12345';
  const reply = { id: 'aabbcc01', type: 'complete' };
  let response = Response.json({});
  t.mock.method(globalThis, 'fetch', async () => response);
  await assert.rejects(postReply(base, 'test-token', reply), /Invalid Live poll acknowledgement/);
  response = Response.json({ ok: false });
  await assert.rejects(postReply(base, 'test-token', reply), /Invalid Live poll acknowledgement/);
  response = Response.json({ error: 'Unauthorized' }, { status: 401 });
  await assert.rejects(postReply(base, 'test-token', reply), {
    code: 'AUTH_FAILED',
    message: /live-server\.mjs" stop && .*live\.mjs"\nReload the app/,
  });
});

test('completion journals only definite connection refusals as offline', async (t) => {
  const project = fs.mkdtempSync(path.join(here, '.live-completion-'));
  t.after(() => fs.rmSync(project, { recursive: true, force: true }));
  fs.mkdirSync(path.join(project, '.git'));
  writeLiveServerInfo(project, { pid: process.pid, port: 12345, token: randomUUID() });
  const hook = path.join(project, 'transport.mjs');
  fs.writeFileSync(hook, `
globalThis.fetch = async () => {
  const cause = Object.assign(new Error('Simulated transport failure'), { code: process.env.LIVE_TEST_TRANSPORT_ERROR });
  throw new TypeError('fetch failed', { cause });
};
`);
  const id = 'aabbcc09';
  const completeScript = path.join(here, '..', 'live-complete.mjs');
  const complete = (code) => runCli(process.execPath, ['--import', pathToFileURL(hook).href, completeScript, '--id', id], {
    cwd: project,
    timeout: 5000,
    env: { ...process.env, LIVE_TEST_TRANSPORT_ERROR: code },
  });

  await assert.rejects(complete('ECONNRESET'), error => error.code === 1 && /Completion failed: fetch failed/.test(error.stderr));
  assert.equal(fs.existsSync(path.join(project, '.impeccable', 'live', 'sessions', `${id}.jsonl`)), false);
  const { stdout } = await complete('ECONNREFUSED');
  assert.equal(JSON.parse(stdout).phase, 'completed');
  assert.equal(journal(project, id).at(-1).type, 'complete');
});

function assertNoDelivery(events) {
  assert.ok(events.some((event) => event.type === 'agent_phase' && event.phase === 'picked_up'));
  assert.ok(events.some((event) => event.type === 'agent_phase' && event.phase === 'scaffolding'));
  assert.ok(!events.some((event) => event.type === 'agent_phase'
    && ['source_ready', 'scaffold_fallback', 'generation_ready'].includes(event.phase)));
  assert.equal(events.filter((event) => event.type === 'generate').length, 1);
  assert.ok(!events.some((event) => event.type === 'generate' && (event.scaffoldAttempted || event.generationReadyAt)));
}

for (const type of ['accept', 'discard']) {
  for (const parked of [false, true]) {
    test(`${type} retires ${parked ? 'a parked' : 'an immediate'} generation poll while preflight is awaiting`, async (t) => {
      const { project, request, poll } = await startServer(t);
      const id = type === 'accept' ? 'aabbcc01' : 'aabbcc02';
      let delivery;
      if (parked) {
        delivery = poll();
        await waitFor(async () => (await request('/status')).agentPolling, 'parked poll');
      }
      assert.deepEqual(await request('/events', generate(id)), { ok: true });
      if (!parked) delivery = poll();
      await started(project, id);
      assert.deepEqual(await request('/events', type === 'accept' ? { type, id, variantId: '1' } : { type, id }), { ok: true });
      assert.deepEqual((await request('/status')).pendingEvents.map((entry) => entry.type), [type]);
      release(project, id);
      assert.deepEqual(await delivery, { type: 'timeout' });
      assertNoDelivery(journal(project, id));
      const status = await request('/status');
      assert.deepEqual(status.pendingEvents.map((entry) => entry.type), [type]);
      assert.equal(status.activeSessions.find((session) => session.id === id).generationCanceled, true);
      const next = await poll(type);
      assert.equal(next.type, type);
      assert.equal(next.id, id);
    });
  }
}

test('removing a leased generation from the queue without a cancellation fence still returns timeout', async (t) => {
  const { base, token, project, request, poll } = await startServer(t);
  const id = 'aabbcc03';
  assert.deepEqual(await request('/events', generate(id)), { ok: true });
  const delivery = poll();
  await started(project, id);
  await postReply(base, token, { type: 'complete', id, sourceEventType: 'generate' });
  assert.deepEqual((await request('/status')).pendingEvents, []);
  release(project, id);
  assert.deepEqual(await delivery, { type: 'timeout' });
  assertNoDelivery(journal(project, id));
  assert.equal(journal(project, id).at(-1).type, 'complete');
  assert.deepEqual((await request('/status')).pendingEvents, []);
});

test('a durable cancellation fence retires a still-queued generation when preflight settles', async (t) => {
  const { project, request, poll } = await startServer(t);
  const id = 'aabbcc05';
  assert.deepEqual(await request('/events', generate(id)), { ok: true });
  const delivery = poll();
  await started(project, id);
  createLiveSessionStore({ cwd: project }).appendEvent({ type: 'accept_intent', id, variantId: '1' });
  assert.deepEqual((await request('/status')).pendingEvents.map((entry) => entry.type), ['generate']);
  release(project, id);
  assert.deepEqual(await delivery, { type: 'timeout' });
  assertNoDelivery(journal(project, id));
  assert.deepEqual((await request('/status')).pendingEvents, []);
});

test('an active generation still journals and returns the completed preflight', async (t) => {
  const { project, request, poll } = await startServer(t);
  const id = 'aabbcc04';
  assert.deepEqual(await request('/events', generate(id)), { ok: true });
  const delivery = poll();
  await started(project, id);
  release(project, id);
  const event = await delivery;
  assert.equal(event.type, 'generate');
  assert.equal(event.id, id);
  assert.equal(event.scaffoldAttempted, true);
  assert.equal(event.scaffold.sourceFile, 'src/Page.html');
  assert.equal(typeof event.generationReadyAt, 'number');
  const events = journal(project, id);
  assert.deepEqual(events.filter((entry) => entry.type === 'agent_phase').map((entry) => entry.phase),
    ['picked_up', 'scaffolding', 'source_ready', 'generation_ready']);
  assert.equal(events.filter((entry) => entry.type === 'generate').length, 3);
  assert.equal(events.filter((entry) => entry.type === 'generate').at(-1).generationReadyAt, event.generationReadyAt);
});
