import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { checkEvidence } from "./check-asf-evidence.mjs";

const head = "abcdef01".repeat(8);
const otherHead = "12345678".repeat(8);
const pin = "12345678".repeat(5);
const url = "https://github.com/Jamula/Travel/actions/runs/123";
const external = "https://github.com/Jamula/SoftwareFactory/issues/316#issuecomment-123";
const receipt = () => ({
  schemaVersion: 1, repository: "Jamula/Travel", commitOid: head,
  registration: {
    mode: "disabled", callerPin: pin, configuration: external, evidence: external, ownership: "travel",
    killSwitch: { enabled: true, scope: "travel-only", evidence: external },
    rollback: { scope: "travel-only", kind: "one-commit", evidence: external },
  },
  coverage: {
    commitOid: head, producer: url, evidence: url, lines: { covered: 98, total: 100 },
    branches: { covered: 98, total: 100 }, floorPercent: 98, maxDrop: 0,
    negativeEvidence: { lineBelowFloor: true, branchBelowFloor: true, missingFailsClosed: true, staleFailsClosed: true, evidence: url },
  },
  review: { headOid: head, independent: true, protectedMerge: true, mergeMethod: "squash", threadsResolved: true, evidence: url },
});

test("valid disabled registration evidence preserves the stronger 98% rule and Travel-only rollback", () => {
  assert.deepEqual(checkEvidence(receipt(), head), []);
  const value = receipt();
  value.registration.callerPin = "ABCDEF01".repeat(8);
  value.coverage.lines = { covered: 980, total: 1000 };
  value.coverage.branches = { covered: 49, total: 50 };
  assert.deepEqual(checkEvidence(value, head.toUpperCase()), []);
});

test("each coverage floor fails independently and missing, malformed and stale reports fail closed", () => {
  const belowLine = receipt();
  belowLine.coverage.lines.covered = 97;
  assert.deepEqual(checkEvidence(belowLine, head), ["coverage.lines is below the 98% Travel floor"]);
  const belowBranch = receipt();
  belowBranch.coverage.branches.covered = 97;
  assert.deepEqual(checkEvidence(belowBranch, head), ["coverage.branches is below the 98% Travel floor"]);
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
  value.review = { ...value.review, headOid: otherHead, independent: false, protectedMerge: false, mergeMethod: "merge", threadsResolved: false };
  assert.deepEqual(checkEvidence(value, head), [
    "registration.mode must be disabled", "registration.callerPin is invalid", "registration.ownership must be travel",
    "registration.killSwitch.enabled must be true", "registration.killSwitch.scope must be travel-only", "registration.rollback.scope must be travel-only",
    "registration.rollback.kind must be one-commit", "coverage.floorPercent must be 98", "coverage.maxDrop must be 0",
    "review.headOid does not match the expected commit", "review.independent must be true", "review.protectedMerge must be true",
    "review.mergeMethod must be squash", "review.threadsResolved must be true",
  ]);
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
    "evidence.privateToken is not allowed", "commitOid does not match the expected commit",
    "registration.evidence is invalid", "review.evidence is invalid",
  ]);
});

test("CLI reports failed gates and does not leak the supplied invalid JSON input", async t => {
  const directory = await mkdtemp(join(tmpdir(), "travel-asf-"));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const path = join(directory, "receipt.json");
  const cli = fileURLToPath(new URL("./check-asf-evidence.mjs", import.meta.url));
  await writeFile(path, JSON.stringify(receipt()));
  const pass = spawnSync(process.execPath, [cli, "--expected-commit", head, "--evidence", path], { encoding: "utf8" });
  assert.equal(pass.status, 0);
  assert.match(pass.stdout, /registration remains disabled/);
  const below = receipt();
  below.coverage.branches.covered = 1;
  await writeFile(path, JSON.stringify(below));
  const fail = spawnSync(process.execPath, [cli, "--expected-commit", head, "--evidence", path], { encoding: "utf8" });
  assert.equal(fail.status, 1);
  assert.match(fail.stderr, /coverage\.branches is below/);
  await writeFile(path, "synthetic-do-not-print");
  const malformed = spawnSync(process.execPath, [cli, "--expected-commit", head, "--evidence", path], { encoding: "utf8" });
  assert.equal(malformed.status, 1);
  assert.match(malformed.stderr, /Cannot read ASF evidence/);
  assert.doesNotMatch(malformed.stderr, /synthetic-do-not-print/);
  const usage = spawnSync(process.execPath, [cli], { encoding: "utf8" });
  assert.equal(usage.status, 1);
  assert.match(usage.stderr, /Usage:/);
});
