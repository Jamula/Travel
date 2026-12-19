# Jamula Travel

**Plan together. Travel smarter. Remember everything.**

An AI-first, cloud-native family travel management platform for planning, organizing, and coordinating trips. Travel unifies itineraries, reservations, flights, hotels, transportation, travel documents, loyalty rewards, credit card benefits, and family collaboration through a secure PWA and MCP integrations.

> **Project status:** Initial design and bootstrap. Singapore is the first intended trip migration. The capabilities and architecture below describe the product roadmap, not features that are already implemented.

## Vision

Travel replaces one-off itinerary websites and scattered booking information with one family-owned travel application. Every journey follows a reusable playbook, from initial research and booking to preparation, travel, and archiving. Family members and AI assistants collaborate on the same trip information without creating a new website or repository for every vacation.

## Product capabilities

| Area | Intended capabilities |
| --- | --- |
| Trip management | Upcoming, active, and archived trips; reusable templates; travelers, preferences, budgets, and time zones |
| Itineraries | Daily schedules, maps, opening hours, optional alternatives, conflict checks, and transportation buffers |
| Reservations | Flights, hotels, seats, meals, baggage, check-in, activities, confirmation details, and cancellation deadlines |
| Transportation | Ground transfers, public transit, rideshare, rentals, layovers, terminal transfers, and airport lounge eligibility |
| Food | Dietary preferences, suitable restaurants, local cuisine, reservation guidance, and flexible fallback plans |
| Travel readiness | Entry requirements, visas, arrival cards, travel documents, preparation checklists, reminders, and official source links |
| Travel rewards | Loyalty balances, points, miles, credit card benefits, eligible credits, and spending optimization |
| Family collaboration | Shared plans, suggestions, trip chat, synchronized updates, and change history |
| AI and MCP | Natural-language trip planning, sourced research, and authorized data retrieval and itinerary updates |
| Mobile | Installable PWA for iPhone, Android, and desktop, with thoughtfully designed low-connectivity behavior |
| Trip archive | Completed itineraries, expense summaries, memories, and lessons for future planning |

## Reusable trip playbook

1. Create a trip and identify travelers, dates, destination, budget, and preferences.
2. Gather bookings and reconcile their current status against source confirmations.
3. Confirm documentation, entry requirements, transport, and important deadlines.
4. Develop a practical, time-zone-aware itinerary with optional alternatives, travel buffers, and dietary requirements.
5. Share the plan securely with travelers; accept suggestions and coordinate changes.
6. Monitor relevant updates and highlight uncertainties before and during travel.
7. Archive the trip and carry reusable preferences and lessons forward.

## Proposed architecture

| Layer | Approach |
| --- | --- |
| Client | Responsive, accessible Progressive Web Application |
| Backend | Cloudflare Workers; API-first design and server-side authorization |
| Data | Cloudflare D1 for relational trip records; private R2 object storage when documents are needed |
| Identity | Family-friendly access without requiring ChatGPT accounts, with secure, revocable sessions and individual permissions where appropriate |
| Collaboration | Shared persisted trip plans and messages, with audit history and real-time updates when needed |
| AI | Authenticated MCP tools with narrowly scoped read/write operations and explicit authorization for consequential actions |
| Delivery | GitHub Actions and SoftwareFactory engineering workflows |
| Observability | Structured operational logs, health checks, and privacy-conscious monitoring |

Keep the architecture portable, economical, and maintainable. Start with free-tier infrastructure where practical; validate service limits and deployment requirements before expanding.

### Proposed URLs

- `travel.jamula.net` — family travel dashboard.
- `travel.jamula.net/<trip-slug>` — individual trip.
- `s.jamula.net/travel` and trip-specific shortlinks — redirects managed by the website project.

Custom domains depend on DNS and hosting configuration; these routes are design targets.

## Project boundaries

| Repository | Responsibility |
| --- | --- |
| [Jamula/Travel](https://github.com/Jamula/Travel) | Travel application, trip data model, API, PWA, and travel-specific integrations |
| [Jamula/Jamula-www-Website](https://github.com/Jamula/Jamula-www-Website) | Personal website and shortlink configuration |
| [Jamula/FamilyHub](https://github.com/Jamula/FamilyHub) | Family coordination, shared calendars, and notifications |
| [Jamula/SoftwareFactory](https://github.com/Jamula/SoftwareFactory) | Reusable engineering automation, CI/CD, and quality controls |

Travel remains independently deployable and integrates with adjacent projects through documented interfaces, rather than duplicating their responsibilities.

## Privacy, security, and data ownership

- Never store real trip records, booking references, passenger information, passport details, access tokens, or family messages in Git.
- Keep production data and secrets in protected runtime storage. Use synthetic, redacted test fixtures.
- Enforce authorization on every protected request, data operation, and MCP tool.
- Protect sensitive pages and documents from anonymous access; use secure, revocable sessions and least-privilege permissions.
- Distinguish confirmed bookings from optional activities, suggested plans, and unverified research. Track sources and freshness.
- Require explicit approval for bookings, seat changes, payments, or other consequential actions; do not silently make external changes.
- Avoid logging sensitive information. Support auditable changes, data export, and recovery.

## Engineering principles

- AI-first, API-first, cloud-native, and MCP-enabled.
- User-owned code and portable data; avoid unnecessary proprietary coupling.
- Mobile-first, accessible, simple user experience.
- Configuration-driven planning; no new deployment for each trip.
- Small, testable components and documented interfaces.
- Secure-by-default behavior, automated quality gates, and reliable releases.
- Low operational overhead; prefer free-tier services and explicit cost controls.
- Track roadmap and implementation work in GitHub issues and milestones.

## Initial roadmap

| Milestone | Goal |
| --- | --- |
| M01 | Bootstrap repository, development environment, deployment, and secure family access |
| M02 | Migrate first trip and reconcile existing itinerary and collaboration data |
| M03 | Multi-trip dashboard, reusable templates, and trip lifecycle |
| M04 | Mobile PWA and family collaboration |
| M05 | Authenticated Travel MCP server and assistant integration |
| M06 | Email, calendar, travel, loyalty, and credit-card integrations |
| M07 | Proactive reminders, source freshness, reliability, and archive experience |

The immediate priority is a secure, usable family experience for the first trip, followed by incremental generalization. Integrations and capabilities are planned until independently implemented and verified.

## Development

The application is in its bootstrap phase. Build, test, and deployment instructions will be documented as the implementation is established. Use GitHub issues to track work, keep changes scoped, and require verification before merging.
