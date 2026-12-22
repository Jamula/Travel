import { DurableObject, WorkerEntrypoint } from "cloudflare:workers";
import { canonicalOrigin, ContainerReadiness, feedbackFetch, feedbackHost, gatewayFetch, internalHost, mcpOAuthEnvironment, mcpOAuthFetch, publicFetch, registerBindings, telemetryFetch, telemetryHost } from "./core.mjs";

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
    const oauth = mcpOAuthEnvironment(this.env, origin);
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
