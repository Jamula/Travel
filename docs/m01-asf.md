# M01: Travel ASF registration and rollback

Travel remains independently owned. [ASF](https://github.com/Jamula/SoftwareFactory) may coordinate approved work; it does not own Travel's application, data, access model, notifications, Azure resources or release workflows. This document is the Travel-local registration/evidence contract, not registration in SoftwareFactory, authorization to run hosted work, or proof that any live gate passed. See the [M01 evidence index](m01-evidence.md) for the coordinated release gates.

## Tracking and current evidence

| Scope | Source | Observed state |
| --- | --- | --- |
| Travel tracker | [#18](https://github.com/Jamula/Travel/issues/18) | Open; children [#52](https://github.com/Jamula/Travel/issues/52), [#53](https://github.com/Jamula/Travel/issues/53), [#70](https://github.com/Jamula/Travel/issues/70) are open. |
| External registration | [Jamula/SoftwareFactory#316](https://github.com/Jamula/SoftwareFactory/issues/316) | Open; read-only readiness, disabled registration and separately authorized Stage 2 are distinct. [#390](https://github.com/Jamula/SoftwareFactory/issues/390) owns the external readiness inventory; [#391](https://github.com/Jamula/SoftwareFactory/issues/391) owns a separately authorized synthetic issue-to-PR receipt, not Stage 2. |
| External coverage | [Jamula/SoftwareFactory#347](https://github.com/Jamula/SoftwareFactory/issues/347) | Open; owner `@cyrusjamula` owns production scope `Travel.Api`, `Travel.Web` and `Travel.Azure`. The [published local baseline](https://github.com/Jamula/SoftwareFactory/issues/347#issuecomment-7969897878) is negative: exact commit `6d190adb4dd67c2726e421ce4f4a46242cb0a12e1240444e1db9be49e06aadf1`, 4,012/5,074 lines (79.07%), 3,816/5,865 branches (65.06%), 167 tests passed and one opt-in Cosmos test skipped. This is not a protected report or a current-head result. |
| Travel native policy | [Ruleset 30005293](https://github.com/Jamula/Travel/rules/30005293) | Active on default `main`: 98% minimum coverage, zero drop, squash only, linear history, protected deletion/non-fast-forward, stale Copilot review on push, review-thread resolution, and required GitHub Actions checks `checks`, `coverage` and `release-gates` on up-to-date branches. It requires zero approving human reviews; those settings alone do not satisfy ASF's independent formal review requirement. |
| Other M01 gates | [#45 Azure OTel](https://github.com/Jamula/Travel/issues/45), [#109 $0 monitoring](https://github.com/Jamula/Travel/issues/109), [#110 $0 dashboard](https://github.com/Jamula/Travel/issues/110) | Open; public GitHub monitoring is not Azure OTel export. No live telemetry, owner-visible synthetic failure/recovery notification or dashboard refresh/retention evidence is inferred from this document. |

The 95% line and 95% branch floors in ASF are minimums, not permission to weaken Travel's stronger 98%/zero-drop rule. The current [coverage lane](../infra/coverage/README.md) provides a local 95% measurement/gate, not proof of native enforcement or a passing 98% gate. The external baseline above is evidence of a gap, not an acceptance receipt.

## Registration and ownership contract (#52)

1. Use reusable SoftwareFactory configuration first; do not add a Travel-specific orchestrator or a cross-project runtime dependency. The registration must identify `Jamula/Travel` (GitHub repository ID `1503684866`) and be discoverable by ASF maintainers.
2. Keep `mode: disabled` at rest. A disabled configuration must not execute or merge work, provision resources, deploy, notify travelers, read private trips or change reservations. No live activity is authorized by this document or by an external issue milestone.
3. Record the actual external configuration URL and immutable caller pin (full commit SHA, not a branch/tag) once ASF maintainers supply it. Do not invent a pin or claim registration because a Travel-side document exists. The pin may use 40 or 64 hexadecimal characters depending on the external repository object format; Travel's own exact revision is 64.
4. Use a target-local, independently operable kill switch (`killSwitch: true` in the external disabled-at-rest policy); it must stop only Travel's lane. It must not affect other repositories, shared infrastructure or another lane. Demonstrate that a stopped lane performs no work or writes.
5. Require one-commit rollback of only Travel's registration/configuration. The rollback must restore the last known disabled state and stop only Travel's lane; it must not revert a peer project, a shared workflow, or any product/deployment change. Record the exact prior and rollback commit(s), sanitized run, and proof peers were unaffected.
6. Incremental cost is `$0`: no paid ASF/Azure monitoring, Log Analytics, external collector or fallback without separate owner approval. No credentials, tokens, recovery material, booking references, passenger data or private trip data belong in evidence.

## Independent review and rollback (#70)

- Bind evidence to the full actual Travel PR head and reviewed commit. A prior green check, a passing local suite or a configured ruleset alone is not evidence for a new head.
- Verify an independent formal review and protected squash merge behavior for a bounded Travel issue/PR. The native rule currently reports zero required human approvals and does require review-thread resolution; do not equate Copilot review with the independent formal review required by ASF. An unresolved review, failing required check or unverified protected merge is not a pass. The protected squash merge commit must be a distinct 64-character Travel commit. It cannot be the reviewed PR head, including a case-only difference; substituting that pre-merge head is not protected-merge evidence.
- Demonstrate that unauthorized work cannot merge and that the Travel-only stop/rollback operates without affecting peers. The rollback demonstration must be explicitly bounded and separately authorized; it is not permission to modify a shared workflow or to merge a PR.
- For evidence, include public issue/PR/run links, exact head, independent reviewer identity if authorized to disclose it, exact check/commit IDs, sanitized negative/positive outcomes and explicit remaining gates. Do not log private data or credentials.
- External #316 and #347 remain open; #390 readiness and #391 synthetic evidence are distinct. #391 requires accepted shared #261/#193/#230 prerequisites, separately authorized hosted execution and $0 controls. It is not a non-synthetic Stage 2 receipt. Do not close Travel #18, #52, #53 or #70 from a local receipt alone.

## Local evidence validator

This optional [Node script](../.github/scripts/check-asf-evidence.mjs) checks a sanitized, externally supplied receipt against a specific 64-character Travel commit. It does not contact GitHub or SoftwareFactory, register Travel, start a workflow, mutate a ruleset, enable an exporter or claim live verification. It enforces Travel's independent 98% line and branch floors and zero-drop policy against supplied baseline counts; a passing result is local validation of supplied evidence only.

```powershell
node --test .github/scripts/check-asf-evidence.test.mjs
node .github/scripts/check-asf-evidence.mjs --expected-commit <64-character-Travel-SHA> --evidence <sanitized-json-file>
```

The input is a JSON object outside Git (for example, `artifacts/asf-receipt.json` in the checkout, which is ignored by Git); do not commit tokens or private data. The CLI accepts relative paths from the current checkout working directory or absolute paths inside it, rejects `..` traversal and paths outside that directory, and rejects symlink escapes after resolving the real path. It cannot read a file from an operator's external temporary directory; copy the sanitized receipt into the checkout instead. Use these exact field names. Every `evidence`, `configuration` and `producer` value is a sanitized GitHub HTTPS URL for the exact evidence; URLs with query parameters or embedded credentials are rejected. `callerPin` is the external immutable caller pin, not the Travel commit. `review.mergeCommitOid` must be a 64-character Travel squash merge commit and must differ from `review.headOid` ignoring case. The validator does not contact GitHub, so a distinct commit is not proof that a protected merge produced it. Coverage `covered`/`total` must be safe integer counts with `0 <= covered <= total` and `total > 0`. Head line and branch coverage must each meet 98%, independently. The required `baseline` contains its own sanitized `evidence` URL and covered/total counts for both metrics; those counts may be below 98% (an improvement is allowed), but each head ratio must not be lower than its corresponding baseline ratio. The comparison uses exact integer arithmetic across potentially different totals; a smaller covered count with a proportionally smaller total is not itself a drop. `maxDrop: 0` is required, and `negativeEvidence` must separately record that each below-floor case and missing/stale reports fail closed. Do not enter live-looking links until they actually exist.

```json
{
  "schemaVersion": 1,
  "repository": "Jamula/Travel",
  "commitOid": "<64-character-Travel-SHA>",
  "registration": {
    "mode": "disabled",
    "callerPin": "<actual-immutable-external-caller-SHA>",
    "configuration": "<public-GitHub-configuration-URL>",
    "evidence": "<public-GitHub-registration-evidence-URL>",
    "ownership": "travel",
    "killSwitch": { "enabled": false, "scope": "travel-only", "evidence": "<public-GitHub-stop-evidence-URL>" },
    "rollback": { "scope": "travel-only", "kind": "one-commit", "evidence": "<public-GitHub-rollback-evidence-URL>" }
  },
  "coverage": {
    "commitOid": "<same-64-character-Travel-SHA>",
    "producer": "<public-GitHub-producer-URL>",
    "evidence": "<public-GitHub-exact-head-coverage-URL>",
    "lines": { "covered": 0, "total": 0 },
    "branches": { "covered": 0, "total": 0 },
    "floorPercent": 98,
    "maxDrop": 0,
    "baseline": {
      "lines": { "covered": 0, "total": 0 },
      "branches": { "covered": 0, "total": 0 },
      "evidence": "<public-GitHub-baseline-coverage-URL>"
    },
    "negativeEvidence": {
      "lineBelowFloor": false, "branchBelowFloor": false, "missingFailsClosed": false, "staleFailsClosed": false,
      "evidence": "<public-GitHub-negative-evidence-URL>"
    }
  },
  "review": {
    "headOid": "<same-64-character-Travel-SHA>",
    "independent": false, "protectedMerge": false, "mergeMethod": "squash", "threadsResolved": false,
    "mergeCommitOid": "<distinct-64-character-Travel-merge-SHA>",
    "evidence": "<public-GitHub-independent-review-evidence-URL>"
  }
}
```

This template is deliberately not passing: replace the placeholders and zero counts with verified data, set flags only when there is actual evidence, and keep missing/stale receipts as failures. `registration.mode` must remain `disabled` for this registration gate. The script does not prove an external URL's state or whether a linked issue is closed; reconcile that separately with ASF maintainers. No paid Azure resource or metered exporter is required for this local check.
