import { DurableObject, WorkerEntrypoint } from "cloudflare:workers";
import { feedbackFetch, feedbackHost, gatewayFetch, internalHost, publicFetch, registerBindings, telemetryFetch, telemetryHost } from "./core.mjs";

export class DataGateway extends WorkerEntrypoint {
  fetch(request) { return gatewayFetch(request, this.env); }
}

export class TelemetryGateway extends WorkerEntrypoint {
  fetch(request) { return telemetryFetch(request, this.env); }
}

export class FeedbackGateway extends WorkerEntrypoint {
  fetch(request) { return feedbackFetch(request, this.env); }
}

export class TravelApiContainer extends DurableObject {
  starting;

  async fetch(request) {
    this.starting ??= this.start().finally(() => { this.starting = undefined; });
    await this.starting;
    const url = new URL(request.url);
    url.protocol = "http:";
    url.host = "container";
    const forwarded = new Request(url, request);
    forwarded.headers.delete("host");
    return this.ctx.container.getTcpPort(8080).fetch(forwarded);
  }

  async start() {
    const container = this.ctx.container;
    if (!container.running) {
      await registerBindings(container, this.ctx.exports, this.env.OTEL_ENDPOINT);
      container.start({ image: container.images.base, instance: "lite", enableInternet: false, env: {
        ASPNETCORE_URLS: "http://0.0.0.0:8080",
        Travel__GatewayUrl: `http://${internalHost}`,
        Travel__BootstrapSecret: this.env.BOOTSTRAP_SECRET ?? "",
        Travel__AllowedOrigins__0: this.env.PUBLIC_ORIGIN ?? "https://travel.jamula.net",
        Travel__FeedbackOrigin: this.env.PUBLIC_ORIGIN ?? "https://travel.jamula.net",
        ...(this.env.FEEDBACK_TURNSTILE_SITE_KEY ? { Travel__FeedbackTurnstileSiteKey: this.env.FEEDBACK_TURNSTILE_SITE_KEY } : {}),
        Travel__FeedbackGatewayUrl: `http://${feedbackHost}`,
        Travel__FeedbackConfigured: Boolean(this.env.FEEDBACK_TURNSTILE_SECRET && this.env.GITHUB_FEEDBACK_TOKEN) ? "true" : "false",
        ...(this.env.OTEL_ENDPOINT ? { Travel__OtelEndpoint: `http://${telemetryHost}` } : {})
      } });
    }
    const port = container.getTcpPort(8080);
    for (let attempt = 0; attempt < 100; attempt++) {
      try {
        const response = await port.fetch("http://container/healthz", { signal: AbortSignal.timeout(1000) });
        await response.body?.cancel();
        if (response.ok) return;
      } catch { /* The application may still be starting. */ }
      await new Promise(resolve => setTimeout(resolve, 200));
    }
    throw new Error("API readiness timed out");
  }
}

export default {
  fetch(request, env, ctx) { return publicFetch(request, env, ctx); }
};
