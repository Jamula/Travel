import config from "./playwright.config.js";

const basePort = Number(process.env.TRAVEL_M04_E2E_PORT ?? 5280);
if (!Number.isInteger(basePort) || basePort < 1024 || basePort > 65533) throw new Error("TRAVEL_M04_E2E_PORT must be between 1024 and 65533.");
const api = `http://localhost:${basePort}`;
const web = `http://localhost:${basePort + 1}`;
const gateway = `http://localhost:${basePort + 2}`;
const environment = {
  ...config.webServer[0].env,
  Travel__GatewayUrl: gateway,
  Travel__AllowedOrigins__0: web,
};
const command = (project, port) => `dotnet run --project ${project} --no-build --launch-profile http -- --urls http://localhost:${port}`;
const root = config.webServer[0].cwd;

export default {
  ...config,
  use: { ...config.use, baseURL: web },
  webServer: [
    { command: command("src/Travel.DevGateway", basePort + 2), cwd: root, url: `${gateway}/health`, env: environment, timeout: 60_000 },
    { command: command("src/Travel.Api", basePort), cwd: root, url: `${api}/api/v1/auth/session`, env: environment, timeout: 60_000 },
    { command: command("src/Travel.Web", basePort + 1), cwd: root, url: web, env: environment, timeout: 60_000 },
  ],
};
