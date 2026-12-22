import { DurableObject, WorkerEntrypoint } from "cloudflare:workers";
import { canonicalOrigin, ContainerReadiness, feedbackFetch, feedbackHost, gatewayFetch, internalHost, mcpOAuthConfig, mcpOAuthFetch, mcpOAuthHost, publicFetch, registerBindings, telemetryFetch, telemetryHost } from "./core.mjs";

export class DataGateway extends WorkerEntrypoint {
  fetch(request) { return gatewayFetch(request, this.env); }
}

export class TelemetryGateway extends WorkerEntrypoint {
  fetch(request) { return telemetryFetch(request, this.env); }
}

export class FeedbackGateway extends WorkerEntrypoint {
  fetch(request) { return feedbackFetch(request, this.env); }
}

export class McpOAuthGateway extends WorkerEntrypoint {
  fetch(request) { return mcpOAuthFetch(request, this.env); }
}

export class TravelApiContainer extends DurableObject {
  readiness = new ContainerReadiness();

  async fetch(request) {
    const container = this.ctx.container;
    await this.readiness.ensure(container, () => this.start(), async () => {
      try {
        const response = await container.getTcpPort(8080).fetch("http://container/healthz", { signal: AbortSignal.timeout(1000) });
        await response.body?.cancel();
        return response.status === 200;
      } catch { return false; }
    });
    const url = new URL(request.url);
    url.protocol = "http:";
    url.host = "container";
    const forwarded = new Request(url, request);
    forwarded.headers.delete("host");
    return container.getTcpPort(8080).fetch(forwarded);
  }

  async start() {
    const container = this.ctx.container;
    const origin = canonicalOrigin(this.env.PUBLIC_ORIGIN ?? "https://travel.jamula.net");
    await registerBindings(container, this.ctx.exports, this.env.OTEL_ENDPOINT);
    const issuers = mcpOAuthConfig(this.env.MCP_OAUTH_CONFIG);
    const oauth = {};
    if (issuers.length) {
      oauth.Travel__McpPublicOrigin = origin;
      oauth.Travel__McpOAuthGatewayUrl = `http://${mcpOAuthHost}`;
      oauth.Travel__McpOAuthScopes__0 = "travel:read";
      oauth.Travel__McpOAuthScopes__1 = "travel:write";
      if (this.env.MCP_OAUTH_AUDIENCE) oauth.Travel__McpOAuthAudience = this.env.MCP_OAUTH_AUDIENCE;
      for (const [index, item] of issuers.entries()) {
        oauth[`Travel__McpAuthorizationServers__${index}`] = item.issuer;
        if (this.env.MCP_OAUTH_AUDIENCE) {
          oauth[`Travel__McpOAuthIssuers__${index}__Issuer`] = item.issuer;
          if (item.jwksUri) oauth[`Travel__McpOAuthIssuers__${index}__JwksUri`] = item.jwksUri;
          if (item.tokenAudience) oauth[`Travel__McpOAuthIssuers__${index}__TokenAudience`] = item.tokenAudience;
          if (item.algorithms) for (const [position, algorithm] of item.algorithms.entries())
            oauth[`Travel__McpOAuthIssuers__${index}__Algorithms__${position}`] = algorithm;
        }
      }
      if (!this.env.MCP_OAUTH_AUDIENCE) delete oauth.Travel__McpOAuthGatewayUrl;
    }
    container.start({ image: container.images.base, instance: "lite", enableInternet: false, env: {
      ASPNETCORE_URLS: "http://0.0.0.0:8080",
      Travel__DataProvider: "worker",
      Travel__GatewayUrl: `http://${internalHost}`,
      Travel__BootstrapSecret: this.env.BOOTSTRAP_SECRET ?? "",
      Travel__AllowedOrigins__0: origin,
      Travel__FeedbackOrigin: origin,
      ...(this.env.FEEDBACK_TURNSTILE_SITE_KEY ? { Travel__FeedbackTurnstileSiteKey: this.env.FEEDBACK_TURNSTILE_SITE_KEY } : {}),
      Travel__FeedbackGatewayUrl: `http://${feedbackHost}`,
      Travel__FeedbackConfigured: Boolean(this.env.FEEDBACK_TURNSTILE_SECRET && this.env.GITHUB_FEEDBACK_TOKEN) ? "true" : "false",
      Travel__FeedbackGitHubConfigured: Boolean(this.env.GITHUB_FEEDBACK_TOKEN) ? "true" : "false",
      ...(this.env.OTEL_ENDPOINT ? { Travel__OtelEndpoint: `http://${telemetryHost}` } : {}),
      ...oauth
    } });
  }
}

export default {
  fetch(request, env, ctx) { return publicFetch(request, env, ctx); }
};
