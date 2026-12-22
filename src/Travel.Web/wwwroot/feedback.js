globalThis.TravelFeedback = (() => {
  let token = null;
  let widget;
  let scriptPromise;
  let activeDialog;
  let opening = 0;

  function turnstile() {
    if (globalThis.turnstile) return Promise.resolve(globalThis.turnstile);
    if (!scriptPromise) {
      scriptPromise = new Promise((resolve, reject) => {
        const script = document.createElement("script");
        script.src = "https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit";
        script.async = true;
        script.onload = () => globalThis.turnstile ? resolve(globalThis.turnstile) : reject(new Error("Spam prevention unavailable"));
        script.onerror = () => reject(new Error("Spam prevention unavailable"));
        document.head.appendChild(script);
      }).catch(error => { scriptPromise = null; throw error; });
    }
    return scriptPromise;
  }

  function cleanup() {
    token = null;
    if (widget !== undefined && globalThis.turnstile) globalThis.turnstile.remove(widget);
    widget = undefined;
  }

  async function open(dialog, endpoint) {
    const generation = ++opening;
    activeDialog = dialog;
    dialog.showModal();
    cleanup();
    dialog.addEventListener("close", () => {
      if (generation === opening) { opening++; cleanup(); }
    }, { once: true });
    try {
      const response = await fetch(endpoint, { credentials: "omit", cache: "no-store" });
      if (generation !== opening) return { enabled: false, stale: true };
      if (!response.ok) return { enabled: false };
      const config = await response.json();
      if (generation !== opening) return { enabled: false, stale: true };
      if (config.enabled !== true || typeof config.siteKey !== "string") return { enabled: false };
      const service = await turnstile();
      if (generation !== opening || activeDialog !== dialog || !dialog.open) return { enabled: false, stale: true };
      const mount = dialog.querySelector(".feedback-turnstile");
      if (!mount) return { enabled: false };
      widget = service.render(mount, {
        sitekey: config.siteKey,
        action: "travel_feedback",
        callback: value => { if (generation === opening) token = value; },
        "expired-callback": () => { if (generation === opening) token = null; },
        "error-callback": () => { if (generation === opening) token = null; }
      });
      return { enabled: true };
    } catch { return { enabled: false, stale: generation !== opening }; }
  }

  function close(dialog) {
    opening++;
    cleanup();
    activeDialog = null;
    dialog.close();
  }

  async function submit(endpoint, kind, title, details) {
    if (!token) throw new Error("Complete the spam prevention challenge before submitting.");
    const generation = opening;
    try {
      const response = await fetch(endpoint, {
        method: "POST",
        credentials: "omit",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ kind, title, details, token })
      });
      const result = await response.json().catch(() => null);
      if (!response.ok) throw new Error(typeof result?.error === "string" ? result.error : "Feedback could not be submitted. Your text is still here; please try again.");
      if (typeof result?.issueUrl !== "string") throw new Error("The issue could not be confirmed. Your text is still here; check GitHub before retrying.");
      return result.issueUrl;
    } finally {
      if (generation === opening) {
        token = null;
        if (widget !== undefined && globalThis.turnstile) globalThis.turnstile.reset(widget);
      }
    }
  }

  return { open, close, submit };
})();
