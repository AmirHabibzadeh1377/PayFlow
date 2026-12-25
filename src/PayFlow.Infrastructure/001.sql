create table merchants(id text primary key, enabled boolean not null default true);
insert into merchants values ('shop1'),('shop2');
create table accounts(
 id text primary key, merchant text references merchants not null, provider text not null,
 currencies text[] not null, priority int not null, ceiling bigint not null default 100000000,
 enabled boolean not null default true, failures int not null default 0, blocked_until timestamptz,
 unique(merchant,id));
insert into accounts(id,merchant,provider,currencies,priority)
select id||'-atlas', id,'atlas',array['AED','USD'],10 from merchants union all
select id||'-nova', id,'nova',array['AED'],20 from merchants;

create table payments(
 id uuid primary key, merchant text not null references merchants, order_id text not null,
 amount bigint not null check(amount between 1 and 100000000), currency text not null check(currency in ('AED','USD')),
 token text not null, status text not null default 'Pending', account text, blocked boolean not null default false,
 captured bigint not null default 0, reserved bigint not null default 0, refunded bigint not null default 0,
 created_at timestamptz not null default now(), updated_at timestamptz not null default now(), version bigint not null default 1,
 foreign key(merchant,account) references accounts(merchant,id), unique(merchant,order_id), unique(merchant,id),
 check(captured in (0,amount) and reserved>=0 and refunded>=0 and reserved+refunded<=captured));
create index payment_page on payments(merchant,created_at desc,id desc);

create table operations(
 id uuid primary key, merchant text not null, payment uuid not null, account text not null, kind text not null check(kind in ('Capture','Refund')),
 amount bigint not null check(amount>0), currency text not null, state text not null default 'Prepared', reference text,
 sequence int, queries int not null default 0, created_at timestamptz not null default now(), updated_at timestamptz not null default now(),
 version bigint not null default 1, foreign key(merchant,payment) references payments(merchant,id),
 foreign key(merchant,account) references accounts(merchant,id), unique(account,kind,reference), unique(payment,sequence),
 unique(merchant,payment,id),unique(id,kind,amount,currency));
create unique index single_capture on operations(payment) where kind='Capture' and state<>'NotExecuted';
create view attempts as select * from operations where kind='Capture';
create table refunds(
 id uuid primary key, merchant text not null, payment uuid not null, merchant_refund_id text not null,
 reason text not null, status text not null default 'Pending',created_at timestamptz not null default now(),
 updated_at timestamptz not null default now(),version bigint not null default 1,
 unique(merchant,merchant_refund_id), foreign key(merchant,payment,id) references operations(merchant,payment,id));
create table movements(
 operation uuid primary key, kind text not null, amount bigint not null check(amount>0), currency text not null,
 occurred_at timestamptz not null, foreign key(operation,kind,amount,currency) references operations(id,kind,amount,currency));
create table routing_decisions(payment uuid references payments, candidates jsonb, chosen text references accounts,
 reason text, rule_version int default 1, created_at timestamptz default now());
create table idempotency(scope text, key text, fingerprint text not null, location text, body text,status int default 202,primary key(scope,key));
create table jobs(
 id uuid primary key, payment uuid references payments, operation uuid references operations,
 state text not null default 'Ready', available_at timestamptz not null default now(), lease_until timestamptz,
 owner uuid,generation bigint not null default 0,retries int not null default 0,last_error text,
 created_at timestamptz not null default now(), dedup_key text unique not null);
create index job_due on jobs(state,available_at);
create table outbox(event_id uuid primary key, stream_id uuid not null,stream_version bigint not null,
 merchant text references merchants,type text not null,payload jsonb not null, occurred_at timestamptz default now(),published_at timestamptz,
 unique(stream_id,stream_version));
create index pending_events on outbox(occurred_at) where published_at is null;
create table inbox(source text,message_id uuid,hash text,payload jsonb,state text,received_at timestamptz default now(),primary key(source,message_id));
create table projection(stream_id uuid primary key, version bigint not null, payload jsonb not null);
create table audit_log(id uuid primary key default gen_random_uuid(),merchant text references merchants,resource uuid,
 actor text,action text,reason text,trace text,occurred_at timestamptz default now());
create function immutable_record() returns trigger language plpgsql as $$
begin raise exception 'Immutable record'; end $$;
create trigger preserve_audit before update or delete on audit_log for each row execute function immutable_record();
create trigger preserve_money before update or delete on movements for each row execute function immutable_record();
create table reconciliation_runs(id uuid primary key,account text not null references accounts,day date not null,
 digest text not null,complete boolean not null,created_at timestamptz default clock_timestamp(),unique(account,day,digest));
create table report_rows(run uuid references reconciliation_runs,line int,data jsonb,primary key(run,line));
create table discrepancies(id uuid primary key default gen_random_uuid(),run uuid references reconciliation_runs,
 operation uuid references operations,code text not null,evidence jsonb, resolved_at timestamptz,created_at timestamptz default now());
create index open_cases on discrepancies(operation) where resolved_at is null;
create table settlement_batches(id uuid primary key,account text references accounts,day date not null,currency text not null,
 status text default 'Blocked',net numeric,captures numeric,refunds numeric,finalized_at timestamptz, unique(account,day,currency));
create table settlement_items(batch uuid references settlement_batches,operation uuid primary key references movements,signed_minor bigint not null);
create trigger preserve_items before update or delete on settlement_items for each row execute function immutable_record();
create trigger preserve_final before update or delete on settlement_batches for each row when(old.status='Finalized') execute function immutable_record();
