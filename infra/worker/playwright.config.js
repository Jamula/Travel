import { defineConfig } from "@playwright/test";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { existsSync } from "node:fs";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("../../", import.meta.url));
const data = join(tmpdir(), `travel-e2e-${process.pid}`);
const executable = process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE;
const environment = {
  ASPNETCORE_ENVIRONMENT: "Development",
  Travel__DataProvider: "worker",
  Travel__GatewayUrl: "http://localhost:6182",
  Travel__AllowedOrigins__0: "http://localhost:6181",
  Travel__BootstrapSecret: "synthetic-playwright-bootstrap-key-0001",
  TRAVEL_DEV_DATA: data,
};
const command = (project, port) => `dotnet run --project ${project} --no-build --launch-profile http -- --urls http://localhost:${port}`;

export default defineConfig({
  testDir: "./e2e",
  timeout: 60_000,
  expect: { timeout: 15_000 },
  fullyParallel: false,
  workers: 1,
  use: {
    baseURL: "http://localhost:6181",
    headless: true,
    serviceWorkers: "block",
    launchOptions: executable && existsSync(executable) ? { executablePath: executable } : {},
    trace: "retain-on-failure",
  },
  webServer: [
    { command: command("src/Travel.DevGateway", 6182), cwd: root, url: "http://localhost:6182/health", env: environment, timeout: 60_000 },
    { command: command("src/Travel.Api", 6180), cwd: root, url: "http://localhost:6180/api/v1/auth/session", env: environment, timeout: 60_000 },
    { command: command("src/Travel.Web", 6181), cwd: root, url: "http://localhost:6181", env: environment, timeout: 60_000 },
  ],
});
