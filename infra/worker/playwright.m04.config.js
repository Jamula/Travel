import config from "./playwright.config.js";

const environment = {
  ...config.webServer[0].env,
  Travel__GatewayUrl: "http://localhost:5282",
  Travel__AllowedOrigins__0: "http://localhost:5281",
};
const command = (project, port) => `dotnet run --project ${project} --no-build --launch-profile http -- --urls http://localhost:${port}`;
const root = config.webServer[0].cwd;

export default {
  ...config,
  use: { ...config.use, baseURL: "http://localhost:5281" },
  webServer: [
    { command: command("src/Travel.DevGateway", 5282), cwd: root, url: "http://localhost:5282/health", env: environment, timeout: 60_000 },
    { command: command("src/Travel.Api", 5280), cwd: root, url: "http://localhost:5280/api/v1/auth/session", env: environment, timeout: 60_000 },
    { command: command("src/Travel.Web", 5281), cwd: root, url: "http://localhost:5281", env: environment, timeout: 60_000 },
  ],
};
