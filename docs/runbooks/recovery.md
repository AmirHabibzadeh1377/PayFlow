# Sandbox recovery

Always record the merchant, UTC interval, account, operation ID and sanitized outcome. Never include a bearer token, signing key or raw request. Never reset a payment or delete a receipt to retry it.

| Symptom | Safe action | Recovery evidence |
|---|---|---|
| Worker down, Ready jobs aging | Inspect worker logs, check DB readiness and restart only the worker. Wait for 20-second leases to expire. | Ready queue drains, an abandoned InFlight is queried once per scheduled attempt. |
| Outbox older than 60 seconds | Verify transport selection and broker reachability. Restore the broker and consumer. Do not mark messages published by hand. | Unpublished rows fall to zero, projection versions reach stream heads. |
| Unknown for 30 minutes | Check the account and original operation ID in the timeline. Use authorized requery with a fresh request key and reason. | Definitive evidence is recorded or a review case remains open with the reservation intact. |
| Report mismatch | Compare original provider rows and movements within the same UTC day. Import the corrected report with a fresh key. Request the same batch again. | Open issues close and the original blocked batch finalizes. Escalate changes to a finalized statement for future adjustment. |
| Gateway unavailable | Check its private readiness endpoint and account circuit. Restore connectivity. Never route an ambiguous charge to another gateway. | A health probe closes the circuit and outstanding queries settle. |
| Dead letter | Review last_error, resolve the fault, then replay only the original job with an operator identity. | Audit shows replay and movements remain unique. |

Useful read-only checks, run inside the PayFlow database:

```sql
select state,count(*),min(available_at) from jobs group by state;
select min(occurred_at) from outbox where published_at is null;
select code,count(*) from discrepancies where resolved_at is null group by code;
select payment,count(*) from attempts where state='Succeeded' group by payment having count(*)>1;
```
