import fs from 'node:fs';
import path from 'node:path';
import { createHash, randomUUID } from 'node:crypto';
import { getLiveDir, isLiveServerPidReachable } from '../lib/impeccable-paths.mjs';

// Only used to retire a lock whose contents we cannot read (empty or truncated
// by a crash mid-write). A readable lock's fate is decided by its owner's
// liveness instead, so a slow critical section is never swept.
const UNREADABLE_LOCK_STALE_MS = 60_000;

export function sourceLockPath(file, cwd = process.cwd()) {
  const digest = createHash('sha256').update(path.resolve(cwd, file)).digest('hex').slice(0, 24);
  return path.join(getLiveDir(cwd), 'locks', digest + '.lock');
}

export function withSourceLockSync(file, owner, fn, {
  cwd = process.cwd(),
  waitMs = 0,
  retryMs = 5,
} = {}) {
  const release = acquireSourceLockSync(file, owner, { cwd, waitMs, retryMs });
  try {
    return fn();
  } finally {
    release();
  }
}

export function acquireSourceLockSync(file, owner, {
  cwd = process.cwd(),
  waitMs = 0,
  retryMs = 5,
} = {}) {
  const lockPath = sourceLockPath(file, cwd);
  fs.mkdirSync(path.dirname(lockPath), { recursive: true });
  const deadline = Date.now() + Math.max(0, Number(waitMs) || 0);
  // Identifies this acquisition specifically, so release can tell our own lock
  // from a replacement that some other writer created.
  const token = randomUUID();
  let acquired = false;
  const ownerFile = lockPath + '.owner-' + token;
  fs.writeFileSync(ownerFile, JSON.stringify({
    owner,
    token,
    pid: process.pid,
    at: Date.now(),
    file: path.resolve(cwd, file),
  }) + '\n', { mode: 0o600, flag: 'wx' });

  try {
    while (!acquired) {
      clearStaleLock(lockPath);
      try {
        fs.linkSync(ownerFile, lockPath);
        acquired = true;
      } catch (error) {
        if (error?.code !== 'EEXIST') throw error;
        if (Date.now() >= deadline) {
          const locked = new Error('source_locked');
          locked.code = 'SOURCE_LOCKED';
          locked.lockPath = lockPath;
          throw locked;
        }
        sleepSync(Math.max(1, Math.min(Number(retryMs) || 5, deadline - Date.now())));
      }
    }
  } finally {
    try { fs.unlinkSync(ownerFile); } catch {}
  }

  return () => releaseOwnLock(lockPath, token);
}

function sleepSync(ms) {
  Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
}

function readLock(lockPath) {
  try { return JSON.parse(fs.readFileSync(lockPath, 'utf-8')); } catch { return null; }
}

function lockIdentity(lockPath, held) {
  if (typeof held?.token === 'string' && held.token) return `token:${held.token}`;
  try {
    const stat = fs.statSync(lockPath);
    return `inode:${stat.dev}:${stat.ino}:${stat.mtimeMs}:${stat.size}`;
  } catch { return null; }
}

/**
 * Remove the lock only if it is still the one this call created. If a sweeper
 * judged our lock stale and another writer replaced it, unlinking here would
 * end *their* critical section and admit a third writer to the same file.
 */
function releaseOwnLock(lockPath, token) {
  const held = readLock(lockPath);
  if (!held || held.token !== token) return;
  retireLock(lockPath, held);
}

/**
 * A lock is stale when its owner is gone, not when it is old.
 *
 * Age alone cuts both ways: it sweeps a live holder whose critical section
 * outran the timeout (a suspended laptop, a stopped process), letting two
 * writers into the same source file, while still making every accept on a
 * crashed holder's file wait out the full timeout. Asking the OS whether the
 * recorded pid is alive answers both correctly: a dead owner releases at once,
 * and a live owner keeps its lock however long it needs.
 */
function clearStaleLock(lockPath) {
  const held = readLock(lockPath);
  if (!held) {
    // Older acquisitions could leave an empty file between create and write;
    // current acquisitions publish complete data atomically. Age protects a
    // live legacy acquisition from being mistaken for a crashed writer.
    try {
      const stat = fs.statSync(lockPath);
      if (Date.now() - stat.mtimeMs > UNREADABLE_LOCK_STALE_MS) retireLock(lockPath, held);
    } catch { /* gone already */ }
    return;
  }
  if (Number.isInteger(held.pid) && held.pid > 0 && isLiveServerPidReachable(held.pid)) return;
  retireLock(lockPath, held);
}

function retireLock(lockPath, held) {
  const identity = lockIdentity(lockPath, held);
  if (!identity) return;
  // Every sweeper that saw this particular lock must elect a single remover.
  // A late contender that saw the old lock but reaches this point after a
  // replacement was acquired must re-read the path before removing anything.
  const marker = lockPath + '.retire-' + createHash('sha256').update(identity).digest('hex').slice(0, 24);
  const markerOwner = marker + '.owner-' + randomUUID();
  const markerToken = randomUUID();
  fs.writeFileSync(markerOwner, JSON.stringify({ pid: process.pid, token: markerToken }), { mode: 0o600, flag: 'wx' });
  let claimed = false;
  try {
    for (let attempt = 0; attempt < 3 && !claimed; attempt++) {
      try {
        fs.linkSync(markerOwner, marker);
        claimed = true;
        break;
      } catch (error) {
        if (error?.code !== 'EEXIST') throw error;
      }
      try {
        const contents = fs.readFileSync(marker, 'utf-8');
        const pid = Number(readMarker(contents)?.pid);
        if (Number.isInteger(pid) && pid > 0 && isLiveServerPidReachable(pid)) {
          if (attempt < 2) sleepSync(2);
          continue;
        }
        if (!pid && Date.now() - fs.statSync(marker).mtimeMs <= UNREADABLE_LOCK_STALE_MS) return;
        const before = fs.statSync(marker);
        if (fs.readFileSync(marker, 'utf-8') !== contents) continue;
        const current = fs.statSync(marker);
        if (before.ino !== current.ino || before.mtimeMs !== current.mtimeMs) continue;
        fs.unlinkSync(marker);
      } catch { /* another sweeper may have retired it */ }
    }
    if (claimed) {
      const current = readLock(lockPath);
      if (lockIdentity(lockPath, current) === identity) fs.unlinkSync(lockPath);
    }
  } catch (error) {
    if (error?.code !== 'ENOENT') throw error;
  } finally {
    try {
      if (claimed && readMarker(fs.readFileSync(marker, 'utf-8'))?.token === markerToken) fs.unlinkSync(marker);
    } catch {}
    try { fs.unlinkSync(markerOwner); } catch {}
  }
}

function readMarker(contents) {
  try { return JSON.parse(contents); } catch { return null; }
}
