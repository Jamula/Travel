import fs from 'node:fs';
import path from 'node:path';

export function readTextFile(filePath, maxBytes = Infinity, { noFollow = false } = {}) {
  const noFollowFlag = noFollow ? fs.constants.O_NOFOLLOW : 0;
  let fd;
  try {
    fd = fs.openSync(filePath, fs.constants.O_RDONLY | (noFollowFlag ?? 0));
  } catch (error) {
    if (noFollow && error.code === 'ELOOP') return null;
    throw error;
  }
  try {
    const stat = fs.fstatSync(fd);
    if (!stat.isFile() || stat.size > maxBytes) return null;
    if (noFollow && !noFollowFlag) {
      const entry = fs.lstatSync(filePath);
      if (!entry.isFile() || entry.dev !== stat.dev || entry.ino !== stat.ino) return null;
    }
    return { text: fs.readFileSync(fd, 'utf-8'), stat };
  } finally {
    fs.closeSync(fd);
  }
}

export function readOptionalTextFile(filePath, maxBytes, options) {
  try {
    return readTextFile(filePath, maxBytes, options);
  } catch (error) {
    if (error.code === 'ENOENT') return null;
    throw error;
  }
}

export function readGitDir(worktreeDir) {
  const dotGit = path.join(worktreeDir, '.git');
  try {
    if (fs.statSync(dotGit).isDirectory()) return dotGit;
  } catch (error) {
    if (error.code === 'ENOENT') return null;
    throw error;
  }
  const body = readOptionalTextFile(dotGit, 4096)?.text.trim();
  const location = body?.match(/^gitdir:\s*(.+)$/i)?.[1];
  return location ? path.resolve(worktreeDir, location) : null;
}

export function readDirIfPresent(dirPath) {
  try {
    return fs.readdirSync(dirPath);
  } catch (error) {
    if (error.code === 'ENOENT') return [];
    throw error;
  }
}

export function writeNewTextFile(filePath, text) {
  try {
    fs.writeFileSync(filePath, text, { encoding: 'utf8', flag: 'wx' });
  } catch (error) {
    if (error.code !== 'EEXIST') throw error;
  }
}

// Keep in-place edits on the descriptor that supplied the original text.
export function updateTextFile(filePath, update, { create = false } = {}) {
  let fd;
  try {
    fd = fs.openSync(filePath, 'r+');
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
    if (!create) return { existed: false, changed: false };
    const text = update(null);
    if (text === null) return { existed: false, changed: false };
    fs.mkdirSync(path.dirname(filePath), { recursive: true });
    fs.writeFileSync(filePath, text, { encoding: 'utf8', flag: 'wx' });
    return { existed: false, changed: true };
  }
  try {
    if (!fs.fstatSync(fd).isFile()) throw new Error(`Not a regular file: ${filePath}`);
    const before = fs.readFileSync(fd, 'utf8');
    const after = update(before);
    if (after === null || after === before) return { existed: true, changed: false };
    const bytes = Buffer.from(after, 'utf8');
    for (let offset = 0; offset < bytes.length;) {
      const written = fs.writeSync(fd, bytes, offset, bytes.length - offset, offset);
      if (written === 0) throw new Error(`Could not write ${filePath}`);
      offset += written;
    }
    fs.ftruncateSync(fd, bytes.length);
    return { existed: true, changed: true };
  } finally {
    fs.closeSync(fd);
  }
}
