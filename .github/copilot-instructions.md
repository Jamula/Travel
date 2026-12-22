# Copilot instructions for Jamula Travel

## Project boundaries

- Travel is standalone. It owns its application, trip data, access model, notifications, Azure resources and release workflows. Do not introduce a dependency on another Jamula project for runtime behavior.
- Prefer .NET and the existing Aspire/Cosmos development path. Preserve the repository's privacy boundaries: synthetic fixtures in Git and tests; no real trip records, booking references, passenger data, passport details, tokens or recovery material in code, logs, PRs or chat.
- OpenTelemetry is required for measurements. Emit only allowlisted operation, outcome and coarse timing data; never log private trip data or credentials.

## Finish the work, not just a local change

- Do not stop after a local implementation, a passing targeted test, spawning agents, or a status report when authorized work remains. Continue through integration, publication and verification.
- For publishable implementation or documentation work, commit and push the scoped change and open or update a PR by default. Do not wait for a separate reminder to create the PR. If the current branch already has a PR, update that PR. Respect an explicit owner instruction for no writes, no commit, no push or no PR.
- Keep work scoped and preserve unrelated changes. Use isolated worktrees for independent agents; the coordinator owns integration, conflict resolution and publication.
- Rebase onto the latest `main` when requested or when the branch is behind. Use an exact `--force-with-lease` only when rebasing an owned branch that has already been published and the owner has authorized publication/rebasing; never discard another person's work.
- Do not merge without explicit owner authorization or a clear repository policy. If merge is authorized, do not claim it is ready while required checks, review threads, conflicts or protected approvals remain.

## PR and review follow-through

- Verify that a PR actually exists and points to the intended base and head. Include the PR link in the handoff; do not report a local-only change as published.
- Read the current PR participants and unresolved review threads before acting on feedback. Fix concrete in-scope defects, rerun the exact failing check, push the fix and reply/resolve the handled thread. Do not leave a known blocker unanswered.
- After a rebase or implementation change, refresh the PR assessment to the full actual head SHA and rerun relevant checks. Do not treat an older green run as evidence for a new head.
- A PR is not complete because its code compiles. Verify mergeability, required checks, unresolved reviews and the exact revision. If a protected approval is required, request that exact human action; never bypass it.

## Milestones and evidence

- GitHub milestones and issues are the source of truth. Keep them mapped, and keep the README's generated status current. Do not invent milestone IDs, issue states, owners, dates or live evidence.
- Distinguish **planned**, **implemented locally**, **published in a PR**, **merged**, **live-verified**, **owner-blocked** and **closed**. A local test, merged PR or liveness endpoint alone does not prove an authenticated milestone.
- Do not close an issue or milestone without explicit owner authorization or a clear repository policy and conclusive acceptance evidence. Record remaining gates instead of silently narrowing scope.
- For Azure, distinguish public DNS/routing from authenticated Cosmos, OTel, recovery and release-account verification. Global owner bootstrap and one-time recovery tokens belong to the operator; never bootstrap a real owner automatically or expose recovery material.

## Agent coordination and human blockers

- When work is independent, spawn bounded parallel agents with explicit scopes, isolated worktrees and a coordinator. Do not duplicate another agent's lane; integrate overlapping changes and preserve uncommitted work.
- Continue every feasible task while a dependency, CI run, external provider or owner action is pending. Do not stop merely because an agent is idle, a review is pending or a child reports local completion.
- If a real human gate remains, ask once for the exact action, owner or decision; do not request secrets in chat. Continue independent work and state the blocker plainly. Do not claim completion or silently wait for the user to ask why work stopped.
- At handoff, state what is published, what is verified, what remains, and the next measurable action. If the task is still active, keep coordination running instead of ending with an empty or routine status reply.

## Retrospective: 2026-12-22

Reviewed 22 available local Travel sessions, including archived milestone lanes and the parent coordination session. The owner repeatedly asked to **rebase to `main`**, **address review comments**, **fix failing checks**, **keep making progress**, **not stop before milestone goals are met**, and **actually create the PR**. The same feedback recurred across the parent and milestone sessions; it is a standing workflow requirement, not a one-off preference.

The recurring failure was stopping at local implementation, agent launch, or a blocked PR instead of following through to publication and verification. The corrective behavior is explicit above: publish the work, resolve reviews, rebase, rerun checks, keep agents moving, and report only genuine human gates. Public PRs such as #11, #25, #26, #27, #28, #29, #32 and #34 provide repository evidence for this pattern; do not infer milestone closure from those PRs alone.
