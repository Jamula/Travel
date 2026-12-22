import fs from 'node:fs';

export function readTextFile(filePath, maxBytes = Infinity) {
  const fd = fs.openSync(filePath, 'r');
  try {
    const stat = fs.fstatSync(fd);
    if (!stat.isFile() || stat.size > maxBytes) return null;
    return { text: fs.readFileSync(fd, 'utf-8'), stat };
  } finally {
    fs.closeSync(fd);
  }
}
