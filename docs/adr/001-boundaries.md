# ADR 001 · Transaction and process boundaries

Accepted for the local sandbox.

PayFlow has one consistency boundary and two process roles. The API accepts work. The worker owns financial dispatch. Keeping both on PostgreSQL lets the same transaction protect request receipts, refund reservations, jobs and events. An EF Core context runs versioned SQL under an advisory lock. Npgsql and Dapper make the locking order and conditional updates explicit. Operations is the canonical attempt table. The attempts view exposes captures. Refund IDs are operation IDs.

Lock the payment before the operation. Reserve against captured minus refunded minus reserved. A successful refund consumes the reservation exactly once. A definitive failure releases it. Ambiguous results retain it. Database checks backstop the application balance. Restart never reconstructs money from cache.

A prepared operation becomes InFlight before a network call. Leases have an owner and generation. A replacement worker queries the original operation, including after a crash between the commit and the HTTP call. An operation that never reached the provider may therefore require review. This trades automatic availability for duplicate prevention. Only the simulator's permanent NotExecuted result permits another account. HTTP, query and webhook evidence share one result handler.

The outbox and the financial movement commit together. The local projector and Kafka consumer use the event ID to read the newest committed stream head. Repeated or reordered deliveries cannot decrease a projection version. This is a latest-event projection, not a financial ledger. Dashboard queries read authoritative SQL. Kafka is an optional transport for notifications only. The client is Confluent.Kafka. There is no Redis dependency or Kubernetes requirement.

Settlement uses provider UTC occurrence times and day intervals [start,end). Serialize reconciliation and finalization on the merchant account. An incomplete report, unmatched operation or unresolved exception prevents closing. Settlement only records a statement. A chargeback, transfer or automatic adjustment is outside the sandbox. Later evidence creates a separate review case.
