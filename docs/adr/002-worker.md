# ADR 002 - Bound concurrent dispatch and reserve inquiry capacity

A single FIFO made an unanswered gateway operation wait behind unrelated new orders. Four independent polling loops also incurred a new transaction for each claim. Polling every blocked merchant order at three-second intervals repeated work while the breaker could not reopen.

PostgreSQL now derives a lane from the immutable job identity. A partial index covers due, ready jobs per lane. The worker claims a bounded set with SKIP LOCKED, never more than the slots it can immediately execute. A routing backlog cannot consume the slots reserved for inquiries. Slot counts are configurable through Workers__Route, Workers__Send and Workers__Query. The Compose defaults are 5, 6 and 5. Each completed task frees its own slot. A slow provider does not hold a whole batch. The worker awaits active tasks on graceful shutdown.

The lane only selects work. The leased job still has an owner, generation and expiry. The operation state determines whether the worker can POST. An abandoned InFlight operation in the send lane still results in a query. An expired owner's response cannot write a movement. Merchant payments remain locked before operations. A shared key lock permits concurrent movement commits and conflicts with the exclusive settlement account lock.

A blocked payment wakes near the first eligible provider probe, with a small stagger capped by the 60-second routing deadline. All amounts and currency restrictions still apply. The actual probe remains responsible for closing a circuit.

## Connection budget

| Process | Maximum connections |
| --- | ---: |
| API including SignalR listener | 32 |
| Worker including projection and probe | 21 |
| Atlas | 12 |
| Nova | 12 |
| Optional Kafka consumer | 4 |
| Combined | 81 |

The local PostgreSQL instance allows 100 connections. This leaves 19 for diagnostics, initialization and other administrative work. Scale-out requires recalculating the total across replicas. One early stress run produced SQLSTATE 53300 with unbounded aggregate pool demand. The final configuration budgets client pools instead of increasing the server limit.

The payment insert drives the dependent job, outbox event and audit entry in one statement. The request fingerprint and original receipt still commit in the same transaction. The local projector notifies each affected merchant once per published batch. Distributed mode notifies after broker acknowledgement. Dashboard refresh is therefore asynchronous and can lag during a broker outage. GET remains authoritative. Durable commits, refund checks, audit history and callback signature checks stay enabled under load.
