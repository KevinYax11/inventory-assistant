# Inventory Assistant

An inventory assistant for WhatsApp with real stock and sales queries, follow-up questions, and a browser console for testing. The Spanish demo uses a fictional parts catalog across Xela and Totonicapán. The assistant determines what to look up and ASP.NET Core reads the figures from SQLite.

## Run locally

With Docker and Docker Compose v2:

```sh
docker compose up --build -d
```

Open [localhost:8080](http://localhost:8080). SQLite is created automatically in the named Docker volume at `/data/inventory.db`. Restarting the container keeps the database.

With the .NET 10 SDK:

```sh
dotnet run --project src/InventoryAssistant --urls http://127.0.0.1:8080
```

The local SDK run creates `src/InventoryAssistant/.local/inventory.db`. Override the location with `INVENTORY_Database__Path` if needed. A fresh database seeds stock and a set of sales dated two days before initialization, so those sales eventually move outside the recent sales window.

Try the following messages in order:

1. `¿Cuántos FO-120 quedan en Xela?`
2. `¿Y en la otra sucursal?`
3. `¿Cuántos filtros de aceite quedan?`
4. `¿Qué debo reponer en Xela?`
5. `¿Qué se vendió más en los últimos 7 días?`

The second reply uses the product from the previous turn. Follow-ups can change the branch or date range while retaining the previous query type. The third asks for a SKU when the name is ambiguous.

### Build the runtime image from an existing SDK

When the SDK is already installed locally, build just the runtime image. This also uses the same SQLite volume and port.

```sh
dotnet publish src/InventoryAssistant -c Release -o .local/publish
docker build --target prebuilt --build-context published=.local/publish -t inventory-assistant-inventory .
docker compose up --no-build -d
```

## Tests and CI

GitHub Actions runs the .NET integration tests on Linux and Windows and stores the TRX results for seven days. A separate Docker job checks the production image, seeded SQLite data, static assets, and a two-turn chat. The test suite simulates WhatsApp and OpenRouter without external accounts or API keys.

Run the integration tests with the .NET 10 SDK:

```sh
dotnet restore InventoryAssistant.sln --locked-mode
dotnet test InventoryAssistant.sln --configuration Release --no-restore
```

With Docker Compose running against a fresh demo database, verify the HTTP endpoints with Node.js 22:

```sh
node tests/docker-smoke.mjs http://127.0.0.1:8080
```

## Connect WhatsApp Cloud API

Use a dedicated Meta test sender and only your own test recipient numbers. Complete Meta login and the app setup with your own accounts. Keep billing disabled for a zero-cost test. Current message allowances and account-level charges are described in [Meta pricing](https://developers.facebook.com/documentation/business-messaging/whatsapp/pricing/#free-tier-of-monthly-service-messages).

1. In the [Meta Cloud API quickstart](https://developers.facebook.com/documentation/business-messaging/whatsapp/get-started/), create a Meta app with the WhatsApp use case. In **API Setup**, select the test sender, add your mobile number as a test recipient, and send Meta's initial test message. Reply from that phone to open the customer service window. Note the **Phone number ID**, which differs from the phone number itself.
2. In Meta, obtain the **App secret** and a test **access token** with permission to send WhatsApp messages. For a longer-lived test, use the system-user token flow in Meta's quickstart. Generate a long random verification token for the callback. Use Node.js or a password manager to generate it, for example `node -e "console.log(require('node:crypto').randomBytes(32).toString('hex'))"`.
3. Copy `.env.example` to `.env` for Docker Compose. Set the following values and run `docker compose up --build -d`. With the .NET SDK, load these same variables into the terminal environment before starting the app. The app validates required WhatsApp settings on startup. Store production values in your deployment's secret store.

   | Variable | Value |
   | --- | --- |
   | `INVENTORY_WhatsApp__Enabled` | `true` |
   | `INVENTORY_WhatsApp__AppSecret` | App secret from Meta |
   | `INVENTORY_WhatsApp__VerifyToken` | Your random verification token |
   | `INVENTORY_WhatsApp__AccessToken` | Meta WhatsApp access token |
   | `INVENTORY_WhatsApp__PhoneNumberId` | Meta test phone number ID |
   | `INVENTORY_WhatsApp__AllowedSenders` | Comma-separated test recipient numbers, country code included, digits only |
   | `INVENTORY_WhatsApp__GraphVersion` | Defaults to `v27.0`. Match a supported Graph API version in your Meta app. |
   | `INVENTORY_WhatsApp__ResponseLimit` | Defaults to 800 outbound attempts per rolling 31 days. Maximum 900. |

4. Make the app reachable through HTTPS. For a local demo, [Cloudflare Quick Tunnels](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/) provides a temporary URL with `cloudflared tunnel --url http://127.0.0.1:8080`. Keep the app and tunnel running while testing. The URL changes when the tunnel restarts.
5. In Meta's WhatsApp webhook settings, set the callback URL to `https://<your-host>/webhooks/whatsapp` and enter the same verification token. Subscribe to the `messages` field on the WhatsApp Business Account. Meta sends the verification request and then posts signed events to the same endpoint.
6. From your permitted test number, send `¿Cuántos FO-120 quedan en Xela?` and then `¿Y en la otra sucursal?`. Check the server logs alongside WhatsApp Manager if the conversation fails. The service only replies to permitted senders using non-template text messages within the service window. The integration handles incoming service conversations.

### Optional OpenRouter interpretation

The default demo uses a local Spanish interpreter and needs no account. To add a free model:

1. Sign in to [OpenRouter](https://openrouter.ai/keys) and create a key. Set `INVENTORY_OpenRouter__ApiKey` privately. Keep credits and automatic top-ups disabled for this demo.
2. Restart the app. The web chat can use OpenRouter for questions the local interpreter cannot resolve. For synthetic WhatsApp tests, explicitly set `INVENTORY_WhatsApp__AllowExternalModel=true` and restart. The WhatsApp adapter defaults to local interpretation.
3. The application uses `openrouter/free`, asks for structured output, requests providers that deny data collection, and sets zero maximum input, output, and request prices. It caps attempts at 40 per UTC day and 15 per minute per process. The [provider quota](https://openrouter.ai/collections/free-models/) also applies. The app respects upstream cooldowns on rate limits, and local inventory queries work throughout. For an unsupported question, the local interpreter prompts for a clearer stock, sales, or replenishment request.

OpenRouter receives the question, its inventory context, and catalog names and codes. The attached context omits contact identifiers and inventory counts. Use synthetic conversations when testing with a hosted model, since the text of the question is sent as entered. Review [WhatsApp Business terms](https://www.whatsapp.com/legal/business-solution-terms/) and your provider agreement before sending real customer messages to a hosted model.

## Architecture

```mermaid
flowchart LR
    Web[Browser console] --> API[ASP.NET Core]
    Meta[WhatsApp Cloud API] --> API
    API --> Conversation[Conversation service]
    Conversation --> Local[Local Spanish interpreter]
    Conversation -. optional .-> OpenRouter[OpenRouter free classifier]
    Conversation --> SQLite[(SQLite)]
    API --> Meta
```

- Only predefined, parameterized read queries can calculate an answer. The application owns SQL execution and all displayed inventory figures.
- The webhook validates Meta's signature against the original request body, checks the configured recipient number and sender allowlist, and deduplicates message IDs in SQLite. The last product, branch, query type, and sales period are stored under a keyed sender identifier for up to 24 hours of inactivity.
- The response budget is shared by the app instances that share its SQLite database. Use a dedicated Meta test number. A dedicated test number keeps the local cap aligned with that sender’s usage.
- Graph rejection with a transient status permits webhook redelivery. A connection failure after an outbound request starts has an uncertain outcome and is recorded as handled to avoid automatic duplicate replies.
- The browser console exposes the fictional catalog by design. A production rollout with real stock data would require an authorization layer for those routes.

## Verify

```sh
dotnet restore InventoryAssistant.sln --locked-mode
dotnet test InventoryAssistant.sln --configuration Release --no-restore
```

Tests use a separate SQLite database and simulate Meta's outgoing API. They cover follow-up context, clarification, low stock, sales, webhook verification, signature checks, repeat deliveries, the outbound budget, and the optional model path.
