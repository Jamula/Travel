import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { readTextFile } from './read-file.mjs';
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
