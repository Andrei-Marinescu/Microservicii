# Proiectul 4: Integrare – Comunicare și securitate între servicii

[![CI/CD](https://github.com/Andrei-Marinescu/Microservicii/actions/workflows/ci.yml/badge.svg)](https://github.com/Andrei-Marinescu/Microservicii/actions/workflows/ci.yml)

Un magazin online minimal, construit din patru microservicii .NET, care arată cum se leagă serviciile între ele și cu
sisteme externe: comunicare sincronă (REST și gRPC), comunicare asincronă (RabbitMQ), securitate (Keycloak, JWT, mTLS),
plăți prin Stripe în mediul de test, notificări prin email și SMS, teste de contract (Pact) și un pipeline CI/CD.

```mermaid
flowchart LR
    U[Utilizator / Swagger UI] -- "OAuth 2.0 + PKCE" --> KC[Keycloak]
    U -- "REST + JWT" --> O[Order Service]
    O -- "gRPC + mTLS + JWT de serviciu" --> I[Inventory Service]
    O -- "OrderCreated (outbox)" --> MQ[(RabbitMQ<br/>shop.events)]
    MQ --> P[Payment Service]
    P -- "PaymentIntent" --> S[Stripe sandbox]
    S -- "webhook semnat" --> P
    P -- "PaymentCompleted" --> MQ
    MQ --> O
    MQ --> N[Notification Service]
    N -- "REST + JWT de serviciu" --> O
    N -- "SMTP" --> M[Mailpit]
    N -- "SMS" --> T[Jurnal / Twilio]
```

## Cerințele proiectului și unde se găsesc

| Cerință | Implementare |
|---|---|
| Comunicare sincronă REST | `src/OrderService/Api/OrderEndpoints.cs`, `src/PaymentService/PaymentApp.cs` (ASP.NET Core minimal API) |
| Comunicare sincronă gRPC | `protos/inventory.proto`; server `src/InventoryService`, client `src/OrderService/Inventory` |
| Mesagerie RabbitMQ, evenimente `OrderCreated` și `PaymentCompleted` | `src/Shared/Messaging` (exchange topic `shop.events`, cozi proprii, reîncercări, coadă de mesaje eșuate) |
| Outbox tranzacțional și idempotență | `src/OrderService/Data/OrderRepository.cs`, `src/OrderService/Messaging/OrderMessaging.cs` |
| OAuth 2.0 / OpenID Connect cu Keycloak | `keycloak/shop-realm.json` (realm `shop`, clienți, roluri, utilizator de test) |
| JWT | `src/Shared/Security/KeycloakAuth.cs` (verificare locală: semnătură, emitent, audiență, expirare, roluri) |
| mTLS între servicii | `scripts/generate-certs.sh`, `src/Shared/Security/Mtls.cs`, Kestrel în `src/InventoryService/Program.cs` |
| Plăți Stripe (sandbox) | `src/PaymentService/Payments` (PaymentIntent cu cardul de test, webhook verificat HMAC-SHA256) |
| Notificări email / SMS | `src/NotificationService` (SMTP spre Mailpit; SMS în jurnal sau prin Twilio) |
| Teste de contract Pact | `tests/*` (consumator și furnizor, HTTP și mesaje); contractele se scriu în `pacts/` |
| CI/CD cu GitHub Actions | `.github/workflows/ci.yml` (compilare, teste, Pact, AsyncAPI, test end-to-end, imagini în GHCR) |
| Documentație OpenAPI / AsyncAPI | Swagger UI în fiecare serviciu REST; `docs/openapi/*.json`; `docs/asyncapi.yaml` |
| Documentația aplicației | `docs/documentatie-aplicatie.pdf` |

## Pornire

Cerințe: Docker Desktop (sau Docker Engine cu Compose v2).

```bash
cp .env.example .env          # opțional: chei Stripe de test, Twilio
docker compose up --build
```

| Adresă | Ce este |
|---|---|
| http://localhost:5001/swagger | Order Service (REST) |
| http://localhost:5002/swagger | Payment Service (REST și webhook Stripe) |
| http://localhost:8080 | Keycloak (administrare: `admin` / `admin`) |
| http://localhost:15672 | RabbitMQ (`guest` / `guest`) – cozi, mesaje, coada de mesaje eșuate |
| http://localhost:8025 | Mailpit – email-urile trimise |

Utilizator de test: **ana** / **Parola123!** (rolul `customer`). În Swagger UI se apasă **Authorize**, apoi
autentificarea se face în Keycloak (flux cu cod de autorizare și PKCE).

Exemplu de comandă (produse disponibile: `P-100`, `P-200`, `P-300`):

```json
{ "items": [ { "productId": "P-100", "quantity": 1 }, { "productId": "P-200", "quantity": 2 } ],
  "customerPhone": "+40712345678" }
```

### Stripe în mediul de test

Fără cheie, Payment Service folosește un mod simulat (plata reușește imediat). Pentru Stripe:

1. Copiați cheia secretă de test (`sk_test_...`) din dashboard-ul Stripe în `.env` (`STRIPE_SECRET_KEY`).
2. Porniți și Stripe CLI, care retrimite webhook-urile: `docker compose --profile stripe up --build`.
3. Copiați secretul afișat de Stripe CLI (`whsec_...`) în `.env` (`STRIPE_WEBHOOK_SECRET`) și reporniți `payment-service`.

Plata se face automat cu cardul de test `pm_card_visa`. Confirmarea vine atât din răspunsul Stripe, cât și din webhook-ul
`payment_intent.succeeded`; evenimentul `PaymentCompleted` se publică o singură dată.

## Teste

```bash
dotnet test Integrare.slnx --filter "Category=Unit"
dotnet test Integrare.slnx --filter "Category=PactConsumer"   # scrie contractele în pacts/
dotnet test Integrare.slnx --filter "Category=PactProvider"   # verifică furnizorii față de contracte
bash scripts/e2e.sh                                           # cu sistemul pornit în Docker
```

| Contract Pact | Consumator | Furnizor | Tip |
|---|---|---|---|
| `NotificationService-OrderService` | Notification Service | Order Service | HTTP (GET /api/orders/{id}) |
| `PaymentService-OrderService-Events` | Payment Service | Order Service | mesaj OrderCreated |
| `NotificationService-OrderService-Events` | Notification Service | Order Service | mesaj OrderCreated |
| `OrderService-PaymentService-Events` | Order Service | Payment Service | mesaj PaymentCompleted |
| `NotificationService-PaymentService-Events` | Notification Service | Payment Service | mesaj PaymentCompleted |

## Pipeline CI/CD

1. **build-test**: compilare, teste unitare, testele Pact ale consumatorilor, apoi verificarea furnizorilor.
   Dacă există secretele `PACT_BROKER_BASE_URL` și `PACT_BROKER_TOKEN`, contractele se publică într-un Pact Broker și se
   rulează `can-i-deploy`.
2. **asyncapi**: validarea `docs/asyncapi.yaml`.
3. **e2e**: pornirea întregului sistem cu Docker Compose și rularea `scripts/e2e.sh`; exportul OpenAPI.
4. **publish-images** (doar pe `main`): imaginile Docker ale serviciilor se publică în GitHub Container Registry.

## Simplificări asumate

* Stocul și plățile sunt ținute în memorie; doar Order Service are bază de date (SQLite), pentru outbox.
* Payment Service publică `PaymentCompleted` direct (fără outbox), cu deduplicare după identificatorul plății.
* Clientul Keycloak `e2e-tests` folosește fluxul cu parolă doar pentru testul automat; în rest se folosește fluxul cu cod
  de autorizare și PKCE.
* Certificatele mTLS sunt generate local, cu cheile lizibile de containere; într-un mediu real s-ar folosi un depozit de
  secrete și rotirea automată a certificatelor.
