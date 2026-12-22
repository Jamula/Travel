# Public feedback

The footer's **Send feedback** button opens a native dialog for everyone, including signed-out users. It mirrors Spellbook's text feedback flow: Bug, Feature or General; title (3–120 characters); details (10–4,000 characters); and explicit consent to publish a GitHub issue. Travel does not attach trip data, private messages, account details, or device information. It does not collect videos or screenshots; users must not paste private data into the report.

The API is `GET/POST /api/v1/feedback`. Availability is public and returns only `enabled` and the public Turnstile site key. The Worker routes it to .NET, which verifies an exact origin and a single-use Cloudflare Turnstile token before creating an issue at `Jamula/Travel`. GitHub credentials never reach the browser. On errors, the entered text remains visible and the challenge resets. If submission is disabled or unreachable, the dialog provides a direct GitHub issue link.

## Owner configuration

1. Configure free Cloudflare Turnstile for the exact production hostname `travel.jamula.net` and, if desired, the exact preview hostname. The widget action must be `travel_feedback`.
2. In GitHub environment variables, set `TRAVEL_FEEDBACK_TURNSTILE_SITE_KEY` for each environment that should enable in-app feedback. It is public.
3. In GitHub environment secrets, set `TRAVEL_FEEDBACK_TURNSTILE_SECRET` and `TRAVEL_GITHUB_FEEDBACK_TOKEN`. The GitHub credential must be limited to Issues write for `Jamula/Travel`; prefer a short-lived GitHub App installation token or a narrowly scoped fine-grained token. Never paste it in a report or commit it.
4. Deploy through `Deploy Travel`. The workflow writes the two secrets to the Worker and configures the public site key only when all three settings are present; otherwise it removes prior feedback secrets and omits the key. The Worker injects credentials only into fixed Cloudflare/GitHub requests through a private entrypoint. The API container receives no feedback secrets. The three settings must be present together; absence fails closed and the direct GitHub link remains available.
5. Verify a harmless report from a browser on the configured hostname, including that it creates exactly one public issue and that failed submission retains text. Preview feedback should use a separate Turnstile widget if the preview hostname differs.

For local Aspire, `Travel:FeedbackTurnstileSiteKey`, `Travel:FeedbackTurnstileSecret`, and `Travel:FeedbackGitHubToken` can be supplied through local environment variables; use disposable credentials only and never issue real reports from a development checkout.
