import { readFile, realpath } from "node:fs/promises";
import { isAbsolute, relative, resolve } from "node:path";
import { pathToFileURL } from "node:url";

const travelCommit = /^(?=.*[1-9a-f])[0-9a-f]{64}$/i;
const callerPin = /^(?=.*[1-9a-f])(?:[0-9a-f]{40}|[0-9a-f]{64})$/i;
const githubEvidence = /^https:\/\/github\.com\/[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+\/[A-Za-z0-9_./-]+(?:#[A-Za-z0-9_-]+)?$/;
const singleReview = /#(?:pullrequestreview-|discussion_r|r)\d+(?:$|[-_])/i;
const travelReviewHistory = /^https:\/\/github\.com\/Jamula\/Travel\/pull\/[1-9]\d*\/?$/i;
const githubLogin = /^(?!.*--)[a-z\d](?:[a-z\d-]{0,37}[a-z\d])?(?:\[bot\])?$/i;
const botLogin = /^(?:copilot|copilot-pull-request-reviewer|copilot-swe-agent|openai-code-agent|anthropic-code-agent|chatgpt-codex-connector|github-(?:actions|advanced-security|code-scanning)|dependabot)(?:\[bot\])?$/i;

async function readEvidence(file) {
  const root = await realpath(process.cwd());
  const candidate = resolve(root, file);
  if (file.split(/[\\/]/).includes("..")) throw Object.assign(new Error("Unsafe evidence path"), { code: "UNSAFE_PATH" });
  const lexical = relative(root, candidate);
  if (!lexical || lexical.startsWith("..") || isAbsolute(lexical))
    throw Object.assign(new Error("Unsafe evidence path"), { code: "UNSAFE_PATH" });
  const canonical = await realpath(candidate);
  const location = relative(root, canonical);
  if (!location || location.startsWith("..") || isAbsolute(location))
    throw Object.assign(new Error("Unsafe evidence path"), { code: "UNSAFE_PATH" });
  return readFile(canonical, "utf8");
}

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
    if (Object.keys(record).some(key => !allowed.includes(key))) add(`${label} contains an unknown field`);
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
  const immutable = (actual, label) => {
    if (typeof actual !== "string" || !callerPin.test(actual)) {
      add(`${label} must be a 40- or 64-character immutable commit`);
      return false;
    }
    return true;
  };
  const login = (actual, label) => {
    if (typeof actual !== "string" || !githubLogin.test(actual)) add(`${label} is invalid`);
  };
  const sameLogin = (left, right) => typeof left === "string" && typeof right === "string" && left.toLowerCase() === right.toLowerCase();
  const isBot = value => typeof value === "string" && (value.toLowerCase().endsWith("[bot]") || botLogin.test(value));
  const alias = (record, name, alternative) => Object.hasOwn(record, alternative) && !Object.hasOwn(record, name) ? alternative : name;
  const claim = (record, names, expected, label) => {
    const supplied = names.filter(name => Object.hasOwn(record, name));
    if (!supplied.length) equals(undefined, expected, `${label}.${names[0]}`);
    else for (const name of supplied) equals(record[name], expected, `${label}.${name}`);
  };
  const reviewerList = (reviewers, label) => {
    if (!Array.isArray(reviewers) || !reviewers.length || reviewers.some(reviewer => typeof reviewer !== "string" || !githubLogin.test(reviewer)))
      return add(`${label} must be a nonempty array of GitHub logins`);
    if (new Set(reviewers.map(reviewer => reviewer.toLowerCase())).size !== reviewers.length)
      add(`${label} must not contain duplicate GitHub logins`);
  };
  const paired = (record, name, alternative, label) => {
    if (Object.hasOwn(record, name) && Object.hasOwn(record, alternative) &&
      (typeof record[name] !== "string" || typeof record[alternative] !== "string" ||
        record[name].toLowerCase() !== record[alternative].toLowerCase())) add(`${label}.${alternative} must match ${name}`);
  };
  const work = (record, label) => {
    const separate = Object.hasOwn(record, "noWork") || Object.hasOwn(record, "noWrites");
    const combined = Object.hasOwn(record, "noWorkOrWrites");
    if (separate) {
      equals(record.noWork, true, `${label}.noWork`);
      equals(record.noWrites, true, `${label}.noWrites`);
    }
    if (!separate && !combined) equals(record.noWorkOrWrites, true, `${label}.noWorkOrWrites`);
    if (combined) {
      equals(record.noWorkOrWrites, true, `${label}.noWorkOrWrites`);
      if (Object.hasOwn(record, "noWork") && record.noWork !== record.noWorkOrWrites)
        add(`${label}.noWorkOrWrites must match noWork`);
      if (Object.hasOwn(record, "noWrites") && record.noWrites !== record.noWorkOrWrites)
        add(`${label}.noWorkOrWrites must match noWrites`);
    }
  };
  const evidence = (actual, label) => match(actual, githubEvidence, label);
  const completeReviewEvidence = (actual, label) => {
    evidence(actual, label);
    if (typeof actual === "string" && githubEvidence.test(actual) && !travelReviewHistory.test(actual)) {
      if (singleReview.test(actual)) add(`${label} must link complete review history, not a single review or thread`);
      else add(`${label} must link the Travel PR conversation, not a single comment or another PR view`);
    }
  };
  const metric = (counts, label, floor = false) => {
    if (!fields(counts, ["covered", "total"], label)) return null;
    if (!Number.isSafeInteger(counts.covered) || !Number.isSafeInteger(counts.total) ||
      counts.total <= 0 || counts.covered < 0 || counts.covered > counts.total) {
      add(`${label} must contain integer covered/total counts with 0 <= covered <= total and total > 0`);
      return null;
    }
    if (floor && 100n * BigInt(counts.covered) < 98n * BigInt(counts.total)) {
      add(`${label} is below the 98% Travel floor`);
    }
    return counts;
  };
  const compare = (current, baseline, label) => {
    if (current && baseline && BigInt(current.covered) * BigInt(baseline.total) < BigInt(baseline.covered) * BigInt(current.total))
      add(`${label} dropped below the baseline (coverage.maxDrop is 0)`);
  };

  if (!expectedIsValid) add("expected commit must be a 64-character Travel commit");
  if (!fields(value, ["schemaVersion", "repository", "commitOid", "registration", "coverage", "review"], "evidence")) return failures;
  equals(value.schemaVersion, 1, "schemaVersion");
  equals(value.repository, "Jamula/Travel", "repository");
  head(value.commitOid, "commitOid");
  if (fields(value.registration, ["mode", "callerPin", "configuration", "evidence", "ownership", "disabledAtRest", "killSwitch", "rollback"], "registration")) {
    const registration = value.registration;
    equals(registration.mode, "disabled", "registration.mode");
    match(registration.callerPin, callerPin, "registration.callerPin");
    evidence(registration.configuration, "registration.configuration");
    evidence(registration.evidence, "registration.evidence");
    equals(registration.ownership, "travel", "registration.ownership");
    if (fields(registration.disabledAtRest, ["killSwitch", "noWork", "noWrites", "noWorkOrWrites", "evidence"], "registration.disabledAtRest")) {
      equals(registration.disabledAtRest.killSwitch, true, "registration.disabledAtRest.killSwitch");
      work(registration.disabledAtRest, "registration.disabledAtRest");
      evidence(registration.disabledAtRest.evidence, "registration.disabledAtRest.evidence");
    }
    if (fields(registration.killSwitch, ["enabled", "scope", "stopped", "noWork", "noWrites", "noWorkOrWrites", "peersUnaffected", "evidence"], "registration.killSwitch")) {
      equals(registration.killSwitch.enabled, true, "registration.killSwitch.enabled");
      equals(registration.killSwitch.scope, "travel-only", "registration.killSwitch.scope");
      equals(registration.killSwitch.stopped, true, "registration.killSwitch.stopped");
      work(registration.killSwitch, "registration.killSwitch");
      equals(registration.killSwitch.peersUnaffected, true, "registration.killSwitch.peersUnaffected");
      evidence(registration.killSwitch.evidence, "registration.killSwitch.evidence");
    }
    if (fields(registration.rollback, ["scope", "kind", "configurationOnly", "priorCommit", "rollbackCommit", "priorCommitOid", "rollbackCommitOid", "commitCount", "priorMode", "restoredMode", "restoredDisabled", "restoredKillSwitch", "killSwitch", "credentialRevoked", "queuedLiveMutations", "noQueuedLiveMutations", "pinRevertedViaReviewedPr", "otherPolicyFieldsPreserved", "policyFieldsPreserved", "stopped", "noWork", "noWrites", "noWorkOrWrites", "peersUnaffected", "evidence"], "registration.rollback")) {
      equals(registration.rollback.scope, "travel-only", "registration.rollback.scope");
      equals(registration.rollback.kind, "one-commit", "registration.rollback.kind");
      equals(registration.rollback.configurationOnly, true, "registration.rollback.configurationOnly");
      const prior = alias(registration.rollback, "priorCommitOid", "priorCommit");
      const rollback = alias(registration.rollback, "rollbackCommitOid", "rollbackCommit");
      const validPrior = immutable(registration.rollback[prior], `registration.rollback.${prior}`);
      const validRollback = immutable(registration.rollback[rollback], `registration.rollback.${rollback}`);
      paired(registration.rollback, "priorCommitOid", "priorCommit", "registration.rollback");
      paired(registration.rollback, "rollbackCommitOid", "rollbackCommit", "registration.rollback");
      if (validPrior && validRollback) {
        if (registration.rollback[prior].length !== registration.rollback[rollback].length)
          add(`registration.rollback.${rollback} must use the same object ID length as the prior commit`);
        if (registration.rollback[prior].toLowerCase() === registration.rollback[rollback].toLowerCase())
          add(`registration.rollback.${rollback} must differ from the prior commit`);
      }
      equals(registration.rollback.commitCount, 1, "registration.rollback.commitCount");
      equals(registration.rollback.priorMode, "disabled", "registration.rollback.priorMode");
      if (Object.hasOwn(registration.rollback, "restoredMode") || !Object.hasOwn(registration.rollback, "restoredDisabled"))
        equals(registration.rollback.restoredMode, "disabled", "registration.rollback.restoredMode");
      if (Object.hasOwn(registration.rollback, "restoredDisabled"))
        equals(registration.rollback.restoredDisabled, true, "registration.rollback.restoredDisabled");
      const restoredSwitch = alias(registration.rollback, "restoredKillSwitch", "killSwitch");
      equals(registration.rollback[restoredSwitch], true, `registration.rollback.${restoredSwitch}`);
      if (Object.hasOwn(registration.rollback, "restoredKillSwitch") && Object.hasOwn(registration.rollback, "killSwitch"))
        equals(registration.rollback.killSwitch, true, "registration.rollback.killSwitch");
      equals(registration.rollback.credentialRevoked, true, "registration.rollback.credentialRevoked");
      if (Object.hasOwn(registration.rollback, "queuedLiveMutations") || !Object.hasOwn(registration.rollback, "noQueuedLiveMutations"))
        equals(registration.rollback.queuedLiveMutations, 0, "registration.rollback.queuedLiveMutations");
      if (Object.hasOwn(registration.rollback, "noQueuedLiveMutations"))
        equals(registration.rollback.noQueuedLiveMutations, true, "registration.rollback.noQueuedLiveMutations");
      equals(registration.rollback.pinRevertedViaReviewedPr, true, "registration.rollback.pinRevertedViaReviewedPr");
      claim(registration.rollback, ["otherPolicyFieldsPreserved", "policyFieldsPreserved"], true, "registration.rollback");
      equals(registration.rollback.stopped, true, "registration.rollback.stopped");
      work(registration.rollback, "registration.rollback");
      equals(registration.rollback.peersUnaffected, true, "registration.rollback.peersUnaffected");
      evidence(registration.rollback.evidence, "registration.rollback.evidence");
    }
  }
  if (fields(value.coverage, ["commitOid", "producer", "evidence", "lines", "branches", "floorPercent", "maxDrop", "baseline", "negativeEvidence"], "coverage")) {
    const coverage = value.coverage;
    head(coverage.commitOid, "coverage.commitOid");
    evidence(coverage.producer, "coverage.producer");
    evidence(coverage.evidence, "coverage.evidence");
    const lines = metric(coverage.lines, "coverage.lines", true);
    const branches = metric(coverage.branches, "coverage.branches", true);
    equals(coverage.floorPercent, 98, "coverage.floorPercent");
    equals(coverage.maxDrop, 0, "coverage.maxDrop");
    if (fields(coverage.baseline, ["evidence", "lines", "branches"], "coverage.baseline")) {
      evidence(coverage.baseline.evidence, "coverage.baseline.evidence");
      const baselineLines = metric(coverage.baseline.lines, "coverage.baseline.lines");
      const baselineBranches = metric(coverage.baseline.branches, "coverage.baseline.branches");
      compare(lines, baselineLines, "coverage.lines");
      compare(branches, baselineBranches, "coverage.branches");
    }
    if (fields(coverage.negativeEvidence, ["lineBelowFloor", "branchBelowFloor", "missingFailsClosed", "staleFailsClosed", "evidence"], "coverage.negativeEvidence")) {
      for (const gate of ["lineBelowFloor", "branchBelowFloor", "missingFailsClosed", "staleFailsClosed"])
        equals(coverage.negativeEvidence[gate], true, `coverage.negativeEvidence.${gate}`);
      evidence(coverage.negativeEvidence.evidence, "coverage.negativeEvidence.evidence");
    }
  }
  if (fields(value.review, ["headOid", "reviewedOid", "independent", "reviewerIsAuthor", "reviewerIsBot", "reviewerInPolicy", "reviewerInPolicyReviewers", "reviewerIsPolicyReviewer", "reviewerIsAgent", "reviewerIsImplementationAgent", "reviewer", "author", "policyReviewers", "reviewers", "implementationAgent", "agent", "state", "latestEffectiveApproval", "latestEffectiveApprovalOnHead", "latestEffectiveApprovalMatchesHead", "protectedMerge", "mergeMethod", "mergeCommitOid", "mergeEvidence", "threadsResolved", "noOutstandingChangeRequests", "noBlockingDismissedReview", "noBlockingDismissedReviews", "noPendingReviews", "noBlockingSummary", "reviewsEvidence", "requiredChecksPassed", "checkedCommitOid", "checksCommitOid", "checksHeadOid", "checkedOid", "checksEvidence", "independentApprovalEnforced", "independentApprovalRequired", "approvalEnforced", "approvalRequired", "requiredChecksEnforced", "statusChecksRequired", "writerHasWritePermission", "permittedWriterHasWritePermission", "writerWithoutApprovalBlocked", "permittedWriterWithoutApprovalBlocked", "writerWithFailedChecksBlocked", "permittedWriterWithFailedChecksBlocked", "writerWithMissingChecksBlocked", "permittedWriterWithMissingChecksBlocked", "approvalEnforcementEvidence", "checksEnforcementEvidence", "unauthorizedMergeBlocked", "unauthorizedEvidence", "evidence"], "review")) {
    const review = value.review;
    head(review.headOid, "review.headOid");
    head(review.reviewedOid, "review.reviewedOid");
    equals(review.independent, true, "review.independent");
    equals(review.reviewerIsAuthor, false, "review.reviewerIsAuthor");
    equals(review.reviewerIsBot, false, "review.reviewerIsBot");
    claim(review, ["reviewerInPolicy", "reviewerInPolicyReviewers", "reviewerIsPolicyReviewer"], true, "review");
    claim(review, ["reviewerIsAgent", "reviewerIsImplementationAgent"], false, "review");
    if (Object.hasOwn(review, "reviewer")) login(review.reviewer, "review.reviewer");
    if (Object.hasOwn(review, "author")) login(review.author, "review.author");
    if (sameLogin(review.reviewer, review.author)) add("review.reviewer must differ from the PR author");
    if (isBot(review.reviewer)) add("review.reviewer cannot be a bot");
    if ((Object.hasOwn(review, "policyReviewers") || Object.hasOwn(review, "reviewers")) &&
      (typeof review.reviewer !== "string" || !githubLogin.test(review.reviewer)))
      add("review.reviewer is required when a policy reviewer list is supplied");
    if (Object.hasOwn(review, "policyReviewers")) reviewerList(review.policyReviewers, "review.policyReviewers");
    if (Object.hasOwn(review, "reviewers")) reviewerList(review.reviewers, "review.reviewers");
    if (Object.hasOwn(review, "policyReviewers") && Object.hasOwn(review, "reviewers") &&
      (Array.isArray(review.policyReviewers) && Array.isArray(review.reviewers)) &&
      (review.policyReviewers.length !== review.reviewers.length ||
        !review.policyReviewers.every(reviewer => typeof reviewer === "string" && review.reviewers.some(other => sameLogin(reviewer, other)))))
      add("review.reviewers must match policyReviewers");
    if (typeof review.reviewer === "string" && githubLogin.test(review.reviewer))
      for (const name of ["policyReviewers", "reviewers"])
        if (Array.isArray(review[name]) && review[name].length && review[name].every(reviewer => typeof reviewer === "string" && githubLogin.test(reviewer)) &&
          !review[name].some(reviewer => sameLogin(reviewer, review.reviewer)))
          add(`review.reviewer must be in ${name}`);
    if (Object.hasOwn(review, "implementationAgent")) login(review.implementationAgent, "review.implementationAgent");
    if (Object.hasOwn(review, "agent")) login(review.agent, "review.agent");
    if (Object.hasOwn(review, "implementationAgent") && Object.hasOwn(review, "agent") && !sameLogin(review.implementationAgent, review.agent))
      add("review.agent must match implementationAgent");
    if (["implementationAgent", "agent"].some(name => sameLogin(review.reviewer, review[name])))
      add("review.reviewer must differ from the implementation agent");
    equals(review.state, "APPROVED", "review.state");
    claim(review, ["latestEffectiveApproval", "latestEffectiveApprovalOnHead", "latestEffectiveApprovalMatchesHead"], true, "review");
    equals(review.protectedMerge, true, "review.protectedMerge");
    equals(review.mergeMethod, "squash", "review.mergeMethod");
    if (typeof review.mergeCommitOid !== "string" || !travelCommit.test(review.mergeCommitOid))
      add("review.mergeCommitOid must be a 64-character Travel commit");
    else if (typeof review.headOid === "string" && review.mergeCommitOid.toLowerCase() === review.headOid.toLowerCase())
      add("review.mergeCommitOid must differ from the reviewed head");
    evidence(review.mergeEvidence, "review.mergeEvidence");
    equals(review.threadsResolved, true, "review.threadsResolved");
    equals(review.noOutstandingChangeRequests, true, "review.noOutstandingChangeRequests");
    claim(review, ["noBlockingDismissedReview", "noBlockingDismissedReviews"], true, "review");
    equals(review.noPendingReviews, true, "review.noPendingReviews");
    equals(review.noBlockingSummary, true, "review.noBlockingSummary");
    if (Object.hasOwn(review, "reviewsEvidence")) completeReviewEvidence(review.reviewsEvidence, "review.reviewsEvidence");
    equals(review.requiredChecksPassed, true, "review.requiredChecksPassed");
    const checkedCommit = ["checkedCommitOid", "checksCommitOid", "checksHeadOid", "checkedOid"].filter(name => Object.hasOwn(review, name));
    if (!checkedCommit.length) head(undefined, "review.checkedCommitOid");
    else for (const name of checkedCommit) head(review[name], `review.${name}`);
    evidence(review.checksEvidence, "review.checksEvidence");
    claim(review, ["independentApprovalEnforced", "independentApprovalRequired", "approvalEnforced", "approvalRequired"], true, "review");
    claim(review, ["requiredChecksEnforced", "statusChecksRequired"], true, "review");
    claim(review, ["writerHasWritePermission", "permittedWriterHasWritePermission"], true, "review");
    claim(review, ["writerWithoutApprovalBlocked", "permittedWriterWithoutApprovalBlocked"], true, "review");
    claim(review, ["writerWithFailedChecksBlocked", "permittedWriterWithFailedChecksBlocked"], true, "review");
    claim(review, ["writerWithMissingChecksBlocked", "permittedWriterWithMissingChecksBlocked"], true, "review");
    if (Object.hasOwn(review, "approvalEnforcementEvidence")) evidence(review.approvalEnforcementEvidence, "review.approvalEnforcementEvidence");
    if (Object.hasOwn(review, "checksEnforcementEvidence")) evidence(review.checksEnforcementEvidence, "review.checksEnforcementEvidence");
    equals(review.unauthorizedMergeBlocked, true, "review.unauthorizedMergeBlocked");
    evidence(review.unauthorizedEvidence, "review.unauthorizedEvidence");
    completeReviewEvidence(review.evidence, "review.evidence");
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
      const text = await readEvidence(args[3]);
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
