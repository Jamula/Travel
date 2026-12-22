import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { getBufferPath, stageEntry } from '../live/manual-edits-buffer.mjs';
import { acquireSourceLockSync } from '../live/source-lock.mjs';
import { createManualEditRoutes } from '../live/manual-edit-routes.mjs';
import { clearManualApplyTransaction, manualApplyTransactionPath, readManualApplyTransaction, rollbackManualApplyTransaction, writeManualApplyTransaction } from '../live/manual-apply.mjs';

const scripts = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

function fixture(t) {
  const root = fs.mkdtempSync(path.join(scripts, 'lib', '.live-cli-'));
  const project = path.join(root, 'project');
  fs.mkdirSync(project);
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  return { root, project };
}

function stage(project) {
  stageEntry(project, {
    id: 'entry-1', pageUrl: '/', element: {},
    ops: [{ ref: 'ref', tag: 'p', originalText: 'old', newText: 'new' }],
  });
}

test('standalone commit and discard reject while browser Apply holds the project lock', (t) => {
  const { project } = fixture(t);
  stage(project);
  const release = acquireSourceLockSync('manual-edit-commit', 'apply', { cwd: project });
  try {
    for (const script of ['live-commit-manual-edits.mjs', 'live-discard-manual-edits.mjs']) {
      const result = spawnSync(process.execPath, [path.join(scripts, script), '--page-url=/'], { cwd: project, encoding: 'utf8' });
      assert.equal(result.status, 1, result.stderr);
      assert.deepEqual(JSON.parse(result.stderr), { error: 'manual_edit_commit_in_progress' });
    }
    assert.equal(JSON.parse(fs.readFileSync(getBufferPath(project), 'utf8')).entries.length, 1);
  } finally { release(); }
});

test('malformed pending buffer triggers recovery rollback instead of skipping restored source', (t) => {
  const { root, project } = fixture(t);
  const transactionDir = path.join(root, 'transactions');
  const source = path.join(project, 'src', 'Page.html');
  fs.mkdirSync(path.dirname(source), { recursive: true });
  fs.writeFileSync(source, '<p>old</p>');
  const transaction = writeManualApplyTransaction({
    cwd: project, transactionDir, pageUrl: '/',
    batch: { entries: [{ id: 'entry-1', ops: [{ sourceHint: { file: 'src/Page.html' } }] }] },
  });
  const dead = spawnSync(process.execPath, ['-e', ''], { encoding: 'utf8' });
  assert.equal(dead.status, 0);
  fs.writeFileSync(manualApplyTransactionPath(project, transactionDir), JSON.stringify({ ...transaction, ownerPid: dead.pid }));
  fs.writeFileSync(source, '<p>partially changed</p>');
  fs.mkdirSync(path.dirname(getBufferPath(project)), { recursive: true });
  fs.writeFileSync(getBufferPath(project), '{"entries":');
  const rollback = rollbackManualApplyTransaction({ cwd: project, transactionDir, pageUrl: '/', recover: true });
  assert.equal(rollback.id, transaction.id);
  assert.notEqual(rollback.skipped, 'entries_not_pending');
  assert.equal(fs.readFileSync(source, 'utf8'), '<p>old</p>');
});

test('failed restores retain the snapshot and block clearing or replacement until retry succeeds', (t) => {
  const { root, project } = fixture(t);
  const transactionDir = path.join(root, 'transactions');
  const source = path.join(project, 'src', 'Page.html');
  fs.mkdirSync(path.dirname(source), { recursive: true });
  fs.writeFileSync(source, '<p>old</p>');
  stage(project);
  const batch = { entries: [{ id: 'entry-1', ops: [{ sourceHint: { file: 'src/Page.html' } }] }] };
  const transaction = writeManualApplyTransaction({ cwd: project, transactionDir, pageUrl: '/', batch });
  fs.rmSync(source);
  fs.mkdirSync(source);
  const failed = rollbackManualApplyTransaction({ cwd: project, transactionDir, pageUrl: '/' });
  assert.equal(failed.rollbackFailures.length, 1);
  assert.equal(readManualApplyTransaction(project, transactionDir).id, transaction.id);
  assert.equal(clearManualApplyTransaction(project, transaction.id, transactionDir), false);
  assert.throws(() => writeManualApplyTransaction({ cwd: project, transactionDir, pageUrl: '/', batch }), { code: 'MANUAL_EDIT_RECOVERY_FAILED' });
  fs.rmSync(source, { recursive: true });
  const retry = rollbackManualApplyTransaction({ cwd: project, transactionDir, pageUrl: '/' });
  assert.equal(retry.rollbackFailures.length, 0);
  assert.equal(fs.readFileSync(source, 'utf8'), '<p>old</p>');
  assert.equal(readManualApplyTransaction(project, transactionDir), null);
});

test('discard preserves pending entries when rollback reports a failed restore', (t) => {
  const { project } = fixture(t);
  stage(project);
  let canceled = 0;
  const route = createManualEditRoutes({
    cwd: project,
    getToken: () => 'token',
    manualApply: {
      rollbackTransaction: () => ({ id: 'abcdef12', rollbackFailures: [{ file: 'src/Page.html', reason: 'restore_failed' }] }),
      cancelPendingEvents: () => { canceled++; return []; },
    },
    getManualEditStatus: () => ({ totalCount: 1, perPage: { '/': 1 } }),
    recordManualEditActivity: () => {},
  });
  let status;
  let body;
  const res = { writeHead(code) { status = code; }, end(value) { body = JSON.parse(value); } };
  assert.equal(route({ method: 'POST' }, res, new URL('http://localhost/manual-edit-discard?token=token&pageUrl=/')), true);
  assert.equal(status, 409);
  assert.equal(body.error, 'manual_edit_recovery_failed');
  assert.equal(canceled, 0);
  assert.equal(JSON.parse(fs.readFileSync(getBufferPath(project), 'utf8')).entries.length, 1);
});
