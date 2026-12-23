import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { ganttBlock, replaceBlock, statusBlock, summarize } from "./update-roadmap.mjs";

const fixture = {
  repository: "Jamula/Travel",
  now: "2026-12-21T19:07:16Z",
  milestones: [
    { number: 10, title: "M01: Bootstrap", state: "closed", closed_at: "2026-12-20T12:00:00Z" },
    { number: 20, title: "M02: Singapore", state: "open", closed_at: null },
  ],
  issues: [
    { number: 2, title: "Unmapped planning", state: "open", labels: [] },
    { number: 3, title: "M01 auth", state: "closed", closed_at: "2026-12-19T12:00:00Z", labels: [] },
    { number: 4, title: "Import work", state: "closed", closed_at: "2026-12-21T10:00:00Z", labels: [{ name: "M02" }] },
    { number: 5, title: "Remaining import", state: "open", labels: [], milestone: { title: "M02: Singapore" } },
    { number: 6, title: "M03 dashboard", state: "closed", closed_at: "2026-12-21T11:00:00Z", labels: [] },
    { number: 7, title: "M04 PR", state: "closed", closed_at: "2026-12-21T11:00:00Z", labels: [], pull_request: {} },
  ],
};

test("maps milestone and issue identifiers without exposing issue titles", () => {
  const summary = summarize(fixture);
  assert.equal(summary.rows[0].status, "Closed");
  assert.equal(summary.rows[0].lastClosure, "2026-12-20");
  assert.equal(summary.rows[1].status, "In progress (GitHub); Synthetic implementation; real Singapore import gate");
  assert.equal(summary.rows[1].closed.length, 1);
  assert.equal(summary.rows[1].linkedIssues.length, 2);
  assert.equal(summary.rows[2].status, "Closed");
  assert.equal(summary.rows[3].status, "Local implementation; OIDC and device E2E gates");
  assert.equal(summary.rows[4].status, "Local MCP; ChatGPT integration gate");
  assert.equal(summary.rows[5].status, "Manual-only; live provider access is separately out of scope");
  assert.equal(summary.rows[6].status, "Local foundations; notification delivery gate");
  assert.equal(summary.rows[7].status, "Planned; calendar/PDF import and optional TripIt API qualification");
  assert.equal(summary.unmapped, 1);
  const status = statusBlock(summary);
  assert.match(status, /\[#10\]\(https:\/\/github.com\/Jamula\/Travel\/milestone\/10\)/);
  assert.match(status, /\(closed\)/);
  assert.match(status, /\(open\)/);
  assert.match(status, /1\/2/);
  assert.match(status, /\[#5\]\(https:\/\/github.com\/Jamula\/Travel\/issues\/5\)/);
  assert.match(status, /\[#2\]\(https:\/\/github.com\/Jamula\/Travel\/issues\/2\)/);
  assert.doesNotMatch(status, /Unmapped planning|Remaining import|M04 PR/);
});

test("open issue links are numeric, exclude closed issues and never expose issue titles", () => {
  const summary = summarize({
    ...fixture,
    issues: [
      { number: 12, title: "M01 private title", state: "open" },
      { number: 3, title: "M01 another title", state: "open" },
      { number: 4, title: "M01 closed title", state: "closed" },
    ],
  });
  const status = statusBlock(summary);
  assert.match(status, /\[#3\]\(https:\/\/github.com\/Jamula\/Travel\/issues\/3\), \[#12\]\(https:\/\/github.com\/Jamula\/Travel\/issues\/12\)/);
  assert.doesNotMatch(status, /issues\/4|private title|another title|closed title/);
});

test("all linked issues closed does not imply an open milestone is closed", () => {
  const summary = summarize({
    ...fixture,
    issues: [{ number: 8, title: "M02 done", state: "closed" }],
  });
  assert.equal(summary.rows[1].status, "All linked issues closed; milestone still open");
  assert.equal(summary.rows[1].tag, "active");
});

test("Gantt distinguishes completed and active work and preserves external gates", () => {
  const chart = ganttBlock(summarize(fixture));
  assert.match(chart, /:crit, done, m01/);
  assert.match(chart, /M01 \.NET, invite auth A, OTel and Azure hosting/);
  assert.match(chart, /:active, m02/);
  assert.match(chart, /:done, m03/);
  assert.match(chart, /:active, m04, after m03/);
  assert.match(chart, /:active, m06, after m03/);
  assert.match(chart, /:active, m07, after m03/);
  assert.match(chart, /:active, m08, after m01/);
  assert.match(chart, /after m06 notify m08/);
});

test("M08 is mapped by its native milestone, title or label and exposes only numeric links", () => {
  const summary = summarize({
    ...fixture,
    milestones: [{ number: 8, title: "M08: Import existing trips", state: "open" }],
    issues: [
      { number: 80, title: "Private PDF title", state: "open", milestone: { title: "M08: Import existing trips" } },
      { number: 81, title: "M08 private preview title", state: "open" },
      { number: 82, title: "Private iCalendar title", state: "closed", labels: [{ name: "M08" }] },
      { number: 83, title: "M99 unrelated future milestone", state: "open" },
    ],
  });
  assert.deepEqual(summary.rows[7].linkedIssues.map(issue => issue.number), [80, 81, 82]);
  assert.equal(summary.rows[7].closed.length, 1);
  assert.equal(summary.unmapped, 1);
  const status = statusBlock(summary);
  assert.match(status, /1 issue\(s\) are not mapped to M01-M08/);
  assert.match(status, /\[#8\]\(https:\/\/github.com\/Jamula\/Travel\/milestone\/8\)/);
  assert.match(status, /\[#80\].* \[#81\]/);
  assert.doesNotMatch(status, /Private PDF title|private preview title|Private iCalendar title|issues\/82/);
});

test("replacement is bounded and duplicate markers fail", () => {
  const document = "before\n<!-- roadmap:gantt:start -->\nold\n<!-- roadmap:gantt:end -->\nafter";
  assert.equal(replaceBlock(document, "gantt", "new"), "before\n<!-- roadmap:gantt:start -->\nnew\n<!-- roadmap:gantt:end -->\nafter");
  assert.throws(() => replaceBlock(document + "\n<!-- roadmap:gantt:end -->", "gantt", "new"), /duplicate/);
  const windows = document.replace(/\n/g, "\r\n");
  assert.equal(replaceBlock(windows, "gantt", "one\ntwo"), "before\r\n<!-- roadmap:gantt:start -->\r\none\r\ntwo\r\n<!-- roadmap:gantt:end -->\r\nafter");
});

test("roadmap publishing uses a protected pull request and explicitly dispatches checks", async () => {
  const workflow = await readFile(new URL("../workflows/roadmap.yml", import.meta.url), "utf8");
  assert.match(workflow, /pull-requests: write/);
  assert.match(workflow, /actions: write/);
  assert.match(workflow, /git push "--force-with-lease=refs\/heads\/\$branch:\$remote"/);
  assert.match(workflow, /roadmap_pr_number\(\)/);
  assert.match(workflow, /--json number,headRepository/);
  assert.match(workflow, /headRepository\.nameWithOwner \/\/ "" \| ascii_downcase/);
  assert.match(workflow, /env\.GITHUB_REPOSITORY \| ascii_downcase/);
  assert.equal((workflow.match(/number=\$\(roadmap_pr_number\)/g) ?? []).length, 2);
  assert.match(workflow, /gh pr create --repo/);
  assert.match(workflow, /gh workflow run ci\.yml/);
  assert.match(workflow, /gh workflow run release-gates\.yml/);
  assert.match(workflow, /gh pr merge "\$number" --repo "\$GITHUB_REPOSITORY" --auto --squash/);
  assert.doesNotMatch(workflow, /git push origin "HEAD:\$DEFAULT_BRANCH"/);
});
