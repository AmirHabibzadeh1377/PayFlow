# PayFlow

A .NET 10 payment orchestration sandbox. Send five copies of one request, lose the HTTP response **after** the provider commits, recover by querying that same operation and inspect the resulting statement. No bank, card data, wallet, FX, or real funds.

## Three-minute demo

Docker Desktop with Linux containers and Compose v2 is sufficient. Use a fresh checkout. Run these commands from the directory containing PayFlow.slnx.

```bash
bash scripts/bootstrap.sh
docker compose up -d --build --wait
bash scripts/demo.sh
bash scripts/verify.sh
docker compose exec -T api dotnet PayFlow.Api.dll token shop1 demo
```

In PowerShell use `./scripts/bootstrap.ps1`, `./scripts/demo.ps1` and `./scripts/verify.ps1`. The bootstrap preserves an existing .env. Keep the generated keys private. Open [the panel](http://127.0.0.1:5180/) and paste the short-lived token locally. The API CLI accepts shop1 or shop2 followed by merchant, support, finance, operator or demo. The combined demo identity is for local walkthroughs only. Production credentials and real data are prohibited.

The story fixture assigns each charge its own closed UTC day in the simulator. The refund uses the same day. Watch Unknown → Succeeded, then a 2,500 minor-unit refund against 12,500 AED minor units. An incomplete report blocks settlement. The corrected report closes the same statement at **10,000 minor units** (AED 100.00). The fixture switch is internal and should be used by only one walkthrough at a time. Normal payments use current UTC.

![Verified sandbox overview](docs/results/overview.png)

The screenshot includes the additional order placed during the broker outage test.

## API

Read the [exported specification](docs/openapi.json) or export [OpenAPI](http://127.0.0.1:5180/openapi/v1.json) from a running stack. See [PayFlow.http](PayFlow.http). Use a new order ID for a new purchase. Keep the original request key to retry. The key is merchant-scoped and request order does not affect its fingerprint.

```bash
TOKEN=$(docker compose exec -T api dotnet PayFlow.Api.dll token shop1 merchant)
curl -i http://127.0.0.1:5180/api/v1/payments \
 -H "Authorization: Bearer $TOKEN" -H 'Idempotency-Key: demo-payment-0001' \
 -H 'Content-Type: application/json' \
 -d '{"orderId":"ORD-1001","amountMinor":12500,"currency":"AED","paymentMethodToken":"tok_demo_approved"}'
```

HTTP 202 confirms durable acceptance. Follow Location for the current result. The initial response is replayed unchanged. Expect 409 for conflicting content, duplicate order IDs or excessive refunds. Use integer minor units with AED or USD. Only AED may use Nova. See [architecture decisions](docs/adr/001-boundaries.md) and [worker scheduling and connection limits](docs/adr/002-worker.md).

## Load verification

The three [worker benchmarks](docs/progress.md) accepted 58,510 HTTP requests with zero missed iterations. At 50 requests/s, healthy acceptance p95 was 29.68 ms. Across the entire healthy run, including 100/s, payment finality p95 was 66.2 seconds. With sustained response loss, both circuit breakers opened repeatedly and 18,903 orders failed before dispatch. The separate [financial audit](docs/results/worker/audit.txt) matched all 24,007 successful captures against provider records.

## Architecture

```mermaid
flowchart LR
  Merchant --> API[API + Razor Pages + SignalR]
  API --> DB[(PayFlow PostgreSQL)]
  Worker <--> DB
  Worker --> Atlas --> A[(Atlas DB)]
  Worker --> Nova --> N[(Nova DB)]
  Atlas -->|signed notice| API
  Nova -->|signed notice| API
  Worker -. optional .-> Kafka --> Consumer --> DB
```

```mermaid
sequenceDiagram
  Merchant->>API: Place order + key
  API->>DB: Commit receipt, payment, job and outbox
  API-->>Merchant: 202 + Location
  Worker->>DB: Commit InFlight and operation ID
  Worker->>Atlas: Charge
  Atlas->>Atlas: Commit effect
  Atlas--xWorker: Response lost
  Worker->>DB: Unknown and query job
  Worker->>Atlas: Query original operation ID
  Atlas-->>Worker: Approved
  Worker->>DB: One Capture and success event
  Atlas->>API: Signed callback twice
  API->>DB: Deduplicate and validate evidence
```

## SDK development

For a Windows SDK build with Docker runtime images only, run `./scripts/local-build.ps1` from the repository root. This is the alternative when the full SDK image cannot be downloaded.

Install the .NET 10 SDK selected by global.json and run Docker. Testcontainers creates an isolated PostgreSQL instance and the test harness starts loopback Kestrel processes. No running Compose stack is needed for tests. The migration command takes an advisory lock, applies the base schema once and upgrades the job tracing column. The API never migrates on ordinary startup.

```bash
dotnet restore --locked-mode
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
```

[Acceptance matrix](docs/test-matrix.md) · [Verification record](docs/progress.md) · [Recovery](docs/runbooks/recovery.md)

## Optional profiles

Run `bash scripts/bootstrap.sh distributed` or `./scripts/bootstrap.ps1 -Distributed` before `docker compose --profile distributed --profile observability up -d --build --wait`. BROKER=kafka:9092 switches the worker from local projection to publication. The independent consumer handles the projection. To return to local mode, stop the consumer first, clear BROKER in .env and recreate the worker. Inspect Prometheus at localhost:9090 and Grafana at localhost:3000 using the locally generated admin password. Keep all ports restricted to loopback. For OTLP set OTEL_EXPORTER_OTLP_ENDPOINT on the API and worker. The queue alerts are in deploy/rules.yml.

Use PowerShell 7 and an isolated Compose deployment for load tests. Run each command to completion before starting the next one. The Docker switch runs k6 1.2.3 inside the private network. Omit it for an installed k6 targeting the default loopback port.

```powershell
./load/run.ps1 healthy -Docker
./load/run.ps1 duplicate -Docker
./load/run.ps1 lost -Docker
./load/audit.ps1
```

Each scenario warms up for 30 seconds, then targets 10, 50 and 100 requests per second for two minutes each. The harness requires zero dropped iterations, zero unexpected HTTP responses, p95 acceptance below 250 ms at 50/s and at least 19,496 accepted requests. It separately checks final outcomes and movement counts. The fault scenario permits a failed order only when it never reached either gateway. Audit compares operation IDs across both provider databases and PayFlow.

## Boundaries

This is a development lab with simulated identities, one PostgreSQL server and separate databases. The default loopback UI uses an in-memory bearer token. HTTPS supports a Secure, HttpOnly cookie and antiforgery header. The test profile enables artificial faults. Never expose it publicly. There is no token revocation service, archival, automatic financial adjustment, production key management or compliance certification. The broker and cache are outside the charge path. Refunds are full or partial on the original account only. Reports are sandbox statements, never bank transfers.
