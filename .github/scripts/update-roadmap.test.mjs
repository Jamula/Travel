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
  assert.equal(summary.rows[1].status, "In progress (GitHub); Synthetic import and manual readiness; real Singapore import gate");
  assert.equal(summary.rows[1].closed.length, 1);
  assert.equal(summary.rows[1].linkedIssues.length, 2);
  assert.equal(summary.rows[2].status, "Closed");
  assert.equal(summary.rows[3].status, "Local implementation; OIDC and device E2E gates");
  assert.equal(summary.rows[4].status, "Local MCP; ChatGPT integration gate");
  assert.equal(summary.rows[5].status, "Manual-only; live provider access is separately out of scope");
  assert.equal(summary.rows[6].status, "Scheduling/archive foundations; live delivery gate");
  assert.equal(summary.rows[7].status, "Local import/preview/commit foundations; live source/provider gates");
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
  assert.match(chart, /M01 protected release credentials and recovery/);
  assert.match(chart, /M01 ASF, coverage and OTel evidence :done, ops/);
  const openM01 = summarize({
    ...fixture,
    milestones: [{ number: 1, title: "M01: Foundation", state: "open" }],
  });
  assert.match(ganttBlock(openM01), /M01 protected release credentials and recovery :crit, active, m01/);
  assert.match(ganttBlock(openM01), /M01 ASF, coverage and OTel evidence :active, ops/);
  assert.match(chart, /:active, m02/);
  assert.match(chart, /:done, m03/);
  assert.match(chart, /M03 live multi-trip and membership :done, m03, after m01/);
  assert.match(chart, /:active, m04, 2026-12-26/);
  assert.match(chart, /M06 manual-only rewards :active, m06, 2026-12-22/);
  assert.match(chart, /:active, m07, 2026-12-26/);
  assert.match(chart, /:active, m08, 2026-12-26/);
  assert.match(chart, /Public routing and DNS verified :done, dns, 2026-12-22/);
  assert.match(chart, /:milestone, sg, after m01 m02 ops, 0d/);
  assert.match(chart, /:milestone, live, after m01 m04 m05, 0d/);
  assert.match(chart, /:milestone, notify, after m01 m07 m08, 0d/);
  assert.match(chart, /after m01 m03 sg live notify/);
  assert.match(chart, /dates and bar lengths are illustrative/);
});

test("closed M06 is shown as done and no longer depends on M03", () => {
  const summary = summarize({
    ...fixture,
    milestones: [{ number: 6, title: "M06: Integrations and travel rewards", state: "closed" }],
  });
  assert.equal(summary.rows[5].status, "Closed");
  assert.match(ganttBlock(summary), /M06 manual-only rewards :done, m06, 2026-12-22/);
  assert.doesNotMatch(ganttBlock(summary), /m06, after m03/);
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

test("M08 milestone state controls closure without changing the M06 manual fallback", () => {
  const issue = { number: 95, title: "M08: Include import milestone", state: "closed", closed_at: "2026-12-27T10:00:00Z" };
  const milestone = { number: 8, title: "M08: Import existing trips", state: "open", closed_at: null };
  const open = summarize({ ...fixture, milestones: [milestone], issues: [issue] });
  assert.equal(open.rows[7].status, "All linked issues closed; milestone still open");
  assert.equal(open.rows[7].tag, "active");
  assert.equal(open.rows[7].lastClosure, "2026-12-27");
  assert.equal(open.rows[5].status, "Manual-only; live provider access is separately out of scope");
  assert.match(ganttBlock(open), /:active, m08/);

  const closed = summarize({
    ...fixture,
    milestones: [{ ...milestone, state: "closed", closed_at: "2026-12-28T10:00:00Z" }],
    issues: [{ ...issue, state: "open", closed_at: null }],
  });
  assert.equal(closed.rows[7].status, "Closed");
  assert.equal(closed.rows[7].tag, "done");
  assert.equal(closed.rows[7].lastClosure, "2026-12-28");
  assert.deepEqual(closed.rows[7].open.map(item => item.number), [95]);
  assert.match(statusBlock(closed), /\[#95\]\(https:\/\/github.com\/Jamula\/Travel\/issues\/95\)/);
  assert.match(ganttBlock(closed), /:done, m08/);
});

test("M08 issue links are deduplicated and GitHub pull requests are excluded", () => {
  const summary = summarize({
    ...fixture,
    milestones: [{ number: 8, title: "M08: Import existing trips", state: "open" }],
    issues: [
      { number: 95, title: "M08: Private roadmap title", state: "open", labels: ["M08"], milestone: { title: "M08: Import existing trips" } },
      { number: 96, title: "Private pull request title", state: "open", labels: [{ name: "M08" }], pull_request: {} },
    ],
  });
  assert.deepEqual(summary.rows[7].linkedIssues.map(issue => issue.number), [95]);
  assert.equal(summary.unmapped, 0);
  const status = statusBlock(summary);
  assert.equal((status.match(/issues\/95/g) ?? []).length, 1);
  assert.doesNotMatch(status, /issues\/96|Private roadmap title|Private pull request title/);
});

test("README and design generated blocks agree and replacement leaves surrounding content untouched", async () => {
  const paths = ["../../README.md", "../../docs/design.md"].map(path => new URL(path, import.meta.url));
  const documents = await Promise.all(paths.map(path => readFile(path, "utf8")));
  const summary = summarize(fixture);
  const extract = (document, marker) => {
    const start = `<!-- roadmap:${marker}:start -->`;
    const end = `<!-- roadmap:${marker}:end -->`;
    const from = document.indexOf(start);
    const to = document.indexOf(end);
    assert.notEqual(from, -1);
    assert.notEqual(to, -1);
    assert.ok(to > from);
    assert.equal(document.indexOf(start, from + start.length), -1);
    assert.equal(document.indexOf(end, to + end.length), -1);
    return document.slice(from + start.length, to);
  };
  for (const marker of ["status", "gantt"]) {
    assert.equal(extract(documents[0], marker), extract(documents[1], marker));
    assert.match(extract(documents[0], marker), marker === "status" ? /^\| M08 \|/m : /:(active|done), m08/);
    const content = marker === "status" ? statusBlock(summary) : ganttBlock(summary);
    for (const document of documents) {
      const replaced = replaceBlock(document, marker, content);
      const newline = document.includes("\r\n") ? "\r\n" : "\n";
      assert.equal(extract(replaced, marker), newline + content.replace(/\r?\n/g, newline) + newline);
      assert.equal(replaced.replace(extract(replaced, marker), extract(document, marker)), document);
      assert.equal(replaceBlock(replaced, marker, content), replaced);
    }
  }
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
