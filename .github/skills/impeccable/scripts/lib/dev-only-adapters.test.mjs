import assert from 'node:assert/strict';
import test from 'node:test';
import { buildSvelteLiveRootComponent } from '../live/sveltekit-adapter.mjs';
import { buildTanStackLiveRootComponent } from '../live/tanstack-adapter.mjs';

test('generated SvelteKit and TanStack mounts are development-only', () => {
  for (const source of [buildSvelteLiveRootComponent(1234, 'synthetic'), buildTanStackLiveRootComponent(1234, 'synthetic')]) {
    assert.match(source, /if \(!import\.meta\.env\.DEV(?: \|\| typeof document === 'undefined')?\) return;/);
    assert.ok(source.indexOf('import.meta.env.DEV') < source.indexOf('document.'));
  }
});
