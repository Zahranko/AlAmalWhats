# WhatsApp Messaging Platform

Send customer reports, appointments and updates as approved WhatsApp templates through Meta's
official WhatsApp Cloud API.

- `backend/WaPlatform.Api`: ASP.NET Core (.NET 10) Web API, EF Core, SQL Server
- `frontend`: Next.js 16 (App Router, Tailwind). The browser only talks to Next.js; `/api/*` is
  forwarded to the backend, so the HttpOnly session cookie stays same-origin.

## Status

| Phase | Scope | State |
|---|---|---|
| 1 | Meta setup (business verification, WABA, number, token, 6 templates) | done by you, in parallel |
| 2 | Foundation: login, Admin/Employee roles, Users, audit log, first-admin command | **done** |
| 3 | WhatsApp core: Cloud API client, template sync (hourly + on demand), media upload, Settings | **done** |
| 4 | Send queue (rate-limited, retries) + webhook processing (statuses, inbound, STOP/START opt-out) | **done** |
| 5 | Customers, conversations + replies, single send (multi-template, multi-file), history | **done** |
| 6 | Bulk send: Excel/CSV import, per-person variables and files, schedule, cancel | **done** |
| 7 | Dashboard + cost estimate, `/api/v1` with API keys for other systems, CSV exports | **done** |

## Run locally

Prerequisites: .NET 10 SDK, Node 20+, SQL Server.

1. Set the connection string in `backend/WaPlatform.Api/appsettings.Development.json`
   (currently `localhost\MSSQLSERVER01` with Windows auth).
2. Create the database and the first admin:
   ```
   cd backend/WaPlatform.Api
   dotnet run --launch-profile http -- create-admin --email you@company.com --name "Your Name"
   ```
   (It prompts for the password. `-- migrate` only applies migrations.)
3. Start the API: `dotnet run --launch-profile http` (http://localhost:5075)
4. Start the web app: `cd frontend && npm install && npm run dev`, then open http://localhost:3000

Set `API_URL` for the frontend if the backend runs elsewhere (production builds default to
`https://whatsappapi.alamalhospitaljo.com`).

## Security in place (phase 2)

- bcrypt password hashes (work factor 12), min 8 chars with letters and numbers
- Sessions are a 15-minute JWT access token plus a 14-day refresh token, both in HttpOnly,
  SameSite=Strict cookies (`Secure` outside development). The browser renews them when a request
  answers 401; each refresh token works once and is replaced, a reused one ends that session, and
  a browser unused for 14 days signs in again. The signing key is `Auth:JwtKey` (base64) if set,
  otherwise generated once and kept encrypted in the settings table
- Lockout after 5 failed logins for 15 minutes (admins can unlock); login rate limit of 10/min per IP
- Every request re-checks the user: disabling a user, changing their role or resetting their
  password ends their sessions immediately
- Roles enforced on the server: `/api/users` and `/api/audit` return 403 to employees
- Users created or reset by an admin must change their password before any other API call
- Audit log of logins, failures, lockouts, password changes and every user change, with IP

Settings in `appsettings.json` under `Auth`: `AccessTokenMinutes`, `RefreshTokenDays`, `MaxFailedLogins`, `LockoutMinutes`.

## WhatsApp configuration

Non-secret settings live in `appsettings.json` under `WhatsApp`. Secrets never go there:

- Locally: `backend/WaPlatform.Api/appsettings.Local.json` (git-ignored, excluded from publish output).
- Production: environment variables, which override everything else.

| Setting | Env var | Where to get it |
|---|---|---|
| `AccessToken` | `WhatsApp__AccessToken` | Business Settings > System users > Generate token (`whatsapp_business_messaging`, `whatsapp_business_management`). The API Setup page token expires after 24 h. |
| `AppSecret` | `WhatsApp__AppSecret` | App dashboard > App settings > Basic > App secret |
| `VerifyToken` | `WhatsApp__VerifyToken` | Any random string you choose (`openssl rand -hex 24`); type the same value into the dashboard |
| `PhoneNumberId` | `WhatsApp__PhoneNumberId` | WhatsApp > API Setup |
| `BusinessAccountId` | `WhatsApp__BusinessAccountId` | WhatsApp > API Setup |

### Webhook

- Callback URL: `https://<public host>/api/webhooks/whatsapp` (through the Next.js host or straight to the API).
  Must be public HTTPS; for local testing use a tunnel, e.g. `cloudflared tunnel --url http://localhost:5075`.
- `GET` answers Meta's verification with the verify token; `POST` rejects any request whose
  `X-Hub-Signature-256` doesn't match the app secret, then stores the raw payload in `webhook_events`.
- After verifying, subscribe to the `messages` field. Production events only arrive once the app is published.

### Admin endpoints

- `GET /api/whatsapp/status`: missing settings and the phone number as Meta sees it (checks the token).
- `POST /api/whatsapp/test-message` `{ "to": "9665XXXXXXXX" }`: sends the `hello_world` template.
  With a test number the recipient must be added under "To" on the API Setup page.

### Public pages (for the Meta app settings)

- Privacy Policy URL: `https://whatsappapi.alamalhospitaljo.com/privacy` (English + Arabic; `#data-deletion` covers deletion requests)
- Terms of Service URL: `https://whatsappapi.alamalhospitaljo.com/terms`

Source: `backend/WaPlatform.Api/Legal/*.html`. The policy promises 6-month retention; `RetentionService`
deletes webhook events older than `WhatsApp:RetentionMonths` (default 6) daily. Keep the two in sync.

## Deployment

| Part | URL | Host | How it deploys |
|---|---|---|---|
| Frontend | https://whatsapp.alamalhospitaljo.com | Hostinger (Node.js app) | Push to `main` → `Deploy frontend` workflow lints/builds, then moves the `deploy/frontend` branch to that commit → Hostinger builds and runs it |
| API | https://whatsappapi.alamalhospitaljo.com | Hostinger VPS `187.126.1.126` (Docker, blue/green, since 2026-11-12) | Push to `main` touching `backend/` → `Deploy API to VPS` builds the image and deploys it (once the `VPS_DEPLOY` variable is `true`; otherwise run it by hand). The new container applies migrations before it takes traffic. Details: [deploy/vps/README.md](deploy/vps/README.md) |

`CI` builds and lints both apps on every PR and push.

### Hostinger (frontend)

Connect the GitHub repo, branch **`deploy/frontend`**, root directory **`frontend`**, framework Next.js, Node 22,
build `npm run build`, start `npm start`. Environment variables:

- `PROXY_SECRET`: same value as the API's `Proxy__Secret`. Lets the API see each visitor's real IP
  (audit log, login rate limit). Without it everything still works, but all users share the
  Hostinger server's IP.
- `API_URL` (optional): only to point at a different API.

### API secrets

Runtime secrets (`ConnectionStrings__Default`, `WhatsApp__*`, `Proxy__Secret`) live only on the VPS in
`/opt/apps/whatsapp-api/app.env`; the deploy never sends or overwrites them. GitHub holds only
`VPS_DEPLOY_KEY` (secret) and `VPS_DEPLOY` (variable). The repository is public: never commit secrets.

CORS allows `https://whatsapp.alamalhospitaljo.com` (`Cors:AllowedOrigins`), though the browser
normally reaches the API through the frontend's `/api` proxy.

## How sending works

- Every outgoing message is queued in `messages`; `SendWorker` sends due messages at
  `WhatsApp:MessagesPerSecond` (default 10), uploading attachments to Meta first, retrying
  temporary failures (Meta down, rate limits) up to `WhatsApp:MaxAttempts` times. A message
  interrupted mid-send is marked failed rather than resent, so nobody gets a report twice.
- `WebhookProcessor` applies Meta's events: sent/delivered/read/failed statuses (with pricing),
  incoming messages and files (new numbers become customers), and STOP/START keywords
  (English and Arabic) which opt people out/in with an automatic confirmation.
- Free-form replies are only possible within 24 hours of the customer's last message (Meta's rule);
  otherwise staff send an approved template.
- `MaintenanceService` (hourly) syncs templates and deletes data older than the 6-month retention.

### API for other systems

Admins create keys under **WhatsApp → API keys**. Calls send `X-Api-Key: wak_...`:

- `POST /api/v1/messages` `{ phone, name?, fileNumber?, template, language?, header?, body?, buttons?, document?: { fileName, contentBase64 }, scheduledAt? }` → 202 `{ id, status }`. The customer is created if new; `name` replaces a name that is only the phone number and `fileNumber` fills an empty one, never overwriting what staff typed
- `POST /api/v1/campaigns` `{ name, template, language?, recipients: [{ ref?, phone, name?, fileNumber?, header?, body?, buttons? }] }` → 200 `{ campaignId, queued, failed, results: [{ ref, phone, id, error }] }`: a bulk send that shows in Bulk send; each row is answered on its own (a bad row doesn't stop the rest), `ref` is echoed back for the caller's own record id
- `GET /api/v1/messages/{id}`: status (each key sees only its own messages)
- `GET /api/v1/templates`: approved templates and their variables

### AI chatbot (incoming messages)

When `Chatbot:Enabled` is true, every incoming customer message (except STOP/START and reactions) is
sent by `ChatbotRelay` to the hospital AI chatbot (`D:\chatbot`, `POST /api/channels/whatsapp`
with `X-Chatbot-Secret`). Its answer is queued as a normal reply with source `bot` ("AI assistant"
in History), so it shows in the inbox like any other message and obeys the 24-hour window and opt-out.

- `Chatbot:Enabled`, `Chatbot:Url`, `Chatbot:OnlyTestPhones` live in `appsettings.json` (git, deployed by CI).
- `Chatbot__Secret` and `Chatbot__TestPhones__0..n` go in `/opt/apps/whatsapp-api/app.env` by hand
  (this repo is public, and the pipeline never sends settings: it would replace the whole file).
- While `OnlyTestPhones` is true only the TestPhones numbers get bot replies, and nobody when the
  list is empty. Set it to false in `appsettings.json` to answer every customer.
- Human takeover: once staff reply by hand, the bot stays quiet for that customer for
  `Chatbot:HumanTakeoverMinutes` (30, counted from the latest staff reply).
- Click-to-WhatsApp ad info (`referral`) is passed on, so the CRM lead records which ad it came from.
- The hand-off is in memory: messages still waiting at a restart, or older than `MaxAgeMinutes`, get no bot reply.

### Linking to a patient's chat

Other hospital systems open a chat with `https://whatsapp.alamalhospitaljo.com/inbox?phone=962791234567&name=...&file=...`. The inbox finds the customer with that number, adds them (name and file number from the link) if they have never been messaged, and opens their chat. Signing in on the way keeps the link.

### "Chat with us" template buttons

Meta doesn't allow `wa.me` links in template buttons. Use a **Visit website** button pointing to
`https://whatsappapi.alamalhospitaljo.com/chat`, which forwards to a WhatsApp chat with
`WhatsApp:ChatNumber` (default `962799882744`). `/chat/{number}` opens any number (dynamic button:
`.../chat/{{1}}`), and `?text=` pre-fills the message. It only ever forwards to `wa.me`.
