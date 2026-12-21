# Checkpoint tooling

Use available repository-native tools first. Commands below are examples, not a mandate to run every command on every checkpoint.

## Git and GitHub

```powershell
git status --short --branch
git log -10 --oneline --decorate
gh issue list --state all --limit 100 --json number,title,state,milestone,labels,assignees,url
gh api "repos/OWNER/REPO/milestones?state=all&per_page=100" --paginate
gh pr list --state all --limit 50 --json number,title,state,headRefName,baseRefName,url
gh run list --limit 20
gh run view RUN_ID --log-failed
```

- Paginate beyond 100 results. Do not assume an empty first page means no work if pagination or access failed.
- GitHub's issues API can include PRs; exclude `pull_request` when counting issues.
- Use `gh issue view NUMBER`, `gh issue edit NUMBER`, and `gh issue create` only when appropriate. Search for existing issues before creating duplicates.
- Milestone creation/update may require `gh api`; verify current repository permissions and preserve existing milestone descriptions and due dates unless evidence supports changes.
- Do not use GitHub writes to bypass an explicit dry-run instruction or to close/reopen items without authorization.

## Dependency, security, and quality checks

Choose commands matching the repository; do not install tools merely to inspect a project.

| Ecosystem | Read-only checks | Notes |
| --- | --- | --- |
| .NET | `dotnet list SOLUTION.sln package --outdated --include-transitive`; `dotnet list SOLUTION.sln package --vulnerable --include-transitive` | Use project paths if no solution exists. Record package, current/target version, severity and advisory. |
| Node | `npm audit --json`; `npm outdated --json` | Use the repository's package manager and lockfile. Do not run `npm audit fix --force` blindly. |
| CI | `gh run list`; `gh run view RUN_ID --log-failed` | Reproduce the exact failing command locally when possible. |
| GitHub security | Dependabot, code scanning and secret scanning APIs or UI | Report unavailable access explicitly; never copy secret values into issues or logs. |

For this repository's Travel context, preserve .NET, Aspire for local orchestration, OpenTelemetry, Cloudflare Workers/D1/R2, and synthetic fixtures. Do not claim live Cloudflare, provider, or family-data validation without credentials and explicit access.

## Copilot instructions

- Repository: `.github/copilot-instructions.md`, `.github/instructions/**/*.instructions.md`, `AGENTS.md`, `CLAUDE.md`, `GEMINI.md`.
- Organization: GitHub-hosted organization custom instructions are not available in local client sessions. Use an explicitly supplied policy/export or an accessible organization policy repository; otherwise mark unavailable.
- Do not assume `OWNER/.github` is the source of organization custom instructions. It may be a community-health repository, not the organization settings.
- Official guidance: [Custom instructions for GitHub Copilot](https://docs.github.com/en/copilot/concepts/prompting-and-context/custom-instructions) and [repository custom instructions](https://docs.github.com/en/copilot/how-tos/copilot-on-github/customize-copilot/add-custom-instructions/add-repository-instructions).

## Microsoft documentation fallback

When a checkpoint needs Microsoft/.NET/Aspire guidance, use official documentation rather than guessing current APIs.

| MCP tool | CLI alternative |
| --- | --- |
| `microsoft_docs_search(query: "...")` | `mslearn search "..."` |
| `microsoft_code_sample_search(query: "...", language: "...")` | `mslearn code-search "..." --language ...` |
| `microsoft_docs_fetch(url: "...")` | `mslearn fetch "..."` |

Run directly with `npx @microsoft/learn-cli <command>` or install globally with `npm install -g @microsoft/learn-cli`.
