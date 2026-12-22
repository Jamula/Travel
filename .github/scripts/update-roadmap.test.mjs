import assert from "node:assert/strict";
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
  assert.equal(summary.rows[1].status, "In progress (GitHub)");
  assert.equal(summary.rows[1].closed.length, 1);
  assert.equal(summary.rows[1].linkedIssues.length, 2);
  assert.equal(summary.rows[2].status, "Closed");
  assert.equal(summary.rows[3].status, "Implemented locally; device E2E pending");
  assert.equal(summary.rows[5].status, "Local foundations; live provider gates pending");
  assert.equal(summary.rows[6].status, "Local foundations; notification gate pending");
  assert.equal(summary.unmapped, 1);
  const status = statusBlock(summary);
  assert.match(status, /\[#10\]\(https:\/\/github.com\/Jamula\/Travel\/milestone\/10\)/);
  assert.match(status, /1\/2/);
  assert.doesNotMatch(status, /Unmapped planning|Remaining import|M04 PR/);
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
  assert.match(chart, /after m06 notify/);
});

test("replacement is bounded and duplicate markers fail", () => {
  const document = "before\n<!-- roadmap:gantt:start -->\nold\n<!-- roadmap:gantt:end -->\nafter";
  assert.equal(replaceBlock(document, "gantt", "new"), "before\n<!-- roadmap:gantt:start -->\nnew\n<!-- roadmap:gantt:end -->\nafter");
  assert.throws(() => replaceBlock(document + "\n<!-- roadmap:gantt:end -->", "gantt", "new"), /duplicate/);
  const windows = document.replace(/\n/g, "\r\n");
  assert.equal(replaceBlock(windows, "gantt", "one\ntwo"), "before\r\n<!-- roadmap:gantt:start -->\r\none\r\ntwo\r\n<!-- roadmap:gantt:end -->\r\nafter");
});
