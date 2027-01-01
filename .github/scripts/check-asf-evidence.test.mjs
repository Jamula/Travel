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
const url = "https://github.com/Jamula/Travel/actions/runs/123";
const baselineUrl = "https://github.com/Jamula/Travel/actions/runs/122";
const external = "https://github.com/Jamula/SoftwareFactory/issues/316#issuecomment-123";
const root = fileURLToPath(new URL("../../", import.meta.url));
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
    baseline: { lines: { covered: 98, total: 100 }, branches: { covered: 98, total: 100 }, evidence: baselineUrl },
    negativeEvidence: { lineBelowFloor: true, branchBelowFloor: true, missingFailsClosed: true, staleFailsClosed: true, evidence: url },
  },
  review: { headOid: head, independent: true, protectedMerge: true, mergeMethod: "squash", mergeCommitOid: mergeCommit, threadsResolved: true, evidence: url },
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
    "coverage.baseline.evidence is invalid", "coverage.baseline.lines.privateToken is not allowed",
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
  distinct.review.mergeCommitOid = mergeCommit.toUpperCase();
  assert.deepEqual(checkEvidence(distinct, head), []);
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
