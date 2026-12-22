import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { stageEntry } from '../live/manual-edits-buffer.mjs';
import {
  buildPropContract,
  extractMustacheExpressions,
  findSvelteComponentManifest,
  inlineSvelteComponentAccept,
  scaffoldSvelteComponentInsertSession,
  scaffoldSvelteComponentSession,
  substituteExprsWithProps,
  substitutePropsWithExprs,
} from '../live/svelte-component.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const sourceFile = 'src/Page.svelte';

function fixture(t) {
  const cwd = fs.mkdtempSync(path.join(here, '.svelte-component-'));
  t.after(() => fs.rmSync(cwd, { recursive: true, force: true }));
  return cwd;
}

function write(cwd, file, text) {
  const full = path.join(cwd, file);
  fs.mkdirSync(path.dirname(full), { recursive: true });
  fs.writeFileSync(full, text);
  return full;
}

function read(cwd, file) {
  return fs.readFileSync(path.join(cwd, file), 'utf8');
}

function wrap(cwd, id, lines, start = 2, original = lines) {
  return scaffoldSvelteComponentSession({
    cwd, id, count: 1, sourceFile, sourceStartLine: start, sourceEndLine: start + lines.length - 1,
    originalLines: original,
  }).manifest;
}

function insert(cwd, id, lines, start, position = 'after') {
  return scaffoldSvelteComponentInsertSession({
    cwd, id, count: 1, sourceFile, position, anchorStartLine: start, anchorEndLine: start + lines.length - 1,
    insertLine: position === 'before' ? start : start + lines.length, anchorLines: lines,
  }).manifest;
}

function variant(cwd, manifest, markup) {
  write(cwd, `${manifest.componentDir}/v1.svelte`, `<script>let {} = $props();</script>\n${markup}\n<style></style>\n`);
}

function assertStale(result, file, expected, cwd, manifest) {
  assert.equal(result.handled, false);
  assert.match(result.error, /stale|ambiguous/i);
  assert.equal(read(cwd, file), expected);
  assert.ok(findSvelteComponentManifest(manifest.id, cwd));
}

test('prop contracts allocate distinct identifiers and substitutions do not reprocess inserted aliases', () => {
  const expressions = ['traveler.name', 'trip.name', 'name', 'thing.prop0', 'item.name2', 'user.default'];
  const contract = buildPropContract(expressions);
  assert.deepEqual(contract.map(({ expr, prop }) => [expr, prop]), [
    ['traveler.name', 'name'],
    ['trip.name', 'name3'],
    ['name', 'prop2'],
    ['thing.prop0', 'prop0'],
    ['item.name2', 'name2'],
    ['user.default', 'prop5'],
  ]);
  assert.equal(new Set(contract.map(({ prop }) => prop)).size, expressions.length);
  const original = '{traveler.name} {trip.name} {name} {thing.prop0} {item.name2} {user.default}';
  const withProps = '{name} {name3} {prop2} {prop0} {name2} {prop5}';
  assert.equal(substituteExprsWithProps(original, contract), withProps);
  assert.equal(substitutePropsWithExprs(withProps, contract), original);
  assert.equal(substituteExprsWithProps('{ traveler.name } {unknown}', contract), '{name} {unknown}');
  assert.equal(substitutePropsWithExprs('{ name } {unknown}', contract), '{traveler.name} {unknown}');

  const fallback = buildPropContract(['value', 'thing.prop0', 'thing.name', 'other.name']);
  assert.deepEqual(fallback.map(({ prop }) => prop), ['prop02', 'prop0', 'name', 'name2']);
  assert.equal(buildPropContract(['same.name', 'same.name']).length, 1);
  assert.deepEqual(extractMustacheExpressions('{traveler.name} {trip.name} {traveler.name}'), ['traveler.name', 'trip.name']);
});

test('reverse substitution also resolves overlapping aliases and expressions in one pass', () => {
  const contract = buildPropContract(['prop0', 'thing.prop0', 'thing.name', 'other.name']);
  assert.deepEqual(contract.map(({ prop }) => prop), ['prop02', 'prop0', 'name', 'name2']);
  const withProps = '{prop02} {prop0} {name} {name2}';
  assert.equal(substitutePropsWithExprs(withProps, contract), '{prop0} {thing.prop0} {thing.name} {other.name}');
  assert.equal(substituteExprsWithProps('{prop0} {thing.prop0} {thing.name} {other.name}', contract), withProps);
});

test('accept generates valid distinct bindings and restores colliding expressions', (t) => {
  const cwd = fixture(t);
  const lines = ['  <p class="target">{traveler.name} / {trip.name}</p>'];
  write(cwd, sourceFile, ['<main>', ...lines, '</main>'].join('\n'));
  const manifest = wrap(cwd, 'bindings', lines);
  assert.deepEqual(manifest.propContract.map(({ prop }) => prop), ['name', 'name2']);
  const stub = read(cwd, `${manifest.componentDir}/v1.svelte`);
  assert.match(stub, /let \{ name, name2 \} = \$props\(\)/);
  assert.match(stub, /\{name\} \/ \{name2\}/);
  variant(cwd, manifest, '<p>{name} then {name2}</p>');
  assert.equal(inlineSvelteComponentAccept(manifest, 1, null, cwd).handled, true);
  assert.equal(read(cwd, sourceFile), '<main>\n  <p class="target">{traveler.name} then {trip.name}</p>\n</main>');
  assert.equal(findSvelteComponentManifest(manifest.id, cwd), null);
});

test('wrap stores unmodified source separately from buffered preview edits and accepts against that baseline', (t) => {
  const cwd = fixture(t);
  const lines = ['  <p id="target">Original</p>'];
  write(cwd, sourceFile, ['<main>', ...lines, '</main>'].join('\n'));
  stageEntry(cwd, {
    id: 'entry', pageUrl: '/', element: {},
    ops: [{ ref: 'ref', tag: 'p', originalText: 'Original', newText: 'Buffered', sourceHint: { file: sourceFile, line: 2 } }],
  });
  const cli = spawnSync(process.execPath, [
    path.join(here, '..', 'live-wrap.mjs'), '--id', 'buffered', '--count', '1',
    '--element-id', 'target', '--file', sourceFile, '--page-url', '/',
  ], { cwd, encoding: 'utf8' });
  assert.equal(cli.status, 0, cli.stderr);
  const manifest = findSvelteComponentManifest('buffered', cwd);
  assert.equal(manifest.originalMarkup, '  <p id="target">Buffered</p>');
  assert.equal(manifest.sourceMarkup, lines.join('\n'));
  assert.match(read(cwd, `${manifest.componentDir}/v1.svelte`), /Buffered/);
  variant(cwd, manifest, '<p>Accepted</p>');
  assert.equal(inlineSvelteComponentAccept(manifest, 1, null, cwd).handled, true);
  assert.equal(read(cwd, sourceFile), '<main>\n  <p id="target">Accepted</p>\n</main>');
});

test('accept rejects changed or ambiguous source ranges without writing and relocates unique ranges', (t) => {
  const cwd = fixture(t);
  const lines = ['  <p class="target">Original</p>'];
  const initial = ['<main>', ...lines, '</main>'].join('\n');
  write(cwd, sourceFile, initial);
  const manifest = wrap(cwd, 'wrap', lines);
  variant(cwd, manifest, '<p>Accepted</p>');
  const changed = '<main>\n  <p class="target">Changed</p>\n</main>';
  write(cwd, sourceFile, changed);
  assertStale(inlineSvelteComponentAccept(manifest, 1, null, cwd), sourceFile, changed, cwd, manifest);

  const ambiguous = ['<main>', '  <p class="target">Changed</p>', ...lines, ...lines, '</main>'].join('\n');
  write(cwd, sourceFile, ambiguous);
  assertStale(inlineSvelteComponentAccept(manifest, 1, null, cwd), sourceFile, ambiguous, cwd, manifest);

  const moved = ['<main>', '  <p class="target">Changed</p>', '<hr>', ...lines, '</main>'].join('\n');
  write(cwd, sourceFile, moved);
  assert.equal(inlineSvelteComponentAccept(manifest, 1, null, cwd).handled, true);
  assert.equal(read(cwd, sourceFile), '<main>\n  <p class="target">Changed</p>\n<hr>\n  <p class="target">Accepted</p>\n</main>');
});

test('accept rejects stale insert anchors, including duplicate relocations, and does not insert at a saved line', (t) => {
  const cwd = fixture(t);
  const lines = ['  <div class="anchor">', '    <span>Anchor</span>', '  </div>'];
  write(cwd, sourceFile, ['<main>', ...lines, '</main>'].join('\n'));
  const manifest = insert(cwd, 'insert', lines, 2);
  variant(cwd, manifest, '<p>Inserted</p>');
  const changed = '<main>\n  <div class="anchor">\n    <span>Changed</span>\n  </div>\n</main>';
  write(cwd, sourceFile, changed);
  assertStale(inlineSvelteComponentAccept(manifest, 1, null, cwd), sourceFile, changed, cwd, manifest);

  const ambiguous = ['<main>', ...lines, '<hr>', ...lines, '</main>'].join('\n');
  write(cwd, sourceFile, ambiguous);
  assert.equal(inlineSvelteComponentAccept(manifest, 1, null, cwd).handled, true);
  assert.equal(read(cwd, sourceFile), '<main>\n  <div class="anchor">\n    <span>Anchor</span>\n  </div>\n<p>Inserted</p>\n<hr>\n  <div class="anchor">\n    <span>Anchor</span>\n  </div>\n</main>');
});

test('insert ignores media inside comments and preserves previously scaffolded variants', (t) => {
  const cwd = fixture(t);
  const lines = ['  <p>Anchor</p>'];
  const initial = ['<main>', ...lines, '</main>'].join('\n');
  write(cwd, sourceFile, initial);
  const manifest = insert(cwd, 'commented', lines, 2);
  variant(cwd, manifest, '<!-- <img src="local.png"> -->');
  insert(cwd, 'commented', lines, 2);
  const result = inlineSvelteComponentAccept(manifest, 1, null, cwd);
  assert.equal(result.handled, false);
  assert.match(result.error, /insert variant is empty/);
  assert.equal(read(cwd, sourceFile), initial);
});

test('insert relocates only a unique anchor and respects before and after positions', (t) => {
  for (const position of ['before', 'after']) {
    const cwd = fixture(t);
    const lines = ['  <div class="anchor">Anchor</div>'];
    write(cwd, sourceFile, ['<main>', ...lines, '</main>'].join('\n'));
    const manifest = insert(cwd, position, lines, 2, position);
    variant(cwd, manifest, '<p>Inserted</p>');
    const ambiguous = ['<main>', '<hr>', ...lines, ...lines, '</main>'].join('\n');
    write(cwd, sourceFile, ambiguous);
    assertStale(inlineSvelteComponentAccept(manifest, 1, null, cwd), sourceFile, ambiguous, cwd, manifest);

    const moved = ['<main>', '<hr>', '<br>', ...lines, '</main>'].join('\n');
    write(cwd, sourceFile, moved);
    assert.equal(inlineSvelteComponentAccept(manifest, 1, null, cwd).handled, true);
    const expected = position === 'before'
      ? '<main>\n<hr>\n<br>\n  <p>Inserted</p>\n  <div class="anchor">Anchor</div>\n</main>'
      : '<main>\n<hr>\n<br>\n  <div class="anchor">Anchor</div>\n<p>Inserted</p>\n</main>';
    assert.equal(read(cwd, sourceFile), expected);
  }
});
