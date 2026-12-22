import fs from 'node:fs';
import path from 'node:path';

export function resolveProjectSourcePath(cwd, filePath) {
  if (typeof filePath !== 'string' || !filePath || filePath.includes('..')) return { status: 400 };
  const root = fs.realpathSync(cwd);
  const requested = path.resolve(root, filePath);
  const lexical = path.relative(root, requested);
  if (!lexical || lexical.startsWith('..') || path.isAbsolute(lexical)) return { status: 403 };
  try {
    const canonical = fs.realpathSync(requested);
    const relative = path.relative(root, canonical);
    if (!relative || relative.startsWith('..') || path.isAbsolute(relative)) return { status: 403 };
    return { path: canonical };
  } catch {
    return { status: 404 };
  }
}
