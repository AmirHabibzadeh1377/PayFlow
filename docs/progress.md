# PayFlow verification record

## Worker release - 2026-12-25

The acceptance run passed all 57 tests after locked restore and a Release build with zero warnings and zero errors. One earlier xUnit run reported a symbol-reader error during teardown despite passing every assertion. That invocation was counted as failed. The complete rerun with TRX output exited successfully.

A preliminary concurrency increase exhausted PostgreSQL connections (SQLSTATE 53300) and dropped 39 scheduled iterations. The final pool budgets and bounded worker lanes are documented in [ADR 002](adr/002-worker.md). The load runner now preserves the k6 exit code separately from the SQL command status.

Distributed checks passed for settlement, movement balances, the live dashboard, Kafka pause and recovery, three Prometheus targets and Grafana health.

### Final k6 runs

Isolated Compose project on the same Windows host listed below. The API, workers and providers used the Release publish output inside .NET 10 runtime containers. k6 1.2.3 ran inside the Docker network with sufficient VUs preallocated per phase. This bypasses host port forwarding, so comparisons with the older Windows-generator runs are directional. Each test included 30 seconds at 10/s then 120 seconds each at 10, 50 and 100/s. All three passed every threshold, including zero unexpected responses and zero dropped iterations. The nominal mean of 50/s includes warm-up. Runs used a clean database initially and distinct prefixes between scenarios. Some automated tests overlapped the first low-rate phase.

| Scenario | Accepted HTTP requests | Successful payments | No route, no attempt | Acceptance p95 / p99 at 50/s (ms) | Successful payment finality p95 across phases (s) |
| --- | ---: | ---: | ---: | ---: | ---: |
| Healthy | 19,503 | 19,503 | 0 | 29.68 / 83.43 | 66.203 |
| Five requests per key | 19,503 | 3,903 | 0 | 11.06 / 28.25 | 0.146 |
| Response lost on both providers | 19,504 | 601 | 18,903 | 24.67 / 33.39 | 66.624 |

HTTP acceptance only confirms durable work. The healthy run still accumulated a queue at the highest rate. The fault run repeatedly opened both circuits, so only 601 payments reached a provider. All 601 were resolved by inquiry. The other 18,903 ended Failed with no provider operation and no movement. Their terminal p95 was 81.076 seconds, including queue time. The 60-second routing deadline does not bound the time a queued job spends waiting for execution. Further capacity work is needed for sustained high rates and provider outages.

After drain the independent audit matched 24,007 captures by operation ID. Atlas recorded 23,682 requests and 23,682 effects. Nova recorded 325 requests and 325 effects. Both callback queues drained. No unfinished jobs, pending outbox rows, unresolved discrepancies, duplicate captures or invalid balances remained. [Raw test results](results/worker/) include the k6 summaries, SQL totals and provider comparison.

## Previous baseline

Local working tree based on 000e9b9. All data is synthetic. There was no remote publication. This file records observed results separately from intended behavior.

| Gate | Command and evidence |
|---|---|
| M0 | SDK 10.0.103. Restored through nuget.org, pinned transitive packages after audit warnings. PostgreSQL 17 Alpine initialized in Testcontainers. Reapplied the migration and upgraded the Compose volume from schema 1 to 2. |
| M1 | Seven cases passed first, including the 50-client race, tenant isolation and a real PostgreSQL backend termination at deferred commit. |
| M2 | Fifteen tests passed after adding gateway routing, lease recovery, duplicate webhooks and signature verification. Unknown results were queried without rerouting. |
| M3 | Concurrent refunds, partial and full returns, unknown reservation retention and recovery passed in the 42-test run. |
| M4 | Incomplete and corrected provider reports returned the same batch ID, first Blocked, then Finalized with 12500 captured, 2500 returned and 10000 net. UTC boundary and concurrent settlement tests passed. |
| M5 | 50 tests passed after adding authenticated SignalR group rejection and local batch projection. Chrome checked the live panel, timeline, Finance and Operations via python scripts/panel_test.py. |
| M6 | Provider circuit test passed without Redis. T19 in xUnit injects a transport exception. Run scripts/broker-test.ps1 against a distributed sandbox for the real broker test. |
| M7 | See results/ for the local k6 summaries and SQL counts. Acceptance and finality measure different intervals. |

## Development commands

Use dotnet restore --locked-mode, dotnet build -c Release --no-restore and dotnet test -c Release --no-build. This run used -m:1 and TESTCONTAINERS_RYUK_DISABLED=true with explicit disposal of the isolated PostgreSQL container. The API and both providers run on independent Kestrel loopback ports. The tests drive the same worker functions with a controllable clock. The Compose demo uses the independent worker process.

The initial local deployment used dotnet publish -c Release --no-restore for Api, Worker and ProviderSimulator, COPY into mcr.microsoft.com/dotnet/aspnet:10.0, then docker compose up -d --no-build --wait. The stock SDK image was still downloading. PowerShell demo and verification passed on that deployment.

## Load evidence

Windows, Intel Core i7-1355U (12 logical processors), Docker Desktop Linux engine 29.10.2 with 7.57 GiB, .NET 10, PostgreSQL 17 Alpine, k6 1.2.3. Local date 2026-12-25. Working tree changes were not committed. These shared-host runs are diagnostic. Do not treat them as reproducible capacity claims. Scenarios use shop2 and a new run prefix. Warm up at 10/s for 30 seconds, then target 10, 50 and 100/s for 120 seconds each. Detailed metrics are in the corresponding JSON files.

- Healthy, before local projection batching. 19,491 requests accepted, 19,491 unique successful captures in each database. Overall acceptance p95 40.76 ms, p99 55.42 ms. At 50/s, p95 42.52 ms, p99 72.94 ms with zero unexpected responses. Finality p95 103.688 s across the entire run. The ready queue exceeded 6,000 during the last phase. 11 iterations dropped. The strict zero-drop threshold failed. The generator initially preallocated 10 VUs per phase.
- Duplicate, after batching, 25 preallocated VUs per phase. 19,013 accepted responses, 3,808 unique resources and 3,808 captures. Finality p95 0.240 s. 145 dropped iterations and a host interruption near the end of the run invalidate the wall-clock request rate. This demonstrates deduplication only. Do not compare it as a before/after throughput measurement.

## Initial verified build

- Locked restore succeeded. Release build completed with 0 errors and 0 warnings. The final xUnit run passed all 53 tests, including payment and refund constraints, recovery, authorization, a real SignalR connection, the late-evidence case, the finance receipt and the OpenAPI contract. No tests were skipped.
- The second isolated Compose project used PAYFLOW_PORT=5181, BROKER=kafka:9092 and COMPOSE_PROFILES=distributed,observability. The independent Kafka consumer, worker, two gateways, PostgreSQL, API, Prometheus and Grafana started. Both one-shot initialization jobs exited successfully.
- scripts/broker-test.ps1 paused Kafka while PayFlow accepted and confirmed a charge. Both events remained unpublished. After resume the projection reached version two with one capture. A fresh named Kafka volume initially failed with a permissions error. A scoped initialization service now sets ownership to the container user. Kafka reported payflow-events:0:2 before and after restart. The pause/recovery test passed again after restart.
- Prometheus reported all three scrape targets up. Grafana reported the database healthy. scripts/demo.ps1 and scripts/verify.ps1 passed on the distributed stack. The dashboard Chromium test passed with the updated layout. The screenshot includes both a broker-test charge and a separate demo charge with a partial refund. docs/openapi.json was exported from that instance with the URL reset to the normal loopback port.
- Additional limitations: the lab uses a shared development PostgreSQL login for the three databases. Profile configuration and service secrets are local only. No external OTLP collector was verified. The UI was checked over HTTP with bearer authentication. HTTPS cookie mode was not covered by the browser run. The two optional GitHub workflows have not been run on a hosted runner.
- Lost-response stress, 25 preallocated VUs per phase. 17,806 accepted requests. Of those, 15,853 reached Succeeded with one movement each, and 1,953 reached Failed with zero operations. At 50/s, p95 acceptance was 1.67 s and p99 1.96 s. 1,697 iterations dropped. The queue exceeded 15,000 and finality p95 among successful payments was 461.968 s. Both the latency and zero-drop thresholds failed. The scenario ran on a shared machine during other build and test work. There were no HTTP acceptance errors among sent requests.
- After drain, load/audit.ps1 compared every shop2 movement ID with both provider databases. All 39,152 captures matched (25,976 Atlas and 13,176 Nova). Each provider recorded one POST per capture. Zero duplicate captures, invalid payment balances, unresolved discrepancies, unfinished financial jobs or unpublished events remained. Raw data is stored in docs/results. The profile is not a production throughput guarantee.

## Initial follow-up

Prioritize bounding queue age under sustained faults. Measure a separate capacity budget for inquiries, circuit checks before dispatch and bounded admission. Repeat uninterrupted on an isolated host, with a fixed revision and a separate warm-up. Never replay a financial POST to clear an unknown operation.

## Delivery check

The full multi-stage Dockerfile subsequently built from source, including locked Linux restores. docker compose up -d --build --wait completed with all five long-running base services healthy. The one-shot migration exited successfully. The demo and verification passed again with a fresh order and a 10000-minor-unit statement. All pending simulator callbacks from the load runs drained. An extracted source archive also passed locked restore, Release build and all 53 tests without local configuration files. No tokens or generated environment files are part of the archive.
