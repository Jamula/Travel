import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { readOptionalTextFile, readTextFile, updateTextFile } from './read-file.mjs';
import { checkHtmlPatterns } from '../detector/rules/checks.mjs';
import { isFullPage } from '../detector/shared/page.mjs';

test('comment stripping cannot join separate HTML tokens', () => {
  assert.equal(isFullPage('<!<!-- split -->doctype html>'), false);
  assert.equal(isFullPage('<!doctype html>'), true);
});

test('page checks ignore script and style content with whitespace before closing brackets', () => {
  const hidden = '<script>launch theater</script > <style>launch theater</style >';
  assert.equal(checkHtmlPatterns(hidden).some(item => item.id === 'theater-slop-phrase'), false);
  assert.equal(checkHtmlPatterns('<script>launch theater</script\t\n data>').some(item => item.id === 'theater-slop-phrase'), false);
  assert.equal(checkHtmlPatterns('<p>launch theater</p>').some(item => item.id === 'theater-slop-phrase'), true);
});

test('file reads use the open descriptor and enforce size limits', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'impeccable-hardening-'));
  const file = path.join(dir, 'sample.txt');
  try {
    fs.writeFileSync(file, 'sample');
    assert.equal(readTextFile(file).text, 'sample');
    assert.equal(readTextFile(file, 5), null);
    assert.equal(readTextFile(dir), null);
  } finally {
    if (fs.existsSync(file)) fs.unlinkSync(file);
    fs.rmdirSync(dir);
  }
});

test('text updates truncate shorter edits and do not overwrite a file created independently', (t) => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'impeccable-text-edit-'));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  const file = path.join(dir, 'sample.txt');
  assert.throws(() => updateTextFile(file, () => {
    fs.writeFileSync(file, 'independent');
    return 'new';
  }, { create: true }), { code: 'EEXIST' });
  assert.equal(readOptionalTextFile(file).text, 'independent');
  updateTextFile(file, text => text.slice(0, 3));
  assert.equal(readOptionalTextFile(file).text, 'ind');
});
