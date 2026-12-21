---
name: checkpoint
description: "Run a project checkpoint: review remaining work and progress, reassess priorities, update documentation and GitHub issues/milestones, triage package/security/quality findings and failing CI, review applicable Copilot instructions, and capture a deep retrospective. Use for checkpoint, project health review, roadmap reconciliation, CI triage, or retrospective requests."
---

# Checkpoint

Use this skill when the user asks for a checkpoint, progress reassessment, roadmap reconciliation, CI triage, or a retrospective. It is a repository-scoped workflow; it does not silently change organization-wide settings or assume that a GitHub-hosted organization policy is visible locally.

## Guardrails

- Start read-only. Preserve unrelated working-tree changes and do not overwrite concurrent agent work.
- Treat repository and organization instructions as applicable constraints, not as permission to modify them. Follow higher-priority instructions and surface conflicts.
- Distinguish **planned**, **implemented locally**, **verified**, **blocked**, and **closed**. Never infer completion from a commit, an agent report, or a passing test alone.
- Do not invent GitHub issue IDs, milestone objects, dates, owners, CI results, or live deployment evidence. A roadmap label is not a GitHub milestone until verified.
- Do not expose secrets, PII, booking references, private trip data, or raw sensitive logs in reports, issues, commits, or docs. Redact evidence and use synthetic fixtures.
- A normal checkpoint may update docs and GitHub tracking when the user asks for it. Do not close issues/milestones, merge PRs, push, commit, delete, or change organization settings without explicit authorization or a clear repository policy. Ask before destructive or ambiguous actions.
- If the user says **dry run**, **review only**, or **no writes**, produce the report and proposed changes without mutating files or GitHub state.

## Workflow

### 1. Establish scope and instructions

1. Identify the repository, branch, base, working-tree state, latest commits, and any active agents or unrelated changes.
2. Read applicable `AGENTS.md`, `CLAUDE.md`, `GEMINI.md`, `.github/copilot-instructions.md`, and `.github/instructions/**/*.instructions.md`; use the nearest path-specific instructions when supported.
3. Review organization custom instructions when the environment exposes them. GitHub documents that organization instructions are supported in GitHub-hosted sessions and Copilot code review, not local client sessions. If unavailable locally, check an explicitly provided/exported policy or an accessible organization policy repository; otherwise report that it was not reviewed. Do not assume `OWNER/.github` contains organization settings.
4. Reconcile conflicts between repository and organization guidance using the active client's precedence rules. Do not edit organization-wide instructions unless the user explicitly requests that separate scope.
5. Record the checkpoint date, scope, available evidence, and missing access. If the user supplied a focus (for example, CI only), do not silently broaden it.

### 2. Snapshot remaining work and evidence

1. Review README, architecture/design documents, test plans, roadmap/Gantt, manifests, lockfiles, workflows, and recent commits/PRs.
2. Read all GitHub issues and milestones in all states, with pagination. Distinguish issues from PRs returned by the issues API. Capture IDs, titles, labels, assignees, state, milestone, due dates, dependencies, and closure evidence.
3. Inspect open PRs and latest CI runs, including failed jobs/logs. Link failures to the relevant issue or milestone when possible.
4. For each remaining item, capture its evidence: source path/commit/PR/test result, owner if known, dependency, blocker, and next measurable action. Do not treat a stale checklist as current evidence.
5. Reassess priorities and critical path. Recommend scope changes, resequencing, deferrals, or new work only when supported by evidence; identify assumptions and confidence.

### 3. Review package, security, and quality risks

1. Inspect dependency manifests and lockfiles; use repository-native commands for outdated/vulnerable packages. Do not run blind auto-fixes or major upgrades.
2. Review available Dependabot, code-scanning, and secret-scanning findings. If access is unavailable, state that gap; never claim a clean scan.
3. Run the smallest relevant lint/build/test commands, then expand only when a failure or changed dependency requires it. For CI, reproduce the exact failed command before changing code.
4. Classify findings as **critical/high/medium/low**, with evidence, affected scope, remediation, and verification. Deduplicate against existing issues before creating a new one.
5. Create GitHub issues for actionable findings when authorized: include impact, evidence, reproduction, proposed fix, binary acceptance criteria, owner when known, and relevant labels/milestone. Use a non-closing reference when a finding is related but not resolved by an existing issue.
6. Fix failing CI when requested or when the checkpoint is authorized to act. Prefer the narrowest fix, rerun the exact failing command, and report external blockers without claiming completion.

### 4. Synchronize documentation and GitHub tracking

1. Update relevant README, architecture, design, test cases, roadmap/Gantt, and checkpoint notes. Preserve templates and unrelated content.
2. Keep roadmap labels and GitHub objects distinct. If a repository has automation for roadmap status, use it rather than manually duplicating generated sections.
3. Update issue bodies/comments, labels, assignees, milestone assignments, and milestone descriptions/dates only when evidence supports the change. Preserve existing issue content and avoid overwriting concurrent edits.
4. Close or reopen items only when the user explicitly authorizes it or repository policy clearly permits it and acceptance evidence is conclusive. Otherwise recommend the transition.
5. If no GitHub milestone exists for a roadmap phase, record that fact and propose creation instead of inventing a milestone link. Create only when authorized.

### 5. Run a deep retrospective

1. Compare planned versus actual outcomes; identify what worked, what failed, and what was unverified.
2. Trace material failures to root causes and distinguish symptoms from causes. Include process, tooling, ownership, dependency, and instruction gaps.
3. Capture concrete learnings and improvements with an owner, deadline, and observable success signal. Prefer a follow-up issue for actionable work.
4. Record decisions and assumptions that changed, plus what would invalidate them. Do not treat an estimate as a commitment without measured throughput.
5. Preserve a short, dated checkpoint report when the user requests persistence or the repository has an established checkpoint location. Use [the report template](references/report-template.md).

## Output

Return a concise checkpoint report with:

- Scope, date, branch, and evidence/access limitations.
- Remaining work and progress by milestone/issue, including blockers and dependencies.
- Recommended priority or scope changes and the rationale.
- Docs, milestones, and issues updated or proposed, with links.
- Package/security/quality findings and CI fixes/results.
- Copilot instruction review outcome, including unavailable organization policy.
- Retrospective learnings and concrete next actions with owners/deadlines.

Use [tooling and commands](references/tooling.md) for GitHub, CI, dependency, and Microsoft documentation lookups. Do not claim a command ran or a GitHub write succeeded unless verified.
