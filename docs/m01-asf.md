# M01: Travel ASF registration and rollback

Travel remains independently owned. [ASF](https://github.com/Jamula/SoftwareFactory) may coordinate approved work; it does not own Travel's application, data, access model, notifications, Azure resources or release workflows. This document is the Travel-local registration/evidence contract, not registration in SoftwareFactory, authorization to run hosted work, or proof that any live gate passed. See the [M01 evidence index](m01-evidence.md) for the coordinated release gates.

## Tracking and current evidence

| Scope | Source | Observed state |
| --- | --- | --- |
| Travel tracker | [#18](https://github.com/Jamula/Travel/issues/18) | Open; children [#52](https://github.com/Jamula/Travel/issues/52), [#53](https://github.com/Jamula/Travel/issues/53), [#70](https://github.com/Jamula/Travel/issues/70) are open. |
| Travel-local contract | [PR #231](https://github.com/Jamula/Travel/pull/231), [PR #215](https://github.com/Jamula/Travel/pull/215) | #231 merged the reviewed-head versus squash-commit inequality. #215 remains open and conflicting; its unresolved [ASF review thread](https://github.com/Jamula/Travel/pull/215#discussion_r5096978729) calls out that same substitution. Its other review threads are separate from this evidence contract. Neither PR is live #70 acceptance evidence. |
| External registration | [Jamula/SoftwareFactory#316](https://github.com/Jamula/SoftwareFactory/issues/316) | Open; read-only readiness, disabled registration and separately authorized Stage 2 are distinct. [#390](https://github.com/Jamula/SoftwareFactory/issues/390) owns the external readiness inventory; [#391](https://github.com/Jamula/SoftwareFactory/issues/391) owns a separately authorized synthetic issue-to-PR receipt, not Stage 2. |
| External coverage | [Jamula/SoftwareFactory#347](https://github.com/Jamula/SoftwareFactory/issues/347) | Open; owner `@cyrusjamula` owns production scope `Travel.Api`, `Travel.Web` and `Travel.Azure`. The [published local baseline](https://github.com/Jamula/SoftwareFactory/issues/347#issuecomment-7969897878) is negative: exact commit `6d190adb4dd67c2726e421ce4f4a46242cb0a12e1240444e1db9be49e06aadf1`, 4,012/5,074 lines (79.07%), 3,816/5,865 branches (65.06%), 167 tests passed and one opt-in Cosmos test skipped. This is not a protected report or a current-head result. |
| Travel native policy | [Ruleset 30005293](https://github.com/Jamula/Travel/rules/30005293) | Active on default `main`: 98% minimum coverage, zero drop, squash only, linear history, protected deletion/non-fast-forward, stale Copilot review on push, review-thread resolution, and required GitHub Actions checks `checks`, `coverage` and `release-gates` on up-to-date branches. It requires zero approving human reviews; those settings alone do not satisfy ASF's independent formal review requirement. |
| Other M01 gates | [#45 Azure OTel](https://github.com/Jamula/Travel/issues/45), [#109 $0 monitoring](https://github.com/Jamula/Travel/issues/109), [#110 $0 dashboard](https://github.com/Jamula/Travel/issues/110) | Open; public GitHub monitoring is not Azure OTel export. No live telemetry, owner-visible synthetic failure/recovery notification or dashboard refresh/retention evidence is inferred from this document. |

The 95% line and 95% branch floors in ASF are minimums, not permission to weaken Travel's stronger 98%/zero-drop rule. The current [coverage lane](../infra/coverage/README.md) provides a local 95% measurement/gate, not proof of native enforcement or a passing 98% gate. The external baseline above is evidence of a gap, not an acceptance receipt.

## Registration and ownership contract (#52)

1. Use reusable SoftwareFactory configuration first; do not add a Travel-specific orchestrator or a cross-project runtime dependency. The registration must identify `Jamula/Travel` (GitHub repository ID `1503684866`) and be discoverable by ASF maintainers.
2. Keep `mode: disabled` at rest. A disabled configuration must not execute or merge work, provision resources, deploy, notify travelers, read private trips or change reservations. No live activity is authorized by this document or by an external issue milestone.
3. Record the actual external configuration URL and immutable caller pin (full commit SHA, not a branch/tag) once ASF maintainers supply it. Do not invent a pin or claim registration because a Travel-side document exists. The pin may use 40 or 64 hexadecimal characters depending on the external repository object format; Travel's own exact revision is 64.
4. Use a target-local, independently operable kill switch (`killSwitch: true` in the external disabled-at-rest policy); it must stop only Travel's lane. It must not affect other repositories, shared infrastructure or another lane. Demonstrate that a stopped lane performs no work or writes and that peers were unaffected. Record separate sanitized disabled-at-rest and independent-stop evidence; a policy declaration alone is not a behavior receipt.
5. Require one-commit rollback of only Travel's registration/configuration (`configurationOnly: true`). The rollback must restore the last known disabled state and `killSwitch: true` and stop only Travel's lane; it must not revert a peer project, a shared workflow, or any product/deployment change. Record distinct immutable prior and rollback commits, a single-commit count, sanitized run, proof no work or writes occurred, and proof peers were unaffected. The prior commit must not be inferred from a branch name.
6. Incremental cost is `$0`: no paid ASF/Azure monitoring, Log Analytics, external collector or fallback without separate owner approval. No credentials, tokens, recovery material, booking references, passenger data or private trip data belong in evidence.

## Independent review and rollback (#70)

- Bind evidence to the full actual Travel PR head and reviewed commit. A prior green check, a passing local suite or a configured ruleset alone is not evidence for a new head. The formal review must be `APPROVED` by a non-bot, non-author reviewer in the policy reviewer list and distinct from the implementation agent on that head; a Copilot `COMMENTED` review is not an independent approval. Complete review history must also independently rule out another outstanding `CHANGES_REQUESTED` review, a blocking latest `DISMISSED` review, any `PENDING` review, and an actionable or uncertain Copilot summary that blocks the gate, even if it has no inline threads. An approval and resolved threads do not rule out these separate review states.
- Verify an independent formal review and protected squash merge behavior for a bounded Travel issue/PR. The native rule currently reports zero required human approvals and does require review-thread resolution; do not equate Copilot review with the independent formal review required by ASF. An unresolved review, failing required check or unverified protected merge is not a pass. The protected squash merge commit must be a distinct 64-character Travel commit. It cannot be the reviewed PR head, including a case-only difference; substituting that pre-merge head is not protected-merge evidence.
- Demonstrate that unauthorized work cannot merge and that the Travel-only stop/rollback operates without affecting peers. Require a sanitized negative merge outcome, explicit protected-check evidence for the same head, and proof that a stopped lane performs no work or writes. The rollback demonstration must be explicitly bounded and separately authorized; it is not permission to modify a shared workflow or to merge a PR.
- For evidence, include public issue/PR/run links, exact head, independent reviewer identity if authorized to disclose it, exact check/commit IDs, sanitized negative/positive outcomes and explicit remaining gates. Do not log private data or credentials.
- External #316 and #347 remain open; #390 readiness and #391 synthetic evidence are distinct. #391 requires accepted shared #261/#193/#230 prerequisites, separately authorized hosted execution and $0 controls. It is not a non-synthetic Stage 2 receipt. Do not close Travel #18, #52, #53 or #70 from a local receipt alone.

The merged #231 supplied a local contract fix, not #70 acceptance: its reviewed head was `030e3bb3e3b5a8afc16a7d435647dcb139627e0a5f6c63196876a3ee0f45d265` and the squash merge result was `90921caa4c10e6d27499f564b52d36f07f670bb33553792cb95bacb8f7e35280`. The visible reviews were Copilot `COMMENTED`, not an independent formal approval; no disabled-at-rest run, Travel-only stop or one-commit rollback was supplied. The open #215 branch was not changed by #231 and still reports conflicts and failing checks on its recorded head; that PR's ASF thread remains unresolved. A separate human/provider gate remains for actual external registration, exact-head independent review and protected merge behavior, and the bounded stop/rollback demonstration. The owner must separately authorize any policy/queue change, hosted demonstration or Stage 2 work; no such authorization is granted here.

## Local evidence validator

This optional [Node script](../.github/scripts/check-asf-evidence.mjs) checks a sanitized, externally supplied receipt against a specific 64-character Travel commit. It does not contact GitHub or SoftwareFactory, register Travel, start a workflow, mutate a ruleset, enable an exporter or claim live verification. It enforces Travel's independent 98% line and branch floors and zero-drop policy against supplied baseline counts. It also requires separate disabled-at-rest, stop and rollback evidence fields, plus exact-head formal review, protected checks and an unauthorized merge refusal. A passing result is local validation of supplied claims only; it cannot prove linked content, policy enforcement, reviewer identity or peer isolation.

```powershell
node --test .github/scripts/check-asf-evidence.test.mjs
node .github/scripts/check-asf-evidence.mjs --expected-commit <64-character-Travel-SHA> --evidence <sanitized-json-file>
```

The input is a JSON object outside Git (for example, `artifacts/asf-receipt.json` in the checkout, which is ignored by Git); do not commit tokens or private data. The CLI accepts relative paths from the current checkout working directory or absolute paths inside it, rejects `..` traversal and paths outside that directory, and rejects symlink escapes after resolving the real path. It cannot read a file from an operator's external temporary directory; copy the sanitized receipt into the checkout instead. Use these exact field names; unknown-field diagnostics never echo field names or values. Every `evidence`, `configuration`, `producer`, `mergeEvidence`, `reviewsEvidence`, `checksEvidence`, `approvalEnforcementEvidence`, `checksEnforcementEvidence` and `unauthorizedEvidence` value is a sanitized GitHub HTTPS URL for the exact evidence; URLs with query parameters or embedded credentials are rejected. `callerPin` is the external immutable caller pin, not the Travel commit. The rollback's `priorCommitOid` and `rollbackCommitOid` are distinct external immutable revisions with matching object ID lengths (40/40 or 64/64); `commitCount: 1` must be supported by its evidence. All-zero object IDs are rejected for both supported lengths, including caller pins and 64-character Travel revisions. `priorMode` and `restoredMode` must both be `disabled`; stopped/no-work and peer-isolation results are separate boolean claims supported by the linked stop/rollback evidence. Coverage `covered`/`total` must be safe integer counts with `0 <= covered <= total` and `total > 0`. Head line and branch coverage must each meet 98%, independently. The required `baseline` contains its own sanitized `evidence` URL and covered/total counts for both metrics; those counts may be below 98% (an improvement is allowed), but each head ratio must not be lower than its corresponding baseline ratio. The comparison uses exact integer arithmetic across potentially different totals; a smaller covered count with a proportionally smaller total is not itself a drop. `maxDrop: 0` is required, and `negativeEvidence` must separately record that each below-floor case and missing/stale reports fail closed. Do not enter live-looking links until they actually exist.

`registration.killSwitch.enabled` is the configured availability of the control, distinct from `stopped`, the observed Travel-only stop. `registration.disabledAtRest` is an object that requires separate no-work/no-writes evidence while disabled; its `killSwitch` field must explicitly be boolean `true` to attest that the switch remains enabled at rest. The explicit `noWork` and `noWrites` booleans may be supplied instead of `noWorkOrWrites` for disabled-at-rest, stop and rollback; if both spellings are supplied they must agree. The rollback's `configurationOnly` field must explicitly be boolean `true`: only Travel's registration/configuration was rolled back, not a peer project, a shared workflow, or a product/deployment change. The rollback also requires `credentialRevoked: true`, `queuedLiveMutations: 0` (or `noQueuedLiveMutations: true`), `pinRevertedViaReviewedPr: true`, and `otherPolicyFieldsPreserved: true` (`policyFieldsPreserved` alias); each is backed by `registration.rollback.evidence`. The rollback accepts `priorCommit`/`rollbackCommit` aliases for `priorCommitOid`/`rollbackCommitOid`; if both spellings are supplied, the values must agree ignoring case. `restoredDisabled: true` may be supplied instead of `restoredMode: "disabled"`; if both are present they must each prove the restored disabled mode. Independently, `registration.rollback.restoredKillSwitch: true` (or its `killSwitch` alias) is required to prove the post-rollback switch remains enabled; if both are supplied, each must be true. The disabled-at-rest switch, rollback configuration-only claim, and restored-switch claim do not replace one another; `false`, missing fields and non-boolean values cannot satisfy them.

`review.headOid` and `review.reviewedOid` must both match the supplied 64-character Travel revision; a stale review cannot stand in for a fresh approval. `review.state` is GitHub's formal `APPROVED` state, and `reviewerIsAuthor`/`reviewerIsBot`/`reviewerIsAgent` must be false; `reviewerInPolicy` must be true. `reviewerIsImplementationAgent` is an alias for `reviewerIsAgent`; `reviewerInPolicyReviewers` and `reviewerIsPolicyReviewer` are aliases for `reviewerInPolicy`. When supplied, the `policyReviewers` list (`reviewers` alias) requires `reviewer` and must contain that approving reviewer; `implementationAgent` (`agent` alias) must differ from that reviewer. The fully anonymous claims-only form remains supported when no policy list is supplied. Public GitHub logins may be supplied as `reviewer`, `author`, `policyReviewers` or `implementationAgent` only when authorized to disclose them; the validator rejects a matching author/reviewer or a known bot reviewer if supplied, but does not treat arbitrary `copilot-*` names as bots. GitHub logins cannot contain consecutive hyphens.

`threadsResolved`, `noOutstandingChangeRequests`, `noBlockingDismissedReview` (`noBlockingDismissedReviews` alias), `noPendingReviews`, `noBlockingSummary` and `latestEffectiveApproval` are independently required boolean `true` claims. `latestEffectiveApprovalOnHead` and `latestEffectiveApprovalMatchesHead` are aliases; if multiple spellings are present, each must be true. The latest effective approval must still apply to the reviewed head: an earlier exact-head approval cannot qualify if the same reviewer later approves an older commit, which supersedes it in ASF's review history. `noPendingReviews` attests that no `PENDING` review remains; `noBlockingSummary` attests that no actionable or uncertain Copilot summary blocks the gate, including a summary without any inline thread. The latter is not a claim that all Copilot `COMMENTED` reviews are absent; a Copilot comment is not an independent approval, but a summary that does not block is distinct from an actionable or uncertain one. Resolved threads, an approval, and the other absence claims cannot stand in for these claims; missing, `false` or non-boolean values fail independently. `review.evidence` must link the complete review history, not just the approving review; optional `review.reviewsEvidence` is a dedicated link to that same complete history and, when supplied, must also have proper form and cannot replace the required evidence. The supported source is the Travel PR conversation URL: `https://github.com/Jamula/Travel/pull/<number>`, optionally ending in `/`. A commit list, file view, single issue comment, or other repository's PR is not complete history; `#issuecomment-<id>`, `#pullrequestreview-<id>`, `#discussion_r<id>` (also on alternate paths), and `#r<id>` (including file views) are rejected. Query parameters and embedded credentials are rejected as well. Verify that history shows neither an outstanding `CHANGES_REQUESTED` review nor a blocking latest `DISMISSED` review, as well as neither `PENDING` reviews nor blocking Copilot summaries. `mergeCommitOid` must be a distinct 64-character Travel squash merge commit, not `review.headOid` (case-insensitive); `mergeEvidence` links that protected outcome. The validator does not contact GitHub, so a distinct commit is not proof that a protected merge produced it.

`requiredChecksPassed`, `checkedCommitOid` (`checksCommitOid`, `checksHeadOid` or `checkedOid` aliases), and `checksEvidence` require exact-head check evidence; a prior green run cannot satisfy a new head. Every supplied checked-commit spelling must match the expected 64-character Travel revision, ignoring case; a stale alias cannot be hidden by a matching canonical field. `checksEvidence` must independently identify the linked run and its checked commit; the URL alone is not verified by the validator.

`independentApprovalEnforced` (`independentApprovalRequired`, `approvalEnforced` or `approvalRequired` aliases) and `requiredChecksEnforced` (`statusChecksRequired` alias) must be true. `writerHasWritePermission` (`permittedWriterHasWritePermission` alias) must also be true. For that same permitted writer, require all three separate negative outcomes: `writerWithoutApprovalBlocked` (no independent approval), `writerWithFailedChecksBlocked` (required checks failed), and `writerWithMissingChecksBlocked` (required checks absent). The corresponding `permittedWriter...` forms are aliases; if multiple spellings of an enforcement or refusal claim are supplied, each must be true. `unauthorizedMergeBlocked` and `unauthorizedEvidence` remain required; the latter must demonstrate all three refusals for the same writer. An optional approval, green checks or a refusal for an actor without write access cannot substitute for these outcomes. Optional `approvalEnforcementEvidence` and `checksEnforcementEvidence` may link separate proofs. If native required-status checks or an independent human approval are not protected, do not describe that absence as a pass or assume a local fixture supplied it. The linked evidence, policy and owner gate must still be verified separately.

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
    "disabledAtRest": { "killSwitch": false, "noWork": false, "noWrites": false, "evidence": "<public-GitHub-disabled-at-rest-evidence-URL>" },
    "killSwitch": {
      "enabled": false, "scope": "travel-only", "stopped": false, "noWorkOrWrites": false, "peersUnaffected": false,
      "evidence": "<public-GitHub-stop-evidence-URL>"
    },
    "rollback": {
      "scope": "travel-only", "kind": "one-commit", "configurationOnly": false, "priorCommitOid": "<last-known-disabled-external-commit-SHA>",
      "rollbackCommitOid": "<distinct-external-one-commit-rollback-SHA>", "commitCount": 1, "priorMode": "disabled",
      "restoredMode": "disabled", "restoredKillSwitch": false, "stopped": false, "noWorkOrWrites": false, "peersUnaffected": false,
      "credentialRevoked": false, "queuedLiveMutations": 0, "pinRevertedViaReviewedPr": false, "otherPolicyFieldsPreserved": false,
      "evidence": "<public-GitHub-rollback-evidence-URL>"
    }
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
    "headOid": "<same-64-character-Travel-SHA>", "reviewedOid": "<same-64-character-Travel-SHA>",
    "independent": false, "reviewerIsAuthor": true, "reviewerIsBot": true, "reviewerInPolicy": false, "reviewerIsAgent": true, "state": "APPROVED",
    "protectedMerge": false, "mergeMethod": "squash", "mergeCommitOid": "<distinct-64-character-Travel-merge-SHA>",
    "mergeEvidence": "<public-GitHub-protected-merge-evidence-URL>", "threadsResolved": false,
    "noOutstandingChangeRequests": false, "noBlockingDismissedReview": false, "noPendingReviews": false, "noBlockingSummary": false, "latestEffectiveApproval": false,
    "reviewsEvidence": "<optional-public-GitHub-complete-review-history-URL>", "requiredChecksPassed": false,
    "checkedCommitOid": "<same-64-character-Travel-SHA>", "checksEvidence": "<public-GitHub-exact-head-checks-URL>",
    "independentApprovalEnforced": false, "requiredChecksEnforced": false, "writerHasWritePermission": false,
    "writerWithoutApprovalBlocked": false, "writerWithFailedChecksBlocked": false, "writerWithMissingChecksBlocked": false,
    "unauthorizedMergeBlocked": false, "unauthorizedEvidence": "<public-GitHub-permitted-writer-merge-refusals-URL>",
    "approvalEnforcementEvidence": "<optional-public-GitHub-approval-enforcement-URL>",
    "checksEnforcementEvidence": "<optional-public-GitHub-checks-enforcement-URL>",
    "evidence": "<public-GitHub-complete-review-evidence-URL>"
  }
}
```

This template is deliberately not passing: replace the placeholders and zero counts with verified data, set flags only when there is actual evidence, and keep missing/stale receipts as failures. `registration.mode` must remain `disabled` for this registration gate. The script does not prove an external URL's state or whether a linked issue is closed; reconcile that separately with ASF maintainers. No paid Azure resource or metered exporter is required for this local check.
