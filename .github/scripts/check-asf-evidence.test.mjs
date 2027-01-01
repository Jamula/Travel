import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdir, rm, symlink, writeFile } from "node:fs/promises";
import { basename, dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { checkEvidence } from "./check-asf-evidence.mjs";

const head = "abcdef01".repeat(8);
const otherHead = "12345678".repeat(8);
const mergeCommit = "fedcba98".repeat(8);
const pin = "12345678".repeat(5);
const priorCommit = "87654321".repeat(5);
const rollbackCommit = "abcdef12".repeat(5);
const url = "https://github.com/Jamula/Travel/actions/runs/123";
const reviewHistory = "https://github.com/Jamula/Travel/pull/261";
const baselineUrl = "https://github.com/Jamula/Travel/actions/runs/122";
const external = "https://github.com/Jamula/SoftwareFactory/issues/316#issuecomment-123";
const root = fileURLToPath(new URL("../../", import.meta.url));
const receipt = () => ({
  schemaVersion: 1, repository: "Jamula/Travel", commitOid: head,
  registration: {
    mode: "disabled", callerPin: pin, configuration: external, evidence: external, ownership: "travel",
    disabledAtRest: { killSwitch: true, noWork: true, noWrites: true, evidence: external },
    killSwitch: { enabled: true, scope: "travel-only", stopped: true, noWorkOrWrites: true, peersUnaffected: true, evidence: external },
    rollback: {
      scope: "travel-only", kind: "one-commit", configurationOnly: true, priorCommitOid: priorCommit, rollbackCommitOid: rollbackCommit, commitCount: 1,
      priorMode: "disabled", restoredMode: "disabled", restoredDisabled: true, restoredKillSwitch: true,
      credentialRevoked: true, queuedLiveMutations: 0, pinRevertedViaReviewedPr: true, otherPolicyFieldsPreserved: true,
      stopped: true, noWorkOrWrites: true, peersUnaffected: true, evidence: external,
    },
  },
  coverage: {
    commitOid: head, producer: url, evidence: url, lines: { covered: 98, total: 100 },
    branches: { covered: 98, total: 100 }, floorPercent: 98, maxDrop: 0,
    baseline: { lines: { covered: 98, total: 100 }, branches: { covered: 98, total: 100 }, evidence: baselineUrl },
    negativeEvidence: { lineBelowFloor: true, branchBelowFloor: true, missingFailsClosed: true, staleFailsClosed: true, evidence: url },
  },
  review: {
    headOid: head, reviewedOid: head, independent: true, reviewerIsAuthor: false, reviewerIsBot: false,
    reviewerInPolicy: true, reviewerIsAgent: false, reviewer: "travel-reviewer", policyReviewers: ["travel-reviewer"], implementationAgent: "travel-agent", state: "APPROVED",
    latestEffectiveApproval: true,
    protectedMerge: true, mergeMethod: "squash", mergeCommitOid: mergeCommit, mergeEvidence: url, threadsResolved: true,
    noOutstandingChangeRequests: true, noBlockingDismissedReview: true, noPendingReviews: true, noBlockingSummary: true,
    requiredChecksPassed: true, checkedCommitOid: head, checksEvidence: url,
    independentApprovalEnforced: true, requiredChecksEnforced: true, writerHasWritePermission: true,
    writerWithoutApprovalBlocked: true, writerWithFailedChecksBlocked: true, writerWithMissingChecksBlocked: true,
    unauthorizedMergeBlocked: true, unauthorizedEvidence: url, evidence: reviewHistory,
  },
});

async function fixture(t, name) {
  const directory = join(root, "artifacts", `asf-evidence-${process.pid}-${name}`);
  await mkdir(directory, { recursive: true });
  t.after(() => rm(directory, { recursive: true, force: true }));
  return directory;
}

function cli(path, expected = head) {
  return spawnSync(process.execPath, [join(root, ".github", "scripts", "check-asf-evidence.mjs"), "--expected-commit", expected, "--evidence", path],
    { cwd: root, encoding: "utf8" });
}

test("valid disabled registration evidence preserves the stronger 98% rule and Travel-only rollback", () => {
  assert.deepEqual(checkEvidence(receipt(), head), []);
  const value = receipt();
  value.registration.callerPin = "ABCDEF01".repeat(8);
  value.coverage.lines = { covered: 980, total: 1000 };
  value.coverage.branches = { covered: 49, total: 50 };
  value.review.reviewer = "travel-reviewer";
  value.review.author = "travel-author";
  value.registration.rollback.priorCommitOid = rollbackCommit.toUpperCase();
  value.registration.rollback.rollbackCommitOid = priorCommit;
  assert.deepEqual(checkEvidence(value, head.toUpperCase()), []);
});

test("each coverage floor fails independently and missing, malformed and stale reports fail closed", () => {
  const belowLine = receipt();
  belowLine.coverage.lines.covered = 97;
  assert.deepEqual(checkEvidence(belowLine, head), [
    "coverage.lines is below the 98% Travel floor", "coverage.lines dropped below the baseline (coverage.maxDrop is 0)",
  ]);
  const belowBranch = receipt();
  belowBranch.coverage.branches.covered = 97;
  assert.deepEqual(checkEvidence(belowBranch, head), [
    "coverage.branches is below the 98% Travel floor", "coverage.branches dropped below the baseline (coverage.maxDrop is 0)",
  ]);
  const invalid = receipt();
  invalid.coverage.lines = undefined;
  invalid.coverage.branches = { covered: 2, total: 1 };
  invalid.coverage.commitOid = otherHead;
  assert.deepEqual(checkEvidence(invalid, head), [
    "coverage.commitOid does not match the expected commit",
    "coverage.lines must be an object",
    "coverage.branches must contain integer covered/total counts with 0 <= covered <= total and total > 0",
  ]);
  const negative = receipt();
  negative.coverage.negativeEvidence.staleFailsClosed = false;
  negative.coverage.negativeEvidence.missingFailsClosed = false;
  negative.coverage.negativeEvidence.branchBelowFloor = false;
  negative.coverage.negativeEvidence.lineBelowFloor = false;
  assert.deepEqual(checkEvidence(negative, head), [
    "coverage.negativeEvidence.lineBelowFloor must be true", "coverage.negativeEvidence.branchBelowFloor must be true",
    "coverage.negativeEvidence.missingFailsClosed must be true", "coverage.negativeEvidence.staleFailsClosed must be true",
  ]);
  const enormous = receipt();
  enormous.coverage.lines = { covered: 9800000000000000, total: 10000000000000000 };
  assert.deepEqual(checkEvidence(enormous, head), [
    "coverage.lines must contain integer covered/total counts with 0 <= covered <= total and total > 0",
  ]);
  const exactFloor = receipt();
  exactFloor.coverage.lines = { covered: 8827055269646131, total: 9007199254740950 };
  exactFloor.coverage.baseline.lines = { covered: 98, total: 100 };
  assert.deepEqual(checkEvidence(exactFloor, head), []);
  exactFloor.coverage.lines.covered--;
  assert.deepEqual(checkEvidence(exactFloor, head), [
    "coverage.lines is below the 98% Travel floor", "coverage.lines dropped below the baseline (coverage.maxDrop is 0)",
  ]);
});

test("zero drop compares head with baseline independently for lines and branches using exact ratios", () => {
  const lineDrop = receipt();
  lineDrop.coverage.baseline.lines = { covered: 100, total: 100 };
  assert.deepEqual(checkEvidence(lineDrop, head), ["coverage.lines dropped below the baseline (coverage.maxDrop is 0)"]);
  const branchDrop = receipt();
  branchDrop.coverage.baseline.branches = { covered: 100, total: 100 };
  assert.deepEqual(checkEvidence(branchDrop, head), ["coverage.branches dropped below the baseline (coverage.maxDrop is 0)"]);
  const bothDrop = receipt();
  bothDrop.coverage.baseline.lines = { covered: 99, total: 100 };
  bothDrop.coverage.baseline.branches = { covered: 99, total: 100 };
  assert.deepEqual(checkEvidence(bothDrop, head), [
    "coverage.lines dropped below the baseline (coverage.maxDrop is 0)", "coverage.branches dropped below the baseline (coverage.maxDrop is 0)",
  ]);

  const ratios = receipt();
  ratios.coverage.lines = { covered: 49, total: 50 };
  ratios.coverage.branches = { covered: 99, total: 100 };
  ratios.coverage.baseline.branches = { covered: 1, total: 1 };
  assert.deepEqual(checkEvidence(ratios, head), ["coverage.branches dropped below the baseline (coverage.maxDrop is 0)"]);
  ratios.coverage.branches = { covered: 1, total: 1 };
  ratios.coverage.baseline.branches = { covered: 99, total: 100 };
  assert.deepEqual(checkEvidence(ratios, head), []);
  ratios.coverage.lines = { covered: 98, total: 100 };
  ratios.coverage.baseline.lines = { covered: 97, total: 100 };
  assert.deepEqual(checkEvidence(ratios, head), []);

  const precision = receipt();
  precision.coverage.lines = { covered: 9007199254740988, total: 9007199254740990 };
  precision.coverage.baseline.lines = { covered: 9007199254740989, total: 9007199254740991 };
  precision.coverage.branches = { covered: 9007199254740988, total: 9007199254740990 };
  precision.coverage.baseline.branches = { covered: 9007199254740989, total: 9007199254740991 };
  assert.deepEqual(checkEvidence(precision, head), [
    "coverage.lines dropped below the baseline (coverage.maxDrop is 0)", "coverage.branches dropped below the baseline (coverage.maxDrop is 0)",
  ]);
  [precision.coverage.lines, precision.coverage.baseline.lines] = [precision.coverage.baseline.lines, precision.coverage.lines];
  [precision.coverage.branches, precision.coverage.baseline.branches] = [precision.coverage.baseline.branches, precision.coverage.branches];
  assert.deepEqual(checkEvidence(precision, head), []);
});

test("baseline counts and sanitized evidence are mandatory and cannot bypass zero drop", () => {
  const missing = receipt();
  delete missing.coverage.baseline;
  assert.deepEqual(checkEvidence(missing, head), ["coverage.baseline must be an object"]);
  const invalid = receipt();
  invalid.coverage.baseline = { lines: { covered: 99, total: 0 }, branches: { covered: -1, total: 100 }, evidence: "https://example.com/baseline" };
  assert.deepEqual(checkEvidence(invalid, head), [
    "coverage.baseline.evidence is invalid",
    "coverage.baseline.lines must contain integer covered/total counts with 0 <= covered <= total and total > 0",
    "coverage.baseline.branches must contain integer covered/total counts with 0 <= covered <= total and total > 0",
  ]);
  const fields = receipt();
  fields.coverage.baseline = { lines: { covered: 0, total: 100 }, branches: { covered: 0, total: 100 }, evidence: baselineUrl };
  assert.deepEqual(checkEvidence(fields, head), []);
  delete fields.coverage.baseline.evidence;
  fields.coverage.baseline.lines.privateToken = "do-not-copy";
  fields.coverage.baseline.branches.covered = 9007199254740992;
  assert.deepEqual(checkEvidence(fields, head), [
    "coverage.baseline.evidence is invalid", "coverage.baseline.lines contains an unknown field",
    "coverage.baseline.branches must contain integer covered/total counts with 0 <= covered <= total and total > 0",
  ]);
  fields.coverage.baseline.evidence = `${baselineUrl}?token=do-not-copy`;
  assert.ok(checkEvidence(fields, head).includes("coverage.baseline.evidence is invalid"));
});

test("protected squash merge commit cannot be the reviewed head", () => {
  const same = receipt();
  same.review.mergeCommitOid = head;
  assert.deepEqual(checkEvidence(same, head), ["review.mergeCommitOid must differ from the reviewed head"]);
  same.review.mergeCommitOid = head.toUpperCase();
  assert.deepEqual(checkEvidence(same, head), ["review.mergeCommitOid must differ from the reviewed head"]);
  const missing = receipt();
  delete missing.review.mergeCommitOid;
  assert.deepEqual(checkEvidence(missing, head), ["review.mergeCommitOid must be a 64-character Travel commit"]);
  const invalid = receipt();
  invalid.review.mergeCommitOid = "main";
  assert.deepEqual(checkEvidence(invalid, head), ["review.mergeCommitOid must be a 64-character Travel commit"]);
  const distinct = receipt();
  distinct.review.headOid = head.toUpperCase();
  distinct.review.reviewedOid = head.toUpperCase();
  distinct.review.mergeCommitOid = mergeCommit.toUpperCase();
  assert.deepEqual(checkEvidence(distinct, head), []);
  const wrongReviewed = receipt();
  wrongReviewed.review.reviewedOid = otherHead;
  assert.deepEqual(checkEvidence(wrongReviewed, head), ["review.reviewedOid does not match the expected commit"]);
  wrongReviewed.review.headOid = otherHead;
  assert.deepEqual(checkEvidence(wrongReviewed, head), [
    "review.headOid does not match the expected commit", "review.reviewedOid does not match the expected commit",
  ]);
});

test("registration, ownership, stop and independent protected review cannot silently weaken", () => {
  const value = receipt();
  value.registration.mode = "enabled";
  value.registration.callerPin = "main";
  value.registration.ownership = "softwarefactory";
  value.registration.killSwitch.enabled = false;
  value.registration.killSwitch.scope = "shared";
  value.registration.rollback.kind = "all";
  value.registration.rollback.scope = "shared";
  value.coverage.floorPercent = 95;
  value.coverage.maxDrop = 1;
  value.review = {
    ...value.review, headOid: otherHead, reviewedOid: otherHead, independent: false, protectedMerge: false,
    mergeMethod: "merge", threadsResolved: false,
  };
  assert.deepEqual(checkEvidence(value, head), [
    "registration.mode must be disabled", "registration.callerPin is invalid", "registration.ownership must be travel",
    "registration.killSwitch.enabled must be true", "registration.killSwitch.scope must be travel-only", "registration.rollback.scope must be travel-only",
    "registration.rollback.kind must be one-commit", "coverage.floorPercent must be 98", "coverage.maxDrop must be 0",
    "review.headOid does not match the expected commit", "review.reviewedOid does not match the expected commit",
    "review.independent must be true", "review.protectedMerge must be true", "review.mergeMethod must be squash", "review.threadsResolved must be true",
  ]);
});

test("disabled-at-rest requires an explicit switch state and evidence independent of stop and rollback", () => {
  const value = receipt();
  assert.deepEqual(checkEvidence(value, head), []);
  for (const invalid of [undefined, false, "true", 1, null]) {
    value.registration.disabledAtRest.killSwitch = invalid;
    assert.deepEqual(checkEvidence(value, head), ["registration.disabledAtRest.killSwitch must be true"]);
  }
  delete value.registration.disabledAtRest.killSwitch;
  assert.deepEqual(checkEvidence(value, head), ["registration.disabledAtRest.killSwitch must be true"]);
  value.registration.disabledAtRest.killSwitch = true;
  for (const invalid of [undefined, "https://example.com/disabled"]) {
    value.registration.disabledAtRest.evidence = invalid;
    assert.deepEqual(checkEvidence(value, head), ["registration.disabledAtRest.evidence is invalid"]);
  }
  delete value.registration.disabledAtRest.evidence;
  assert.deepEqual(checkEvidence(value, head), ["registration.disabledAtRest.evidence is invalid"]);
  value.registration.disabledAtRest.evidence = external;
  value.registration.killSwitch.enabled = false;
  value.registration.rollback.restoredKillSwitch = false;
  assert.deepEqual(checkEvidence(value, head), [
    "registration.killSwitch.enabled must be true", "registration.rollback.restoredKillSwitch must be true",
  ]);
});

test("disabled-at-rest, stop and rollback require separate evidence and Travel-only no-work outcomes", () => {
  const missing = receipt();
  delete missing.registration.disabledAtRest;
  delete missing.registration.killSwitch;
  delete missing.registration.rollback;
  assert.deepEqual(checkEvidence(missing, head), [
    "registration.disabledAtRest must be an object", "registration.killSwitch must be an object", "registration.rollback must be an object",
  ]);
  const value = receipt();
  const { disabledAtRest, killSwitch, rollback } = value.registration;
  disabledAtRest.noWork = false;
  disabledAtRest.noWrites = "true";
  disabledAtRest.evidence = "https://example.com/disabled";
  killSwitch.stopped = false;
  killSwitch.noWorkOrWrites = false;
  killSwitch.peersUnaffected = false;
  delete killSwitch.evidence;
  rollback.restoredDisabled = false;
  rollback.stopped = false;
  rollback.noWorkOrWrites = false;
  rollback.peersUnaffected = false;
  delete rollback.evidence;
  assert.deepEqual(checkEvidence(value, head), [
    "registration.disabledAtRest.noWork must be true", "registration.disabledAtRest.noWrites must be true",
    "registration.disabledAtRest.evidence is invalid", "registration.killSwitch.stopped must be true",
    "registration.killSwitch.noWorkOrWrites must be true", "registration.killSwitch.peersUnaffected must be true",
    "registration.killSwitch.evidence is invalid", "registration.rollback.restoredDisabled must be true",
    "registration.rollback.stopped must be true", "registration.rollback.noWorkOrWrites must be true",
    "registration.rollback.peersUnaffected must be true", "registration.rollback.evidence is invalid",
  ]);
  delete value.registration.killSwitch.noWorkOrWrites;
  delete value.registration.rollback.noWorkOrWrites;
  assert.ok(checkEvidence(value, head).includes("registration.killSwitch.noWorkOrWrites must be true"));
  assert.ok(checkEvidence(value, head).includes("registration.rollback.noWorkOrWrites must be true"));
});

test("rollback requires an explicit configuration-only claim backed by its own evidence", () => {
  const value = receipt();
  assert.deepEqual(checkEvidence(value, head), []);
  const rollback = value.registration.rollback;
  delete rollback.configurationOnly;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.configurationOnly must be true"]);
  for (const claim of [false, "true"]) {
    rollback.configurationOnly = claim;
    assert.deepEqual(checkEvidence(value, head), ["registration.rollback.configurationOnly must be true"]);
  }
  rollback.configurationOnly = true;
  for (const evidence of [undefined, "https://example.com/rollback"]) {
    if (evidence === undefined) delete rollback.evidence;
    else rollback.evidence = evidence;
    assert.deepEqual(checkEvidence(value, head), ["registration.rollback.evidence is invalid"]);
  }
  rollback.configurationOnly = false;
  assert.deepEqual(checkEvidence(value, head), [
    "registration.rollback.configurationOnly must be true", "registration.rollback.evidence is invalid",
  ]);
});

test("rollback requires distinct immutable revisions, a single commit and a restored disabled mode", () => {
  const value = receipt();
  value.registration.rollback = {
    ...value.registration.rollback, priorCommitOid: "main", rollbackCommitOid: "main", commitCount: 2,
    priorMode: "enabled", restoredMode: "enabled",
  };
  assert.deepEqual(checkEvidence(value, head), [
    "registration.rollback.priorCommitOid must be a 40- or 64-character immutable commit",
    "registration.rollback.rollbackCommitOid must be a 40- or 64-character immutable commit",
    "registration.rollback.commitCount must be 1", "registration.rollback.priorMode must be disabled", "registration.rollback.restoredMode must be disabled",
  ]);
  value.registration.rollback.priorCommitOid = priorCommit;
  value.registration.rollback.rollbackCommitOid = priorCommit.toUpperCase();
  assert.ok(checkEvidence(value, head).includes("registration.rollback.rollbackCommitOid must differ from the prior commit"));
  value.registration.rollback.rollbackCommitOid = rollbackCommit;
  value.registration.rollback.priorCommitOid = undefined;
  assert.ok(checkEvidence(value, head).includes("registration.rollback.priorCommitOid must be a 40- or 64-character immutable commit"));
  const aliases = receipt();
  delete aliases.registration.rollback.priorCommitOid;
  delete aliases.registration.rollback.rollbackCommitOid;
  aliases.registration.rollback.priorCommit = "1".repeat(41);
  aliases.registration.rollback.rollbackCommit = "main";
  assert.deepEqual(checkEvidence(aliases, head), [
    "registration.rollback.priorCommit must be a 40- or 64-character immutable commit",
    "registration.rollback.rollbackCommit must be a 40- or 64-character immutable commit",
  ]);
  aliases.registration.rollback.priorCommit = priorCommit;
  aliases.registration.rollback.rollbackCommit = rollbackCommit;
  assert.deepEqual(checkEvidence(aliases, head), []);
  aliases.registration.rollback.priorCommitOid = priorCommit.toUpperCase();
  aliases.registration.rollback.rollbackCommitOid = rollbackCommit.toUpperCase();
  assert.deepEqual(checkEvidence(aliases, head), []);
  aliases.registration.rollback.priorCommit = rollbackCommit;
  aliases.registration.rollback.rollbackCommit = priorCommit;
  assert.deepEqual(checkEvidence(aliases, head), [
    "registration.rollback.priorCommit must match priorCommitOid", "registration.rollback.rollbackCommit must match rollbackCommitOid",
  ]);
  const restored = receipt();
  delete restored.registration.rollback.restoredMode;
  assert.deepEqual(checkEvidence(restored, head), []);
  delete restored.registration.rollback.restoredDisabled;
  assert.deepEqual(checkEvidence(restored, head), ["registration.rollback.restoredMode must be disabled"]);
});

test("null object IDs are rejected for external rollback and caller pins and for Travel revisions", () => {
  for (const length of [40, 64]) {
    const zero = "0".repeat(length);
    for (const field of ["priorCommitOid", "rollbackCommitOid"]) {
      const value = receipt();
      value.registration.rollback.priorCommitOid = "87654321".repeat(length / 8).slice(0, length);
      value.registration.rollback.rollbackCommitOid = "abcdef12".repeat(length / 8).slice(0, length);
      value.registration.rollback[field] = zero;
      assert.deepEqual(checkEvidence(value, head), [`registration.rollback.${field} must be a 40- or 64-character immutable commit`]);
      value.registration.rollback[field] = `000${"1".repeat(length - 3)}`;
      assert.deepEqual(checkEvidence(value, head), []);
    }
    const alias = receipt();
    delete alias.registration.rollback.priorCommitOid;
    alias.registration.rollback.rollbackCommitOid = "abcdef12".repeat(length / 8).slice(0, length);
    alias.registration.rollback.priorCommit = zero;
    assert.deepEqual(checkEvidence(alias, head), ["registration.rollback.priorCommit must be a 40- or 64-character immutable commit"]);
    const caller = receipt();
    caller.registration.callerPin = zero;
    assert.deepEqual(checkEvidence(caller, head), ["registration.callerPin is invalid"]);
    if (length === 64) {
      const travel = receipt();
      travel.commitOid = zero;
      travel.coverage.commitOid = zero;
      travel.review.headOid = zero;
      travel.review.reviewedOid = zero;
      travel.review.mergeCommitOid = zero;
      assert.deepEqual(checkEvidence(travel, head), [
        "commitOid must be a 64-character Travel commit", "coverage.commitOid must be a 64-character Travel commit",
        "review.headOid must be a 64-character Travel commit", "review.reviewedOid must be a 64-character Travel commit",
        "review.mergeCommitOid must be a 64-character Travel commit",
      ]);
      assert.ok(checkEvidence(receipt(), zero).includes("expected commit must be a 64-character Travel commit"));
    }
  }
  const same = receipt();
  same.registration.rollback.priorCommitOid = "0".repeat(40);
  same.registration.rollback.rollbackCommitOid = "0".repeat(40);
  assert.deepEqual(checkEvidence(same, head), [
    "registration.rollback.priorCommitOid must be a 40- or 64-character immutable commit",
    "registration.rollback.rollbackCommitOid must be a 40- or 64-character immutable commit",
  ]);
});

test("prior and rollback object IDs must use matching external repository formats", () => {
  for (const [prior, rollback] of [[priorCommit, rollbackCommit.repeat(2).slice(0, 64)], [priorCommit.repeat(2).slice(0, 64), rollbackCommit]]) {
    const value = receipt();
    value.registration.rollback.priorCommitOid = prior;
    value.registration.rollback.rollbackCommitOid = rollback;
    assert.deepEqual(checkEvidence(value, head), ["registration.rollback.rollbackCommitOid must use the same object ID length as the prior commit"]);
  }
  const aliases = receipt();
  delete aliases.registration.rollback.priorCommitOid;
  delete aliases.registration.rollback.rollbackCommitOid;
  aliases.registration.rollback.priorCommit = priorCommit;
  aliases.registration.rollback.rollbackCommit = rollbackCommit.repeat(2).slice(0, 64);
  assert.deepEqual(checkEvidence(aliases, head), ["registration.rollback.rollbackCommit must use the same object ID length as the prior commit"]);
  aliases.registration.rollback.priorCommit = priorCommit.repeat(2).slice(0, 64);
  assert.deepEqual(checkEvidence(aliases, head), []);
  aliases.registration.rollback.rollbackCommit = rollbackCommit;
  assert.deepEqual(checkEvidence(aliases, head), ["registration.rollback.rollbackCommit must use the same object ID length as the prior commit"]);
});

test("rollback must restore the Travel-only kill switch even when disabled mode and a prior stop pass", () => {
  const value = receipt();
  delete value.registration.rollback.restoredKillSwitch;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.restoredKillSwitch must be true"]);
  value.registration.rollback.restoredKillSwitch = false;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.restoredKillSwitch must be true"]);
  value.registration.rollback.restoredKillSwitch = "true";
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.restoredKillSwitch must be true"]);
  value.registration.rollback.restoredKillSwitch = true;
  assert.deepEqual(checkEvidence(value, head), []);
  value.registration.rollback.killSwitch = true;
  assert.deepEqual(checkEvidence(value, head), []);
  value.registration.rollback.killSwitch = false;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.killSwitch must be true"]);
  delete value.registration.rollback.restoredKillSwitch;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.killSwitch must be true"]);
  value.registration.rollback.killSwitch = true;
  assert.deepEqual(checkEvidence(value, head), []);
});

test("separate and combined no-work observations must agree for disabled-at-rest, stop and rollback", () => {
  for (const name of ["disabledAtRest", "killSwitch", "rollback"]) {
    const value = receipt();
    const operation = value.registration[name];
    operation.noWork = true;
    operation.noWrites = true;
    operation.noWorkOrWrites = true;
    assert.deepEqual(checkEvidence(value, head), []);
    operation.noWrites = false;
    assert.deepEqual(checkEvidence(value, head), [
      `registration.${name}.noWrites must be true`, `registration.${name}.noWorkOrWrites must match noWrites`,
    ]);
    delete operation.noWorkOrWrites;
    delete operation.noWork;
    operation.noWrites = true;
    assert.deepEqual(checkEvidence(value, head), [`registration.${name}.noWork must be true`]);
    delete operation.noWrites;
    assert.deepEqual(checkEvidence(value, head), [`registration.${name}.noWorkOrWrites must be true`]);
    operation.noWorkOrWrites = false;
    assert.deepEqual(checkEvidence(value, head), [`registration.${name}.noWorkOrWrites must be true`]);
  }
});

test("formal independent approval, protected checks and unauthorized merge refusal require exact evidence", () => {
  const value = receipt();
  value.review = {
    ...value.review, reviewedOid: otherHead, reviewerIsAuthor: true, reviewerIsBot: true, state: "COMMENTED",
    mergeCommitOid: "main", mergeEvidence: "https://example.com/merge",
    requiredChecksPassed: false, checksEvidence: "https://example.com/checks",
    unauthorizedMergeBlocked: false, unauthorizedEvidence: "https://example.com/negative",
  };
  assert.deepEqual(checkEvidence(value, head), [
    "review.reviewedOid does not match the expected commit", "review.reviewerIsAuthor must be false", "review.reviewerIsBot must be false",
    "review.state must be APPROVED", "review.mergeCommitOid must be a 64-character Travel commit", "review.mergeEvidence is invalid",
    "review.requiredChecksPassed must be true", "review.checksEvidence is invalid",
    "review.unauthorizedMergeBlocked must be true", "review.unauthorizedEvidence is invalid",
  ]);
  const missing = receipt();
  for (const key of ["reviewedOid", "state", "mergeCommitOid", "mergeEvidence", "unauthorizedMergeBlocked", "unauthorizedEvidence"])
    delete missing.review[key];
  assert.deepEqual(checkEvidence(missing, head), [
    "review.reviewedOid must be a 64-character Travel commit", "review.state must be APPROVED",
    "review.mergeCommitOid must be a 64-character Travel commit", "review.mergeEvidence is invalid",
    "review.unauthorizedMergeBlocked must be true", "review.unauthorizedEvidence is invalid",
  ]);
});

test("required checks must identify the exact expected Travel commit even when their evidence URL is green", () => {
  const value = receipt();
  delete value.review.checkedCommitOid;
  assert.deepEqual(checkEvidence(value, head), ["review.checkedCommitOid must be a 64-character Travel commit"]);
  for (const invalid of [otherHead, "main", "0".repeat(64), null]) {
    value.review.checkedCommitOid = invalid;
    assert.deepEqual(checkEvidence(value, head), [invalid === otherHead ? "review.checkedCommitOid does not match the expected commit" : "review.checkedCommitOid must be a 64-character Travel commit"]);
  }
  value.review.checkedCommitOid = head.toUpperCase();
  assert.deepEqual(checkEvidence(value, head), []);
  value.review.checksCommitOid = otherHead;
  assert.deepEqual(checkEvidence(value, head), ["review.checksCommitOid does not match the expected commit"]);
  delete value.review.checkedCommitOid;
  value.review.checksCommitOid = head;
  assert.deepEqual(checkEvidence(value, head), []);
});

test("protected merge requires writer-permission and separate approval and required-check refusal evidence", () => {
  const value = receipt();
  for (const [field, invalid] of [
    ["independentApprovalEnforced", false], ["requiredChecksEnforced", false], ["writerHasWritePermission", false],
    ["writerWithoutApprovalBlocked", false], ["writerWithFailedChecksBlocked", false], ["writerWithMissingChecksBlocked", false],
  ]) {
    value.review[field] = invalid;
    assert.deepEqual(checkEvidence(value, head), [`review.${field} must be true`]);
    delete value.review[field];
    assert.deepEqual(checkEvidence(value, head), [`review.${field} must be true`]);
    value.review[field] = true;
  }
  value.review.approvalEnforcementEvidence = "https://example.com/approval";
  value.review.checksEnforcementEvidence = "https://github.com/Jamula/Travel/pull/261?token=private";
  assert.deepEqual(checkEvidence(value, head), ["review.approvalEnforcementEvidence is invalid", "review.checksEnforcementEvidence is invalid"]);
  value.review.approvalEnforcementEvidence = url;
  value.review.checksEnforcementEvidence = url;
  delete value.review.unauthorizedEvidence;
  assert.deepEqual(checkEvidence(value, head), ["review.unauthorizedEvidence is invalid"]);
  value.review.unauthorizedEvidence = url;
  assert.deepEqual(checkEvidence(value, head), []);
});

test("formal approval and resolved threads still require no outstanding change requests backed by complete review evidence", () => {
  const value = receipt();
  delete value.review.noOutstandingChangeRequests;
  assert.deepEqual(checkEvidence(value, head), ["review.noOutstandingChangeRequests must be true"]);
  value.review.noOutstandingChangeRequests = false;
  assert.deepEqual(checkEvidence(value, head), ["review.noOutstandingChangeRequests must be true"]);
  value.review.noOutstandingChangeRequests = "true";
  assert.deepEqual(checkEvidence(value, head), ["review.noOutstandingChangeRequests must be true"]);
  value.review.noOutstandingChangeRequests = true;
  delete value.review.evidence;
  assert.deepEqual(checkEvidence(value, head), ["review.evidence is invalid"]);
  value.review.evidence = reviewHistory;
  value.review.reviewsEvidence = "https://example.com/reviews";
  assert.deepEqual(checkEvidence(value, head), ["review.reviewsEvidence is invalid"]);
  value.review.reviewsEvidence = `${url}?token=synthetic-do-not-print`;
  assert.deepEqual(checkEvidence(value, head), ["review.reviewsEvidence is invalid"]);
  assert.doesNotMatch(checkEvidence(value, head).join("\n"), /synthetic-do-not-print/);
  for (const link of ["https://github.com/Jamula/Travel/pull/261/commits", "https://github.com/Jamula/Travel/pull/261#issuecomment-123", "https://github.com/Jamula/Travel/pull/261/files", "https://github.com/Jamula/SoftwareFactory/pull/261", url]) {
    value.review.evidence = link;
    value.review.reviewsEvidence = link;
    assert.deepEqual(checkEvidence(value, head), [
      "review.reviewsEvidence must link the Travel PR conversation, not a single comment or another PR view",
      "review.evidence must link the Travel PR conversation, not a single comment or another PR view",
    ]);
    value.review.reviewsEvidence = reviewHistory;
    assert.deepEqual(checkEvidence(value, head), ["review.evidence must link the Travel PR conversation, not a single comment or another PR view"]);
    value.review.evidence = reviewHistory;
    value.review.reviewsEvidence = link;
    assert.deepEqual(checkEvidence(value, head), ["review.reviewsEvidence must link the Travel PR conversation, not a single comment or another PR view"]);
  }
  value.review.evidence = `${reviewHistory}/`;
  value.review.reviewsEvidence = reviewHistory;
  assert.deepEqual(checkEvidence(value, head), []);
  delete value.review.reviewsEvidence;
  for (const path of ["pull/261#pullrequestreview-123", "pull/261#discussion_r123", "pull/261/files#r123", "pull/x/../215#discussion_r123", "pull/215/files#r123-extra"]) {
    const link = `https://github.com/Jamula/Travel/${path}`;
    value.review.evidence = link;
    value.review.reviewsEvidence = link;
    assert.deepEqual(checkEvidence(value, head), [
      "review.reviewsEvidence must link complete review history, not a single review or thread",
      "review.evidence must link complete review history, not a single review or thread",
    ]);
    value.review.reviewsEvidence = "https://github.com/Jamula/Travel/pull/261";
    assert.deepEqual(checkEvidence(value, head), ["review.evidence must link complete review history, not a single review or thread"]);
    value.review.evidence = "https://github.com/Jamula/Travel/pull/261";
    value.review.reviewsEvidence = link;
    assert.deepEqual(checkEvidence(value, head), ["review.reviewsEvidence must link complete review history, not a single review or thread"]);
    delete value.review.reviewsEvidence;
    value.review.evidence = link;
    assert.deepEqual(checkEvidence(value, head), ["review.evidence must link complete review history, not a single review or thread"]);
  }
  value.review.evidence = "https://github.com/Jamula/Travel/pull/261";
  value.review.reviewsEvidence = "https://github.com/Jamula/Travel/pull/261";
  assert.deepEqual(checkEvidence(value, head), []);
  value.review.evidence = reviewHistory;
  value.review.reviewsEvidence = "https://github.com/Jamula/Travel/pull/261";
  assert.deepEqual(checkEvidence(value, head), []);
});

test("no blocking dismissed review is independently required and backed by complete history", () => {
  const value = receipt();
  for (const invalid of [undefined, false, "true"]) {
    if (invalid === undefined) delete value.review.noBlockingDismissedReview;
    else value.review.noBlockingDismissedReview = invalid;
    assert.deepEqual(checkEvidence(value, head), ["review.noBlockingDismissedReview must be true"]);
  }
  value.review.noBlockingDismissedReview = true;
  value.review.reviewsEvidence = "https://github.com/Jamula/Travel/pull/261/files#r123";
  assert.deepEqual(checkEvidence(value, head), ["review.reviewsEvidence must link complete review history, not a single review or thread"]);
  value.review.reviewsEvidence = "https://github.com/Jamula/Travel/pull/261";
  assert.deepEqual(checkEvidence(value, head), []);
  delete value.review.reviewsEvidence;
  delete value.review.evidence;
  assert.deepEqual(checkEvidence(value, head), ["review.evidence is invalid"]);
  value.review.evidence = reviewHistory;
  delete value.review.noBlockingDismissedReview;
  value.review.noBlockingDismissedReviews = true;
  assert.deepEqual(checkEvidence(value, head), []);
  value.review.noBlockingDismissedReview = false;
  assert.deepEqual(checkEvidence(value, head), ["review.noBlockingDismissedReview must be true"]);
});

test("approval and resolved threads require no pending reviews or blocking summaries backed by complete history", () => {
  const value = receipt();
  delete value.review.noPendingReviews;
  delete value.review.noBlockingSummary;
  assert.deepEqual(checkEvidence(value, head), ["review.noPendingReviews must be true", "review.noBlockingSummary must be true"]);
  value.review.noPendingReviews = false;
  value.review.noBlockingSummary = "true";
  assert.deepEqual(checkEvidence(value, head), ["review.noPendingReviews must be true", "review.noBlockingSummary must be true"]);
  value.review.noPendingReviews = true;
  value.review.noBlockingSummary = false;
  assert.deepEqual(checkEvidence(value, head), ["review.noBlockingSummary must be true"]);
  value.review.noBlockingSummary = true;
  value.review.noPendingReviews = "true";
  assert.deepEqual(checkEvidence(value, head), ["review.noPendingReviews must be true"]);
  value.review.noPendingReviews = true;
  value.review.reviewsEvidence = "https://github.com/Jamula/Travel/pull/261/files#r123";
  assert.deepEqual(checkEvidence(value, head), ["review.reviewsEvidence must link complete review history, not a single review or thread"]);
  value.review.reviewsEvidence = "https://github.com/Jamula/Travel/pull/261";
  assert.deepEqual(checkEvidence(value, head), []);
  delete value.review.reviewsEvidence;
  delete value.review.evidence;
  assert.deepEqual(checkEvidence(value, head), ["review.evidence is invalid"]);
  value.review.evidence = "https://github.com/Jamula/Travel/pull/261#discussion_r123";
  assert.deepEqual(checkEvidence(value, head), ["review.evidence must link complete review history, not a single review or thread"]);
  value.review.evidence = "https://github.com/Jamula/Travel/pull/261";
  assert.deepEqual(checkEvidence(value, head), []);
});

test("an earlier exact-head approval cannot stand in for the latest effective approval from the same reviewer", () => {
  const value = receipt();
  delete value.review.latestEffectiveApproval;
  assert.deepEqual(checkEvidence(value, head), ["review.latestEffectiveApproval must be true"]);
  for (const invalid of [false, "true", null]) {
    value.review.latestEffectiveApproval = invalid;
    assert.deepEqual(checkEvidence(value, head), ["review.latestEffectiveApproval must be true"]);
  }
  value.review.latestEffectiveApproval = true;
  value.review.evidence = "https://github.com/Jamula/Travel/pull/261#pullrequestreview-123";
  assert.deepEqual(checkEvidence(value, head), ["review.evidence must link complete review history, not a single review or thread"]);
  value.review.evidence = "https://github.com/Jamula/Travel/pull/261";
  value.review.reviewsEvidence = "https://github.com/Jamula/Travel/pull/261/files#r123";
  assert.deepEqual(checkEvidence(value, head), ["review.reviewsEvidence must link complete review history, not a single review or thread"]);
  value.review.reviewsEvidence = "https://github.com/Jamula/Travel/pull/261";
  assert.deepEqual(checkEvidence(value, head), []);
  delete value.review.latestEffectiveApproval;
  value.review.latestEffectiveApprovalOnHead = true;
  assert.deepEqual(checkEvidence(value, head), []);
  value.review.latestEffectiveApprovalMatchesHead = false;
  assert.deepEqual(checkEvidence(value, head), ["review.latestEffectiveApprovalMatchesHead must be true"]);
});

test("rollback requires credential revocation, an empty live queue, reviewed pin reversion and unchanged policy fields", () => {
  const value = receipt();
  const rollback = value.registration.rollback;
  for (const key of ["credentialRevoked", "pinRevertedViaReviewedPr", "otherPolicyFieldsPreserved"]) {
    delete rollback[key];
    assert.deepEqual(checkEvidence(value, head), [`registration.rollback.${key} must be true`]);
    for (const invalid of [false, "true", null]) {
      rollback[key] = invalid;
      assert.deepEqual(checkEvidence(value, head), [`registration.rollback.${key} must be true`]);
    }
    rollback[key] = true;
  }
  delete rollback.queuedLiveMutations;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.queuedLiveMutations must be 0"]);
  for (const invalid of [1, -1, false, "0", null]) {
    rollback.queuedLiveMutations = invalid;
    assert.deepEqual(checkEvidence(value, head), ["registration.rollback.queuedLiveMutations must be 0"]);
  }
  rollback.queuedLiveMutations = 0;
  rollback.policyFieldsPreserved = true;
  assert.deepEqual(checkEvidence(value, head), []);
  rollback.policyFieldsPreserved = false;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.policyFieldsPreserved must be true"]);
  delete rollback.otherPolicyFieldsPreserved;
  delete rollback.policyFieldsPreserved;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.otherPolicyFieldsPreserved must be true"]);
  rollback.policyFieldsPreserved = true;
  delete rollback.queuedLiveMutations;
  rollback.noQueuedLiveMutations = true;
  assert.deepEqual(checkEvidence(value, head), []);
  rollback.noQueuedLiveMutations = false;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.noQueuedLiveMutations must be true"]);
  rollback.queuedLiveMutations = 1;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.queuedLiveMutations must be 0", "registration.rollback.noQueuedLiveMutations must be true"]);
  rollback.queuedLiveMutations = 0;
  rollback.noQueuedLiveMutations = true;
  delete rollback.evidence;
  assert.deepEqual(checkEvidence(value, head), ["registration.rollback.evidence is invalid"]);
});

test("every supplied check-commit and protected-merge alias is independently validated", () => {
  const commits = ["checksCommitOid", "checksHeadOid", "checkedOid"];
  const claims = [
    ["independentApprovalEnforced", "independentApprovalRequired"], ["independentApprovalEnforced", "approvalEnforced"], ["independentApprovalEnforced", "approvalRequired"],
    ["requiredChecksEnforced", "statusChecksRequired"], ["writerHasWritePermission", "permittedWriterHasWritePermission"],
    ["writerWithoutApprovalBlocked", "permittedWriterWithoutApprovalBlocked"], ["writerWithFailedChecksBlocked", "permittedWriterWithFailedChecksBlocked"],
    ["writerWithMissingChecksBlocked", "permittedWriterWithMissingChecksBlocked"],
  ];
  for (const alias of commits) {
    const value = receipt();
    delete value.review.checkedCommitOid;
    value.review[alias] = head.toUpperCase();
    assert.deepEqual(checkEvidence(value, head), []);
    value.review[alias] = otherHead;
    assert.deepEqual(checkEvidence(value, head), [`review.${alias} does not match the expected commit`]);
    value.review.checkedCommitOid = head;
    assert.deepEqual(checkEvidence(value, head), [`review.${alias} does not match the expected commit`]);
    value.review[alias] = head;
    assert.deepEqual(checkEvidence(value, head), []);
  }
  for (const [canonical, alias] of claims) {
    const value = receipt();
    delete value.review[canonical];
    value.review[alias] = true;
    assert.deepEqual(checkEvidence(value, head), []);
    for (const invalid of [false, "true", null]) {
      value.review[alias] = invalid;
      assert.deepEqual(checkEvidence(value, head), [`review.${alias} must be true`]);
      value.review[canonical] = true;
      assert.deepEqual(checkEvidence(value, head), [`review.${alias} must be true`]);
      delete value.review[canonical];
    }
    value.review[alias] = true;
    value.review[canonical] = true;
    assert.deepEqual(checkEvidence(value, head), []);
  }
});

test("approving reviewer must be in the policy and distinct from the implementation agent", () => {
  const value = receipt();
  delete value.review.reviewerInPolicy;
  delete value.review.reviewerIsAgent;
  assert.deepEqual(checkEvidence(value, head), ["review.reviewerInPolicy must be true", "review.reviewerIsAgent must be false"]);
  value.review.reviewerInPolicy = false;
  value.review.reviewerIsAgent = true;
  assert.deepEqual(checkEvidence(value, head), ["review.reviewerInPolicy must be true", "review.reviewerIsAgent must be false"]);
  value.review.reviewerInPolicy = true;
  value.review.reviewerIsAgent = false;
  value.review.policyReviewers = ["not-the-reviewer"];
  value.review.implementationAgent = "TRAVEL-REVIEWER";
  assert.deepEqual(checkEvidence(value, head), ["review.reviewer must be in policyReviewers", "review.reviewer must differ from the implementation agent"]);
  value.review.policyReviewers = ["not-the-reviewer", "TRAVEL-REVIEWER"];
  value.review.implementationAgent = "travel-agent";
  assert.deepEqual(checkEvidence(value, head), []);
  value.review.policyReviewers = ["travel-reviewer", "TRAVEL-REVIEWER"];
  assert.deepEqual(checkEvidence(value, head), ["review.policyReviewers must not contain duplicate GitHub logins"]);
  value.review.policyReviewers = [];
  value.review.implementationAgent = "bad login";
  assert.deepEqual(checkEvidence(value, head), ["review.policyReviewers must be a nonempty array of GitHub logins", "review.implementationAgent is invalid"]);
  value.review.policyReviewers = ["travel-reviewer"];
  value.review.implementationAgent = "travel-agent";
  delete value.review.reviewer;
  delete value.review.policyReviewers;
  delete value.review.implementationAgent;
  assert.deepEqual(checkEvidence(value, head), []);
  value.review.reviewerInPolicyReviewers = true;
  value.review.reviewerIsImplementationAgent = false;
  delete value.review.reviewerInPolicy;
  delete value.review.reviewerIsAgent;
  assert.deepEqual(checkEvidence(value, head), []);
  value.review.reviewerIsPolicyReviewer = false;
  value.review.reviewerIsAgent = true;
  assert.deepEqual(checkEvidence(value, head), ["review.reviewerIsPolicyReviewer must be true", "review.reviewerIsAgent must be false"]);
  const aliases = receipt();
  aliases.review.reviewers = ["TRAVEL-REVIEWER"];
  aliases.review.agent = "travel-agent";
  assert.deepEqual(checkEvidence(aliases, head), []);
  aliases.review.reviewers = ["someone-else"];
  aliases.review.agent = "other-agent";
  assert.deepEqual(checkEvidence(aliases, head), [
    "review.reviewers must match policyReviewers", "review.reviewer must be in reviewers", "review.agent must match implementationAgent",
  ]);
});

test("policy reviewer lists require a reviewer identity but fully anonymous claims remain supported", () => {
  const value = receipt();
  value.review.author = "travel-author";
  value.review.policyReviewers = ["travel-author"];
  delete value.review.reviewer;
  assert.deepEqual(checkEvidence(value, head), ["review.reviewer is required when a policy reviewer list is supplied"]);
  for (const invalid of [null, "", "invalid login"]) {
    value.review.reviewer = invalid;
    assert.deepEqual(checkEvidence(value, head), [
      "review.reviewer is invalid", "review.reviewer is required when a policy reviewer list is supplied",
    ]);
  }
  value.review.reviewer = "travel-reviewer";
  assert.deepEqual(checkEvidence(value, head), ["review.reviewer must be in policyReviewers"]);
  value.review.reviewer = "travel-author";
  assert.deepEqual(checkEvidence(value, head), ["review.reviewer must differ from the PR author"]);
  delete value.review.reviewer;
  delete value.review.policyReviewers;
  delete value.review.implementationAgent;
  assert.deepEqual(checkEvidence(value, head), []);
  delete value.review.author;
  assert.deepEqual(checkEvidence(value, head), []);
  value.review.reviewers = ["travel-author"];
  assert.deepEqual(checkEvidence(value, head), ["review.reviewer is required when a policy reviewer list is supplied"]);
  value.review.reviewer = "invalid login";
  assert.deepEqual(checkEvidence(value, head), [
    "review.reviewer is invalid", "review.reviewer is required when a policy reviewer list is supplied",
  ]);
  value.review.reviewer = "travel-reviewer";
  assert.deepEqual(checkEvidence(value, head), ["review.reviewer must be in reviewers"]);
  value.review.author = "travel-author";
  value.review.reviewer = "travel-author";
  assert.deepEqual(checkEvidence(value, head), ["review.reviewer must differ from the PR author"]);
  value.review.reviewer = "travel-reviewer";
  value.review.reviewers = ["TRAVEL-REVIEWER"];
  assert.deepEqual(checkEvidence(value, head), []);
});

test("public reviewer identities cannot contradict independence or identify a known bot", () => {
  const value = receipt();
  value.review.reviewer = "travel--reviewer";
  value.review.author = "travel--author";
  value.review.implementationAgent = "travel--agent";
  value.review.policyReviewers = ["travel--reviewer"];
  assert.deepEqual(checkEvidence(value, head), [
    "review.reviewer is invalid", "review.author is invalid", "review.reviewer is required when a policy reviewer list is supplied",
    "review.policyReviewers must be a nonempty array of GitHub logins", "review.implementationAgent is invalid",
  ]);
  value.review.reviewer = "travel-reviewer";
  value.review.author = "travel-author";
  value.review.implementationAgent = "travel-agent";
  value.review.policyReviewers = ["travel-reviewer"];
  assert.deepEqual(checkEvidence(value, head), []);
  value.review.reviewer = "Travel-Author";
  value.review.author = "travel-author";
  value.review.policyReviewers = ["Travel-Author"];
  assert.deepEqual(checkEvidence(value, head), ["review.reviewer must differ from the PR author"]);
  for (const bot of ["copilot", "copilot[bot]", "copilot-pull-request-reviewer[bot]", "copilot-pull-request-reviewer", "copilot-swe-agent", "openai-code-agent", "openai-code-agent[bot]", "anthropic-code-agent", "anthropic-code-agent[bot]", "chatgpt-codex-connector", "chatgpt-codex-connector[bot]", "github-actions", "github-advanced-security", "github-code-scanning", "dependabot[bot]", "another[bot]"]) {
    value.review.reviewer = bot;
    value.review.policyReviewers = [bot];
    assert.deepEqual(checkEvidence(value, head), ["review.reviewer cannot be a bot"]);
  }
  for (const human of ["copilot-contributor", "copilot-reviewer", "copilot-pull-request-reviewer-helper", "github-actions-maintainer"]) {
    value.review.reviewer = human;
    value.review.policyReviewers = [human];
    assert.deepEqual(checkEvidence(value, head), []);
  }
  value.review.reviewer = "https://example.com/private";
  value.review.author = "invalid login";
  assert.deepEqual(checkEvidence(value, head), [
    "review.reviewer is invalid", "review.author is invalid", "review.reviewer is required when a policy reviewer list is supplied",
  ]);
  value.review.reviewer = "travel-reviewer";
  value.review.author = "github-actions[bot]";
  value.review.policyReviewers = ["travel-reviewer"];
  assert.deepEqual(checkEvidence(value, head), []);
});

test("rejects missing inputs, wrong revisions, untrusted evidence URLs and extra fields", () => {
  assert.ok(checkEvidence(undefined, head).includes("evidence must be an object"));
  assert.ok(checkEvidence(receipt(), "main").includes("expected commit must be a 64-character Travel commit"));
  const value = receipt();
  value.commitOid = otherHead;
  value.registration.evidence = "https://github.com/Jamula/Travel/issues/52?token=private";
  value.review.evidence = "https://example.com/run";
  value.privateToken = "do-not-copy";
  assert.deepEqual(checkEvidence(value, head), [
    "evidence contains an unknown field", "commitOid does not match the expected commit",
    "registration.evidence is invalid", "review.evidence is invalid",
  ]);
  const secret = receipt();
  secret.review["synthetic-do-not-print"] = "value";
  secret.review.anotherUnknown = "value";
  assert.deepEqual(checkEvidence(secret, head), ["review contains an unknown field"]);
  assert.doesNotMatch(checkEvidence(secret, head).join("\n"), /synthetic-do-not-print|anotherUnknown/);
  const credential = receipt();
  credential.registration.configuration = "https://synthetic-user:synthetic-token@github.com/Jamula/SoftwareFactory/issues/316";
  credential.review.unauthorizedEvidence = "https://github.com/Jamula/Travel/pull/215?token=synthetic-token";
  assert.deepEqual(checkEvidence(credential, head), ["registration.configuration is invalid", "review.unauthorizedEvidence is invalid"]);
  assert.doesNotMatch(checkEvidence(credential, head).join("\n"), /synthetic-user|synthetic-token/);
});

test("CLI reports failed gates and does not leak the supplied invalid JSON input", async t => {
  const directory = await fixture(t, "receipt");
  const path = join(directory, "receipt.json");
  await writeFile(path, JSON.stringify(receipt()));
  const pass = cli(relative(root, path));
  assert.equal(pass.status, 0);
  assert.match(pass.stdout, /registration remains disabled/);
  const substituted = receipt();
  substituted.review.mergeCommitOid = head.toUpperCase();
  await writeFile(path, JSON.stringify(substituted));
  const substitutedFail = cli(path);
  assert.equal(substitutedFail.status, 1);
  assert.match(substitutedFail.stderr, /review\.mergeCommitOid must differ from the reviewed head/);
  assert.doesNotMatch(substitutedFail.stderr, new RegExp(head, "i"));
  await writeFile(path, JSON.stringify(receipt()));
  const absolute = cli(path);
  assert.equal(absolute.status, 0);
  const below = receipt();
  below.coverage.branches.covered = 1;
  await writeFile(path, JSON.stringify(below));
  const fail = cli(path);
  assert.equal(fail.status, 1);
  assert.match(fail.stderr, /coverage\.branches is below/);
  const drop = receipt();
  drop.coverage.baseline.lines.covered = 99;
  await writeFile(path, JSON.stringify(drop));
  const baselineFail = cli(path);
  assert.equal(baselineFail.status, 1);
  assert.match(baselineFail.stderr, /coverage\.lines dropped below the baseline/);
  const unverified = receipt();
  unverified.review.unauthorizedMergeBlocked = false;
  unverified.registration.rollback.peersUnaffected = false;
  await writeFile(path, JSON.stringify(unverified));
  const blocked = cli(path);
  assert.equal(blocked.status, 1);
  assert.match(blocked.stderr, /registration\.rollback\.peersUnaffected must be true/);
  assert.match(blocked.stderr, /review\.unauthorizedMergeBlocked must be true/);
  await writeFile(path, "synthetic-do-not-print");
  const malformed = cli(path);
  assert.equal(malformed.status, 1);
  assert.match(malformed.stderr, /Cannot read ASF evidence/);
  assert.doesNotMatch(malformed.stderr, /synthetic-do-not-print/);
  const usage = spawnSync(process.execPath, [join(root, ".github", "scripts", "check-asf-evidence.mjs")], { cwd: root, encoding: "utf8" });
  assert.equal(usage.status, 1);
  assert.match(usage.stderr, /Usage:/);
});

test("CLI confines evidence to cwd and rejects traversal and symlink escapes without leaking paths", async t => {
  const directory = await fixture(t, "paths");
  const path = join(directory, "receipt.json");
  await writeFile(path, JSON.stringify(receipt()));
  const outside = join(dirname(root), "outside.json");
  for (const input of [outside, relative(root, outside), `${relative(root, directory)}/../paths/receipt.json`, root]) {
    const rejected = cli(input);
    assert.equal(rejected.status, 1);
    assert.match(rejected.stderr, /Cannot read ASF evidence file \(UNSAFE_PATH\)/);
    assert.doesNotMatch(rejected.stderr, /outside\.json|receipt\.json/);
  }
  const missing = cli(join(directory, "missing.json"));
  assert.equal(missing.status, 1);
  assert.match(missing.stderr, /Cannot read ASF evidence file \(ENOENT\)/);
  assert.doesNotMatch(missing.stderr, /missing\.json/);

  const internal = join(directory, "internal");
  const external = join(directory, "external");
  await symlink(directory, internal, process.platform === "win32" ? "junction" : "dir");
  await symlink(dirname(process.execPath), external, process.platform === "win32" ? "junction" : "dir");
  assert.equal(cli(join(internal, "receipt.json")).status, 0);
  const escape = cli(join(external, basename(process.execPath)));
  assert.equal(escape.status, 1);
  assert.match(escape.stderr, /Cannot read ASF evidence file \(UNSAFE_PATH\)/);
  assert.doesNotMatch(escape.stderr, /external|node\.exe/);
});
