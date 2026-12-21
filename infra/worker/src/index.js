import { DurableObject, WorkerEntrypoint } from "cloudflare:workers";
import { gatewayFetch, internalHost, publicFetch, telemetryFetch, telemetryHost } from "./core.mjs";

export class DataGateway extends WorkerEntrypoint {
  fetch(request) { return gatewayFetch(request, this.env); }
}

export class TelemetryGateway extends WorkerEntrypoint {
  fetch(request) { return telemetryFetch(request, this.env); }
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
      await container.interceptOutboundHttp(internalHost, this.ctx.exports.DataGateway);
      if (this.env.OTEL_ENDPOINT) await container.interceptOutboundHttp(telemetryHost, this.ctx.exports.TelemetryGateway);
      container.start({ image: container.images.base, instance: "lite", enableInternet: false, env: {
        ASPNETCORE_URLS: "http://0.0.0.0:8080",
        Travel__GatewayUrl: `http://${internalHost}`,
        Travel__BootstrapSecret: this.env.BOOTSTRAP_SECRET ?? "",
        Travel__AllowedOrigins__0: this.env.PUBLIC_ORIGIN ?? "https://travel.jamula.net",
        ...(this.env.OTEL_ENDPOINT ? { Travel__OtelEndpoint: `http://${telemetryHost}` } : {})
      } });
    }
    const port = container.getTcpPort(8080);
    for (let attempt = 0; attempt < 100; attempt++) {
      try {
        const response = await port.fetch("http://container/api/v1/auth/session", { signal: AbortSignal.timeout(1000) });
        await response.body?.cancel();
        if (response.status === 401 || response.ok) return;
      } catch { /* The application may still be starting. */ }
      await scheduler.wait(200);
    }
    throw new Error("API readiness timed out");
  }
}

export default {
  fetch(request, env, ctx) { return publicFetch(request, env, ctx); }
};
