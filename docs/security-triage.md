# Security triage and release blockers

On 2026-12-22, GitHub reported 47 open CodeQL alerts on `main` and no open Dependabot or secret-scanning alerts. GitHub Code Quality was not configured, so it did not provide a separate findings list.

| Area | Evidence | Current disposition |
| --- | --- | --- |
| MCP authentication | [CodeQL #1](https://github.com/Jamula/Travel/security/code-scanning/1) | GitHub marked it fixed after authentication was moved before request-controlled transport checks. |
| Immutable checkout | [CodeQL #64](https://github.com/Jamula/Travel/security/code-scanning/64) and [#65](https://github.com/Jamula/Travel/security/code-scanning/65) | GitHub marked both fixed after the release gates began checking out the exact event commit. |
| Impeccable tooling | 46 alerts in `.github/skills/impeccable/` | Hardened file access, deferred state, browser messaging and script integrity, live polling and intentional image transfers. This tooling is not shipped with Travel. |
| Azure release verifier | [CodeQL #66](https://github.com/Jamula/Travel/security/code-scanning/66) | The runner handoff now creates a private file exclusively, after validating and using the trip-scoped read token. A filesystem error does not retry token issuance. |
| YamlDotNet | [Dependabot #1](https://github.com/Jamula/Travel/security/dependabot/1) and [PR #5](https://github.com/Jamula/Travel/pull/5) | GitHub marked it fixed after the package was updated to `18.1.2`. |

A local scan of the fixes with CodeQL 2.27.7 and the JavaScript security-extended suite returned 10 findings, all for three deliberate handoffs: the image CLI sends only its explicitly selected prompt to OpenAI over HTTPS; the Live agent sends its validated session token to `127.0.0.1` with redirects disabled; and Azure preflight saves the verified token for later steps in the same runner job. No alerts were dismissed. The GitHub alert counts reflect scans of `main`, not unmerged changes.

For [CodeQL #32](https://github.com/Jamula/Travel/security/code-scanning/32) and [#34](https://github.com/Jamula/Travel/security/code-scanning/34), Live completion and poll replies keep the session token out of the JSON body. They share a loopback-only client with redirects disabled, and the server checks the bearer header before reading the reply body. A follow-up scan with the same suite found neither reply-body flow, but still flagged the intentional bearer header sent to the loopback helper.

Live Azure deployment, DNS, real Singapore source approval, physical-device E2E and provider/Travel notification contracts remain separate release gates. They are not resolved by local tests or a GitHub code scan.
