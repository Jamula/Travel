import { readFile } from "node:fs/promises";
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";

const travelCommit = /^[0-9a-f]{64}$/i;
const callerPin = /^(?:[0-9a-f]{40}|[0-9a-f]{64})$/i;
const githubEvidence = /^https:\/\/github\.com\/[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+\/[A-Za-z0-9_./-]+(?:#[A-Za-z0-9_-]+)?$/;

function object(value) {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

export function checkEvidence(value, expectedCommit) {
  const failures = [];
  const add = message => failures.push(message);
  const expectedIsValid = typeof expectedCommit === "string" && travelCommit.test(expectedCommit);
  const fields = (record, allowed, label) => {
    if (!object(record)) {
      add(`${label} must be an object`);
      return false;
    }
    for (const key of Object.keys(record))
      if (!allowed.includes(key)) add(`${label}.${key} is not allowed`);
    return true;
  };
  const equals = (actual, expected, label) => {
    if (actual !== expected) add(`${label} must be ${expected}`);
  };
  const match = (actual, pattern, label) => {
    if (typeof actual !== "string" || !pattern.test(actual)) add(`${label} is invalid`);
  };
  const head = (actual, label) => {
    if (typeof actual !== "string" || !travelCommit.test(actual)) add(`${label} must be a 64-character Travel commit`);
    else if (expectedIsValid && actual.toLowerCase() !== expectedCommit.toLowerCase()) add(`${label} does not match the expected commit`);
  };
  const evidence = (actual, label) => match(actual, githubEvidence, label);
  const metric = (counts, label) => {
    if (!fields(counts, ["covered", "total"], label)) return;
    if (!Number.isSafeInteger(counts.covered) || !Number.isSafeInteger(counts.total) ||
      counts.total <= 0 || counts.covered < 0 || counts.covered > counts.total) {
      add(`${label} must contain integer covered/total counts with 0 <= covered <= total and total > 0`);
    } else if (100n * BigInt(counts.covered) < 98n * BigInt(counts.total)) {
      add(`${label} is below the 98% Travel floor`);
    }
  };

  if (!expectedIsValid) add("expected commit must be a 64-character Travel commit");
  if (!fields(value, ["schemaVersion", "repository", "commitOid", "registration", "coverage", "review"], "evidence")) return failures;
  equals(value.schemaVersion, 1, "schemaVersion");
  equals(value.repository, "Jamula/Travel", "repository");
  head(value.commitOid, "commitOid");
  if (fields(value.registration, ["mode", "callerPin", "configuration", "evidence", "ownership", "killSwitch", "rollback"], "registration")) {
    const registration = value.registration;
    equals(registration.mode, "disabled", "registration.mode");
    match(registration.callerPin, callerPin, "registration.callerPin");
    evidence(registration.configuration, "registration.configuration");
    evidence(registration.evidence, "registration.evidence");
    equals(registration.ownership, "travel", "registration.ownership");
    if (fields(registration.killSwitch, ["enabled", "scope", "evidence"], "registration.killSwitch")) {
      equals(registration.killSwitch.enabled, true, "registration.killSwitch.enabled");
      equals(registration.killSwitch.scope, "travel-only", "registration.killSwitch.scope");
      evidence(registration.killSwitch.evidence, "registration.killSwitch.evidence");
    }
    if (fields(registration.rollback, ["scope", "kind", "evidence"], "registration.rollback")) {
      equals(registration.rollback.scope, "travel-only", "registration.rollback.scope");
      equals(registration.rollback.kind, "one-commit", "registration.rollback.kind");
      evidence(registration.rollback.evidence, "registration.rollback.evidence");
    }
  }
  if (fields(value.coverage, ["commitOid", "producer", "evidence", "lines", "branches", "floorPercent", "maxDrop", "negativeEvidence"], "coverage")) {
    const coverage = value.coverage;
    head(coverage.commitOid, "coverage.commitOid");
    evidence(coverage.producer, "coverage.producer");
    evidence(coverage.evidence, "coverage.evidence");
    metric(coverage.lines, "coverage.lines");
    metric(coverage.branches, "coverage.branches");
    equals(coverage.floorPercent, 98, "coverage.floorPercent");
    equals(coverage.maxDrop, 0, "coverage.maxDrop");
    if (fields(coverage.negativeEvidence, ["lineBelowFloor", "branchBelowFloor", "missingFailsClosed", "staleFailsClosed", "evidence"], "coverage.negativeEvidence")) {
      for (const gate of ["lineBelowFloor", "branchBelowFloor", "missingFailsClosed", "staleFailsClosed"])
        equals(coverage.negativeEvidence[gate], true, `coverage.negativeEvidence.${gate}`);
      evidence(coverage.negativeEvidence.evidence, "coverage.negativeEvidence.evidence");
    }
  }
  if (fields(value.review, ["headOid", "independent", "protectedMerge", "mergeMethod", "threadsResolved", "evidence"], "review")) {
    const review = value.review;
    head(review.headOid, "review.headOid");
    equals(review.independent, true, "review.independent");
    equals(review.protectedMerge, true, "review.protectedMerge");
    equals(review.mergeMethod, "squash", "review.mergeMethod");
    equals(review.threadsResolved, true, "review.threadsResolved");
    evidence(review.evidence, "review.evidence");
  }
  return failures;
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const args = process.argv.slice(2);
  if (args.length !== 4 || args[0] !== "--expected-commit" || args[2] !== "--evidence") {
    console.error("Usage: node .github/scripts/check-asf-evidence.mjs --expected-commit <64-character-Travel-SHA> --evidence <sanitized-json-file>");
    process.exitCode = 1;
  } else {
    let receipt;
    try {
      const text = await readFile(args[3], "utf8");
      try { receipt = JSON.parse(text); }
      catch { console.error("Cannot read ASF evidence: invalid JSON"); process.exitCode = 1; }
    } catch (error) {
      console.error(`Cannot read ASF evidence file (${error.code ?? "unknown error"})`);
      process.exitCode = 1;
    }
    if (process.exitCode !== 1) {
      const failures = checkEvidence(receipt, args[1]);
      if (failures.length) {
        console.error(`ASF evidence gates failed:\n${failures.map(failure => `- ${failure}`).join("\n")}`);
        process.exitCode = 1;
      } else {
        console.log(`ASF evidence gates passed for exact Travel revision ${args[1].toLowerCase()}; registration remains disabled. External issue reconciliation and owner approval are separate.`);
      }
    }
  }
}
