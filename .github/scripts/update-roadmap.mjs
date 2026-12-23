import { readFile, writeFile } from "node:fs/promises";
import { pathToFileURL } from "node:url";

export const roadmap = [
  ["M01", "Bootstrap, Azure release and auth", "Azure release, DNS, ASF onboarding and recovery gates", "active"],
  ["M02", "Singapore and first-trip migration", "Synthetic implementation; real Singapore import gate", "active"],
  ["M03", "Multi-trip, templates and membership", "Local implementation; production verification gate", "active"],
  ["M04", "PWA, collaboration and OIDC identity", "Local implementation; OIDC and device E2E gates", "active"],
  ["M05", "MCP and ChatGPT integration", "Local MCP; ChatGPT integration gate", "active"],
  ["M06", "Integrations and travel rewards", "Manual-only; live provider access is separately out of scope", "active"],
  ["M07", "Reminders, freshness and archive", "Local foundations; notification delivery gate", "active"],
  ["M08", "Import existing trips from TripIt and documents", "Planned; calendar/PDF import and optional TripIt API qualification", "active"],
];

const markers = {
  status: ["<!-- roadmap:status:start -->", "<!-- roadmap:status:end -->"],
  gantt: ["<!-- roadmap:gantt:start -->", "<!-- roadmap:gantt:end -->"],
};

const milestoneRange = `${roadmap[0][0]}-${roadmap.at(-1)[0]}`;

function ids(text) {
  return new Set((String(text ?? "").match(/\bM\d{2}\b/gi) ?? []).map(id => id.toUpperCase()));
}

function date(value) {
  if (!value) return null;
  const parsed = new Date(value);
  if (Number.isNaN(parsed.getTime())) throw new Error(`Invalid GitHub date: ${value}`);
  return parsed.toISOString().slice(0, 10);
}

function issueIds(issue) {
  const found = new Set([
    ...ids(issue.title),
    ...ids(issue.milestone?.title),
    ...(issue.labels ?? []).flatMap(label => [...ids(typeof label === "string" ? label : label.name)]),
  ]);
  return found;
}

export function summarize({ issues = [], milestones = [], repository = "Jamula/Travel", now = new Date().toISOString() }) {
  if (!/^[\w.-]+\/[\w.-]+$/.test(repository)) throw new Error("Invalid GitHub repository");
  const refresh = new Date(now);
  if (Number.isNaN(refresh.getTime())) throw new Error("Invalid refresh date");
  const actualIssues = issues.filter(issue => !issue.pull_request);
  const mapped = new Set();
  const rows = roadmap.map(([id, title, manual, manualTag]) => {
    const linkedMilestones = milestones.filter(milestone => ids(milestone.title).has(id));
    const linkedIssues = actualIssues.filter(issue => issueIds(issue).has(id));
    linkedIssues.forEach(issue => mapped.add(issue.number));
    const closed = linkedIssues.filter(issue => issue.state === "closed");
    const open = linkedIssues.filter(issue => issue.state !== "closed");
    const milestoneClosed = linkedMilestones.length > 0 && linkedMilestones.every(milestone => milestone.state === "closed");
    const issuesClosed = linkedIssues.length > 0 && closed.length === linkedIssues.length;
    const closedDates = [
      ...linkedMilestones.filter(milestone => milestone.state === "closed").map(milestone => date(milestone.closed_at)),
      ...closed.map(issue => date(issue.closed_at)),
    ].filter(Boolean).sort();
    let status = manual;
    let tag = manualTag;
    if (milestoneClosed || (linkedMilestones.length === 0 && issuesClosed)) {
      status = "Closed";
      tag = "done";
    } else if (issuesClosed) {
      status = "All linked issues closed; milestone still open";
      tag = "active";
    } else if (closed.length > 0) {
      status = `In progress (GitHub); ${manual}`;
      tag = "active";
    } else if (linkedMilestones.length > 0 || linkedIssues.length > 0) {
      status = manualTag ? manual : "Linked / planned";
    }
    return {
      id, title, status, tag, linkedMilestones, linkedIssues, closed, open,
      lastClosure: closedDates.at(-1) ?? null,
    };
  });
  const unmappedIssues = actualIssues.filter(issue => !mapped.has(issue.number));
  return { rows, unmapped: unmappedIssues.length, unmappedIssues, repository, refreshed: refresh.toISOString().slice(0, 16).replace("T", " ") + " UTC" };
}

export function statusBlock(summary) {
  const issueLinks = issues => [...issues].sort((a, b) => a.number - b.number)
    .map(issue => `[#${issue.number}](https://github.com/${summary.repository}/issues/${issue.number})`).join(", ") || "—";
  const lines = [
    `Last GitHub refresh: **${summary.refreshed}**. ${summary.unmapped} issue(s) are not mapped to ${milestoneRange}${summary.unmappedIssues?.length ? `: ${issueLinks(summary.unmappedIssues)}` : ""}.`,
    "",
    "| Milestone | GitHub milestone | Issues closed | Open issues | Status | Last closure (UTC) |",
    "| --- | --- | --- | --- | --- | --- |",
  ];
  for (const row of summary.rows) {
    const milestone = row.linkedMilestones.length
      ? row.linkedMilestones.map(item => `[#${item.number}](https://github.com/${summary.repository}/milestone/${item.number}) (${item.state})`).join(", ")
      : "Not linked";
    const count = row.linkedIssues.length ? `${row.closed.length}/${row.linkedIssues.length}` : "—";
    lines.push(`| ${row.id} | ${milestone} | ${count} | ${issueLinks(row.open)} | ${row.status} | ${row.lastClosure ?? "—"} |`);
  }
  return lines.join("\n");
}

export function ganttBlock(summary) {
  const tag = id => {
    const value = summary.rows.find(row => row.id === id)?.tag;
    return value ? `${value}, ` : "";
  };
  return [
    "```mermaid",
    "gantt",
    "    title Travel: autonomous-agent plan (illustrative kickoff)",
    "    dateFormat YYYY-MM-DD",
    "    axisFormat %d %b",
    "    section Foundation",
    `    M01 .NET, invite auth A, OTel and Azure hosting :crit, ${tag("M01")}m01, 2026-12-21, 14d`,
    "    section Domain",
    `    M02 Singapore synthetic import and auth :${tag("M02")}m02, after m01, 10d`,
    `    M03 Multi-trip and membership :${tag("M03")}m03, after m01, 10d`,
    "    section Parallel features",
    `    M04 PWA, collaboration and OIDC :${tag("M04")}m04, after m03, 14d`,
    `    M05 MCP and ChatGPT :${tag("M05")}m05, after m03, 10d`,
    `    M06 Five fixture-tested adapters in parallel :${tag("M06")}m06, after m03, 21d`,
    `    M07 Reminders and archive :${tag("M07")}m07, after m03, 14d`,
    `    M08 TripIt calendar and PDF import :${tag("M08")}m08, after m01, 14d`,
    "    section External gates",
    "    Singapore real-data approval and import :sg, after m02, 7d",
    "    Travel notification delivery and live gate :notify, after m07, 7d",
    "    section Release",
    "    End-to-end integration, QA and release :crit, qa, after m06 notify m08, 10d",
    "```",
  ].join("\n");
}

export function replaceBlock(document, marker, content) {
  const [start, end] = markers[marker];
  const from = document.indexOf(start);
  const to = document.indexOf(end);
  if (from < 0 || to < from || document.indexOf(start, from + start.length) >= 0 || document.indexOf(end, to + end.length) >= 0) {
    throw new Error(`Missing or duplicate roadmap markers: ${marker}`);
  }
  const newline = document.includes("\r\n") ? "\r\n" : "\n";
  const normalized = content.replace(/\r?\n/g, newline);
  return document.slice(0, from + start.length) + newline + normalized + newline + document.slice(to);
}

export async function refreshFiles({ root = process.cwd(), summary }) {
  for (const file of ["README.md", "docs/design.md"]) {
    const path = `${root}/${file}`;
    let document = await readFile(path, "utf8");
    document = replaceBlock(document, "status", statusBlock(summary));
    document = replaceBlock(document, "gantt", ganttBlock(summary));
    await writeFile(path, document, "utf8");
  }
}

async function list(path, token) {
  const values = [];
  for (let page = 1; ; page++) {
    const response = await fetch(`https://api.github.com/repos/${path}?state=all&per_page=100&page=${page}`, {
      headers: {
        Accept: "application/vnd.github+json",
        "X-GitHub-Api-Version": "2022-11-28",
        "User-Agent": "Travel-roadmap",
        ...(token ? { Authorization: `Bearer ${token}` } : {}),
      },
    });
    if (!response.ok) throw new Error(`GitHub API ${response.status} for ${path}`);
    const batch = await response.json();
    if (!Array.isArray(batch)) throw new Error(`Unexpected GitHub response for ${path}`);
    values.push(...batch);
    if (batch.length < 100) return values;
  }
}

async function main() {
  const args = process.argv.slice(2);
  const option = name => {
    const index = args.indexOf(name);
    return index < 0 ? null : args[index + 1];
  };
  let data;
  if (option("--fixture")) {
    data = JSON.parse(await readFile(option("--fixture"), "utf8"));
  } else {
    const repository = process.env.GITHUB_REPOSITORY ?? "Jamula/Travel";
    const token = process.env.GITHUB_TOKEN ?? process.env.GH_TOKEN;
    const [issues, milestones] = await Promise.all([
      list(`${repository}/issues`, token),
      list(`${repository}/milestones`, token),
    ]);
    data = { repository, issues, milestones };
  }
  if (option("--now")) data.now = option("--now");
  const summary = summarize(data);
  if (args.includes("--check")) {
    for (const file of ["README.md", "docs/design.md"]) {
      let document = await readFile(file, "utf8");
      document = replaceBlock(document, "status", statusBlock(summary));
      document = replaceBlock(document, "gantt", ganttBlock(summary));
      if (document !== await readFile(file, "utf8")) throw new Error(`Roadmap is out of date: ${file}`);
    }
    return;
  }
  await refreshFiles({ summary });
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
  main().catch(error => {
    console.error(error.message);
    process.exitCode = 1;
  });
}
