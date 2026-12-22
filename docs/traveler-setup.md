# Connect to Travel and set up a trip

Travel is invite-based. Travelers do not need a ChatGPT account. The public address is `https://travel.jamula.net` when deployed; for this checkout's local preview, use `http://localhost:5173`. A local preview uses disposable data and is not a public deployment. Optional external sign-in is described in [M04 OIDC and PWA access](m04-oidc-pwa.md); it never replaces invitations or trip roles.

## 1. First owner: bootstrap access

1. The administrator starts the API with a bootstrap secret of at least 32 random characters. For local Aspire, set it as a .NET user secret:

   ```powershell
   dotnet user-secrets set "Parameters:bootstrap-secret" "<your-random-32-plus-character-secret>" --project src/Travel.AppHost
   dotnet run --project src/Travel.AppHost
   ```

   Keep the value private. For a production deployment, configure `Travel__BootstrapSecret` as a protected runtime secret; never commit it or share it with ordinary trip members.

2. Open **Traveler access** and expand **First owner setup**. Enter a display name and the bootstrap key, then select **Bootstrap owner**. This creates the first owner and a starter trip; bootstrap cannot be repeated once an owner exists.
3. Save the **recovery token** shown once in a password manager or another protected location. Do not put it in Git, chat, an issue, or a URL. This is the original owner's recovery credential.
4. If you lose access, open **Traveler access** > **Recover owner access**, enter that token and save the replacement displayed after recovery. Recovery revokes previous owner sessions. The current UI does not have a recovery-token rotation button; an authenticated owner can call `POST /api/v1/auth/recovery/rotate` to obtain a replacement.

## 2. Create and configure a trip

1. Sign in and open **Trips** > **Create a trip**.
2. Enter a title, for example `Singapore trip`, and a unique slug, for example `singapore-trip`. Slugs are 1-60 lowercase letters, digits or hyphens. The current app links trips by their generated ID; a slug is not an independently deployed site or a guaranteed public shortlink.
3. Set start and end dates together, or leave both empty for an unscheduled trip. End cannot precede start.
4. Select **Create trip**; the dashboard lists upcoming, active, archived, unscheduled and past trips.
5. Use **Manage** on the trip to edit its title, dates, budget, currency, IANA time zone (for example `Asia/Singapore`) and non-sensitive preferences. Enter no passport data, booking references, private documents or secrets in preference fields.
6. To reuse a plan, open **Manage independent trip templates**. Templates copy only safe itinerary titles and day offsets; bookings, traveler PII and private documents are excluded.
7. Open the trip to see its itinerary when data exists, send trip messages/suggestions, and inspect history/conflicts. The UI does not yet provide a general itinerary/reservation editor or real provider import. The `SG-TEST` synthetic fixture is for demonstration/testing only; it is not a real Singapore import.

## 3. Invite travelers

1. The trip owner opens **Traveler access** > **Invite a traveler** while signed in.
2. Select the trip and role:

   | Role | Access |
   | --- | --- |
   | Viewer | Read trips, itinerary and shared content; no edits. |
   | Editor | Edit trip content and post messages/suggestions; cannot manage membership. |
   | Owner | Manage the trip, invites and members; only owners can import or manage sources. |

3. Select **Create invitation**. Share the displayed token or invitation link privately with the intended traveler. A token is single-use and expires after 60 minutes by default; issue a fresh one if needed.
4. The invitee opens the link or **Traveler access**, enters the token and a display name, and selects **Accept invitation**. No ChatGPT account is required.
5. To remove access or change a role, use **Trips** > **Manage** > **Members**. The last owner cannot be removed or demoted. Removal/role changes take effect on the next protected request.

## 4. Connect an assistant

See [Connect to Travel MCP](mcp-setup.md) for the endpoint, token scopes, supported tools, client configuration, and approval rules.

## Troubleshooting

| Symptom | Action |
| --- | --- |
| `401` / signed out | The session expired or was revoked. Use a new trip invitation or owner recovery token; do not share an existing session cookie. |
| `403` | The role does not permit that operation, or the origin/CSRF check failed. Check the role and use the same approved origin. |
| `403` during first-owner setup | Bootstrap was denied. Check the administrator-provided key and approved origin. If an owner already exists, use **Recover owner access** with the saved recovery token or ask that owner for an invitation; bootstrap cannot run twice. |
| `404` | The trip may not exist or may not be shared with you. Ask an owner to verify membership; inaccessible trips deliberately look like missing trips. |
| `409` | The invitation/bootstrap state or trip revision conflicts. Refresh and retry with the latest revision, or use a fresh invitation. |
| `503` / unavailable | The data service is unavailable. Check the Aspire gateway locally or contact the administrator for a deployed instance. |

Never enter real trip records, passports, booking references, private trip messages or access tokens into Git or public issues.
