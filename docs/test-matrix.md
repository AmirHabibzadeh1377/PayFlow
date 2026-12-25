# Acceptance matrix

All cases use [Acceptance.cs](../tests/PayFlow.Tests/Acceptance.cs) with [Lab.cs](../tests/PayFlow.Tests/Lab.cs).

| ID | Test |
|---|---|
| T01 | T01_Capture |
| T02 | T02_ConcurrentKey |
| T03 | T03_Conflict |
| T04 | T04_OrderUnique |
| T05 | T05_Isolation |
| T06 | T06_Decline |
| T07 | T07_NotExecuted |
| T08 | T08_Lost |
| T09 | T09_Budget |
| T10 | T10_Crash |
| T11 | T11_Duplicate |
| T12 | T12_Signature |
| T13 | T13_Contradiction |
| T14 | T14_RaceRefund |
| T15 | T15_UnknownRefund |
| T16 | T16_DeclinedRefund |
| T17 | T17_Full |
| T18 | T18_Redelivery |
| T19 | T19_BrokerOutage |
| T20 | T20_Mismatch |
| T21 | T21_SettlementRace |
| T22 | T22_Midnight |
| T23 | T23_Scope |
| T24 | T24_InvalidInput |
| T25 | T25_NoCacheCircuit |
| T26 | T26_RefundUnique |
| T27 | T27_ReservationCrash |
| T28 | T28_Reordered |
| T29 | T29_Replay |
| T30 | T30_AbortBeforeCommit |

T19 injects a failed transport delegate. It does not kill a running Kafka broker. T30 terminates the PostgreSQL acceptance session from a deferred trigger. T22 injects a signed UTC boundary event. T25 uses no Redis.

[Recovery.cs](../tests/PayFlow.Tests/Recovery.cs) adds receipt stability, malformed fields, stale lease fencing, invalid evidence, projection rebuild, changed webhook content, dead-letter limits, pagination, finance replay, late confirmation and OpenAPI. [Unit.cs](../tests/PayFlow.Tests/Unit.cs) checks decimal-free accounting, fixed seeds, dependencies, routing and state transitions. [scripts/broker-test.ps1](../scripts/broker-test.ps1) is the external Kafka outage test.

[WorkerTests.cs](../tests/PayFlow.Tests/WorkerTests.cs) verifies bounded disjoint claims across concurrent workers, lease expiry fencing, inquiry capacity under route and send backlog, probe-aware deferral, and exclusion of financial commits during statement finalization.
