# Security triage and release blockers

The GitHub inventory on 2026-12-21 showed 49 open CodeQL alerts and one open Dependabot alert. This document records the evidence and ownership; it is not a blanket suppression or a claim that the findings are resolved.

| Area | Evidence | Current disposition |
| --- | --- | --- |
| MCP authentication | CodeQL alert #1: `cs/user-controlled-bypass`, `src/Travel.Api/Mcp.cs`. The analyzer flagged a transport `Content-Type` check before authentication. | Authentication now runs before request-controlled transport checks; valid unauthenticated JSON-RPC requests retain their ID. An API regression test verifies that a cookie session is queried before invalid content type or `Accept` rejection. Remote CodeQL confirmation remains pending. |
| Immutable checkout | CodeQL alerts #64/#65: `actions/untrusted-checkout/medium`, `.github/workflows/ci.yml` and `release-gates.yml`. | Removed mutable PR merge-ref fallback. Gates now fetch and verify the exact 64-character GitHub event SHA; an explicit ref is rejected on a pull-request event. A GitHub PR merge commit was independently fetched by its immutable SHA. Remote CodeQL confirmation remains pending. |
| Impeccable tooling | 46 open alerts in `.github/skills/impeccable/`, including file races, temporary files, local HTTP file access and sanitization. | Development-only scripts; repository runtime and Worker searches found no production imports. Release gates run the vendored library tests, not the live server. Review each alert before dismissal: local HTTP and file operations must not be assumed safe merely because they are development tooling. |
| YamlDotNet | Dependabot alert #1 / PR #5; vulnerable `18.1.0`; patched `18.1.2`. | The configured NuGet mirror listed `18.1.1` as its newest available version and rejected `18.1.2` on restore; public NuGet could not be reached from this environment. The dependency pin is not applied here so existing builds remain installable. Recheck publication/mirror availability before merging the Dependabot PR. |

Live Azure deployment, DNS, real Singapore source approval, physical-device E2E and provider/Travel notification contracts remain separate release gates. They are not resolved by local tests or a GitHub code scan.
