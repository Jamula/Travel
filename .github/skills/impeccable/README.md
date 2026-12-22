# Impeccable in Jamula/Travel

This directory vendors Impeccable 4.0.3 by Paul Bakaus under Apache-2.0. The original `LICENSE` and `NOTICE.md` are retained; command paths in the Markdown playbooks were adapted to this repository and minor whitespace was normalized. The bundled `modern-screenshot` dependency has its MIT license retained in `licenses/`. The directory is marked as vendored for GitHub language statistics. Development-tool hardening avoids race-prone file reads and recognizes whitespace in HTML closing tags; the detector also discovers `.razor` files in directory scans. The question UI verifies its own origin and nonce before accepting decisions. The image CLI explicitly documents its user-directed OpenAI file flows. Live adapters preserve existing user-owned mount components; TanStack Start support is limited to React (not Solid).

Use Live only with a local development preview. Its agent client sends the session token only to the loopback server without following redirects, and its browser checks integrity for the lazy-loaded detector and screenshot scripts. Deferred Svelte accepts are stored in the project's ignored `.impeccable/live/` state, not the shared OS temporary directory. The opt-in image CLI transmits the selected prompt to OpenAI and validates the returned PNG before replacing the specified output.

From the repository root:

```powershell
node .github/skills/impeccable/scripts/context.mjs --target src/Travel.Web/Pages/Home.razor
```

Use the playbook in [SKILL.md](SKILL.md) for design, critique, accessibility and responsive refinement. For new product context, run `/impeccable init`; for a narrow refinement of the existing Travel UI, the incumbent code and visual system are the authority.

Upstream: https://impeccable.style
