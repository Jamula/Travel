/**
 * TanStack Start live-mode adapter.
 *
 * TanStack Start is SSR: there is no static index.html to patch. The document
 * shell is a React component (`shellComponent`/`component`) defined in the root
 * route file, `src/routes/__root.tsx`, which renders `<html>…<body>{children}
 * <Scripts /></body></html>`.
 *
 * A raw `<script src>` placed in that JSX is server-rendered into the streamed
 * HTML, but React's script handling and hydration make it an unreliable place
 * to load a cross-origin dev bundle. So, like the Nuxt and SvelteKit adapters,
 * this keeps the injected code in a dev-only managed component that appends the
 * live script on mount (client-only, after hydration). The adapter mounts that
 * component from the root document and removes it cleanly on stop.
 *
 * The managed component lives OUTSIDE `src/routes/` (in `src/impeccable/`) so
 * the TanStack Router file-based route generator never treats it as a route.
 */

import fs from 'node:fs';
import path from 'node:path';
import { buildLiveScriptSrc } from '../live-inject.mjs';
import { readOptionalTextFile, updateTextFile } from '../lib/read-file.mjs';

export const TANSTACK_MARKER_OPEN = '{/* impeccable-live-tanstack-start */}';
export const TANSTACK_MARKER_CLOSE = '{/* impeccable-live-tanstack-end */}';
export const TANSTACK_COMPONENT_DIR = 'src/impeccable';
export const TANSTACK_COMPONENT_BASENAME = 'ImpeccableLiveRoot';

const ROOT_ROUTE_CANDIDATES = [
  'src/routes/__root.tsx',
  'src/routes/__root.jsx',
  'src/routes/__root.ts',
  'src/routes/__root.js',
  'app/routes/__root.tsx',
  'app/routes/__root.jsx',
];

const START_PACKAGES = [
  '@tanstack/react-start',
  '@tanstack/start',
];

export function detectTanStackStartProject(cwd = process.cwd()) {
  if (!packageHasTanStackStart(cwd)) return null;
  const rootRoute = findRootRouteFile(cwd);
  if (!rootRoute) return null;

  const ext = path.extname(rootRoute);
  const componentExt = ext === '.jsx' || ext === '.js' ? '.jsx' : '.tsx';
  const componentFile = `${TANSTACK_COMPONENT_DIR}/${TANSTACK_COMPONENT_BASENAME}${componentExt}`;
  const componentImport = relativeImportSpecifier(rootRoute, componentFile);

  return { rootRoute, componentFile, componentImport, ext };
}

export function applyTanStackLiveAdapter({ cwd = process.cwd(), port, token, project = detectTanStackStartProject(cwd) } = {}) {
  if (!project) return { error: 'tanstack_not_detected' };
  if (!Number.isFinite(Number(port))) {
    throw new Error('TanStack Start live adapter requires a numeric port');
  }

  const rootAbs = path.join(cwd, project.rootRoute);
  const componentAbs = path.join(cwd, project.componentFile);
  const componentBody = buildTanStackLiveRootComponent(Number(port), token);
  let importConflict = false;
  let componentConflict = false;
  let componentCreated = false;
  const { existed, changed } = updateTextFile(rootAbs, (before) => {
    importConflict = hasConflictingRootImport(before, project.componentImport);
    if (importConflict) return null;
    const after = patchTanStackRoot(before, project.componentImport);
    const component = updateTextFile(componentAbs, (existing) => {
      componentConflict = existing !== null && !isManagedComponent(existing);
      return componentConflict ? null : componentBody;
    }, { create: true });
    componentCreated = !component.existed;
    return componentConflict ? null : after;
  });
  if (!existed) return { file: project.rootRoute, error: 'file_not_found' };
  if (componentConflict) return tanstackComponentConflict(project);
  if (importConflict) {
    return {
      file: project.rootRoute,
      error: 'tanstack_import_conflict',
      hint: 'ImpeccableLiveRoot is already imported from a different path',
    };
  }

  return {
    file: project.rootRoute,
    adapter: 'tanstack-start',
    inserted: changed || componentCreated,
    componentFile: project.componentFile,
    devOnly: true,
  };
}

export function removeTanStackLiveAdapter({ cwd = process.cwd(), project = detectTanStackStartProject(cwd) } = {}) {
  if (!project) return { error: 'tanstack_not_detected' };
  const componentAbs = path.join(cwd, project.componentFile);
  const component = readOptionalTextFile(componentAbs);
  const componentManaged = component !== null && isManagedComponent(component.text);
  if (component !== null && !componentManaged) return tanstackComponentConflict(project);

  const rootAbs = path.join(cwd, project.rootRoute);
  const { changed } = updateTextFile(rootAbs, (before) => unpatchTanStackRoot(before, componentManaged ? project.componentImport : null));

  if (componentManaged) {
    fs.rmSync(componentAbs, { force: true });
  }
  pruneEmptyDir(path.dirname(componentAbs), path.join(cwd, 'src'));

  return {
    file: project.rootRoute,
    adapter: 'tanstack-start',
    removed: changed || componentManaged,
    componentFile: project.componentFile,
  };
}

export function patchTanStackRoot(content, componentImport) {
  let out = String(content || '');
  const importStatement = `import ImpeccableLiveRoot from '${componentImport}';`;

  if (!managedRootImportPattern(componentImport).test(out)) {
    out = insertAfterLastImport(out, importStatement);
  }

  if (!out.includes(TANSTACK_MARKER_OPEN)) {
    const block =
      `${TANSTACK_MARKER_OPEN}\n`
      + `        <ImpeccableLiveRoot />\n`
      + `        ${TANSTACK_MARKER_CLOSE}\n        `;
    // Anchor before <Scripts …/> (the stable TanStack Start document marker);
    // fall back to before </body>.
    const scriptsMatch = out.match(/<Scripts\b/);
    if (scriptsMatch) {
      out = out.slice(0, scriptsMatch.index) + block + out.slice(scriptsMatch.index);
    } else {
      const bodyClose = out.lastIndexOf('</body>');
      if (bodyClose !== -1) {
        out = out.slice(0, bodyClose) + block + out.slice(bodyClose);
      }
    }
  }

  return out;
}

export function unpatchTanStackRoot(content, componentImport = 'managed') {
  let out = String(content || '');
  // Remove exactly the inserted block (open marker → component → close marker →
  // trailing newline + the indent that leads back to the anchor). Leaving the
  // leading indent before the open marker intact hands it back to the anchor
  // (e.g. `<Scripts />`) so the file round-trips byte-for-byte.
  const blockRe = new RegExp(
    escapeRegExp(TANSTACK_MARKER_OPEN)
    + '\\s*<ImpeccableLiveRoot\\s*/>\\s*'
    + escapeRegExp(TANSTACK_MARKER_CLOSE)
    + '\\r?\\n?[ \\t]*',
    'g',
  );
  out = out.replace(blockRe, '');
  // A managed mount proves the import belongs to us even if the component
  // was manually removed. If there is no mount, require the managed file to
  // still exist before touching an otherwise ambiguous import.
  if (componentImport || out !== String(content || '')) {
    out = out.replace(managedRootImportPattern(componentImport), '');
  }
  return out;
}

export function buildTanStackLiveRootComponent(port, token) {
  const liveSrc = buildLiveScriptSrc(Number(port), token);
  return `/* impeccable-live-tanstack-start */
import { useEffect } from 'react';

const LIVE_SRC = '${liveSrc}';
const LIVE_SELECTOR = 'script[data-impeccable-live-tanstack]';

// Dev-only mount for Impeccable Live. TanStack Start server-renders the root
// document, so this appends the live-mode bundle from the client after
// hydration (mirrors the Nuxt/SvelteKit adapters). Renders nothing on the
// server, so there is no hydration mismatch.
export default function ImpeccableLiveRoot() {
  useEffect(() => {
    if (!import.meta.env.DEV || typeof document === 'undefined') return;
    const expected = new URL(LIVE_SRC, window.location.href).href;
    let script = document.querySelector(LIVE_SELECTOR);
    if (script && script.src === expected) return;
    if (script) script.remove();

    script = document.createElement('script');
    script.src = LIVE_SRC;
    script.async = true;
    script.setAttribute('data-impeccable-live-tanstack', '');
    script.setAttribute('data-impeccable-live-script', 'true');
    document.head.appendChild(script);

    return () => {
      if (script && script.isConnected) script.remove();
    };
  }, []);

  return null;
}
`;
}

// ---------------------------------------------------------------------------
// helpers
// ---------------------------------------------------------------------------

// The managed mount component carries the `impeccable-live-tanstack` marker in
// its leading comment and its script data-attribute; user files never do.
function isManagedComponent(content) {
  return String(content || '').replace(/^\uFEFF/, '').split(/\r?\n/, 1)[0] === '/* impeccable-live-tanstack-start */';
}

function tanstackComponentConflict(project) {
  return {
    file: project.componentFile,
    error: 'tanstack_component_conflict',
    hint: `${project.componentFile} already exists and is not managed by Impeccable Live`,
  };
}

function hasConflictingRootImport(content, componentImport) {
  const imports = String(content || '').matchAll(/^\s*import\s+ImpeccableLiveRoot\s+from\s+['"]([^'"]+)['"]/gm);
  return [...imports].some((match) => match[1] !== componentImport);
}

function managedRootImportPattern(componentImport) {
  const importPath = componentImport && componentImport !== 'managed'
    ? escapeRegExp(componentImport)
    : "(?:\\.\\.?/)+impeccable/ImpeccableLiveRoot";
  return new RegExp(`^[ \\t]*import\\s+ImpeccableLiveRoot\\s+from\\s+(['"])${importPath}\\1[ \\t]*;?[ \\t]*(?:\\r?\\n|$)`, 'gm');
}

function findRootRouteFile(cwd) {
  for (const rel of ROOT_ROUTE_CANDIDATES) {
    if (fs.existsSync(path.join(cwd, rel))) return rel;
  }
  return null;
}

function packageHasTanStackStart(cwd) {
  const file = path.join(cwd, 'package.json');
  if (!fs.existsSync(file)) return false;
  try {
    const pkg = JSON.parse(fs.readFileSync(file, 'utf-8'));
    const deps = {
      ...(pkg.dependencies || {}),
      ...(pkg.devDependencies || {}),
      ...(pkg.peerDependencies || {}),
    };
    if (deps['@tanstack/solid-start'] || (deps['@tanstack/solid-router'] && !deps['@tanstack/react-start'])) return false;
    return START_PACKAGES.some((name) => Boolean(deps[name]));
  } catch {
    return false;
  }
}

function relativeImportSpecifier(fromFile, toFile) {
  const rel = path.posix.relative(
    path.posix.dirname(fromFile.split(path.sep).join('/')),
    toFile.split(path.sep).join('/'),
  ).replace(/\.(tsx|ts|jsx|js)$/, '');
  return rel.startsWith('.') ? rel : `./${rel}`;
}

function insertAfterLastImport(content, importStatement) {
  let lastEnd = -1;
  let offset = 0;
  let quote = null;
  let blockComment = false;
  let depth = 0;
  let active = null;
  const lines = String(content).split(/(?<=\n)/);
  for (let index = 0; index < lines.length; index++) {
    const line = lines[index];
    const start = line.match(/^[ \t]*import\b/);
    const remainder = start ? line.slice(start[0].length).trimStart() : '';
    if (!quote && !blockComment && depth === 0 && !active && start && !/^[.(]/.test(remainder)) {
      active = { from: false, source: false, require: false, complete: false };
    }
    const next = lines[index + 1] || '';
    const continuation = /^\s*(?:(?:with|assert)\s*(?:\{|$)|;)/.test(next);
    for (let i = 0; i < line.length; i++) {
      const char = line[i];
      const after = line[i + 1];
      if (blockComment) {
        if (char === '*' && after === '/') { blockComment = false; i++; }
        continue;
      }
      if (quote) {
        if (char === '\\') { i++; continue; }
        if (char === quote) {
          quote = null;
          if (active && depth === 0 && (active.from || !active.binding)) active.source = true;
        }
        continue;
      }
      if (char === '/' && after === '*') { blockComment = true; i++; continue; }
      if (char === '/' && after === '/') break;
      if (char === '"' || char === "'" || char === '`') {
        quote = char;
        if (active && depth === 0 && !active.from && !active.binding) active.source = false;
        continue;
      }
      if (active && depth === 0) {
        const word = line.slice(i).match(/^[A-Za-z_$][\w$]*/)?.[0];
        if (word) {
          if (word === 'from') active.from = true;
          if (word === 'require') active.require = true;
          if (word !== 'import' && word !== 'from' && word !== 'type') active.binding = true;
          i += word.length - 1;
          continue;
        }
      }
      if (char === '{' || char === '(' || char === '[') {
        if (active && depth === 0) active.binding = true;
        depth++;
      } else if (char === '}' || char === ')' || char === ']') {
        depth = Math.max(0, depth - 1);
        if (active && depth === 0 && char === ')' && active.require) active.complete = true;
      } else if (char === ';' && depth === 0 && active) {
        active.complete = true;
        active.semicolon = true;
      }
    }
    if (active && depth === 0 && !quote && !blockComment
      && (active.semicolon || (active.source && !continuation) || active.complete)) {
      lastEnd = offset + line.length;
      active = null;
    }
    offset += line.length;
  }
  if (lastEnd === -1) {
    return `${importStatement}\n${content}`;
  }
  const separator = content[lastEnd - 1] === '\n' ? '' : '\n';
  const newline = content.includes('\r\n') ? '\r\n' : '\n';
  return content.slice(0, lastEnd) + separator + importStatement + newline + content.slice(lastEnd);
}

function pruneEmptyDir(dir, stopDir) {
  let current = dir;
  while (current.startsWith(stopDir) && current !== stopDir) {
    try {
      if (fs.readdirSync(current).length > 0) return;
      fs.rmdirSync(current);
      current = path.dirname(current);
    } catch {
      return;
    }
  }
}

function escapeRegExp(value) {
  return String(value).replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}
