import { readdir, readFile } from "node:fs/promises";
import { resolve } from "node:path";

export function unpinnedActions(text) {
  return [...text.matchAll(/^\s*(?:-\s*)?uses:\s*([^\s#]+)/gm)]
    .map(match => match[1])
    .filter(value => !value.startsWith("./") && !/^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+(?:\/[A-Za-z0-9_.-]+)?@(?:[0-9a-f]{40}|[0-9a-f]{64})$/i.test(value));
}

const directory = resolve(".github/workflows");
const files = (await readdir(directory)).filter(name => name.endsWith(".yml") || name.endsWith(".yaml"));
const failures = [];
for (const file of files) {
  const text = await readFile(resolve(directory, file), "utf8");
  for (const action of unpinnedActions(text)) failures.push(`${file}: ${action}`);
}
if (failures.length) {
  console.error(`GitHub Actions must use full commit SHAs:\n${failures.join("\n")}`);
  process.exitCode = 1;
} else {
  console.log(`Verified full commit SHAs in ${files.length} workflow files.`);
}
