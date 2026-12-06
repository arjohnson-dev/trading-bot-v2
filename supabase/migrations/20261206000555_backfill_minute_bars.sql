-- Apply once in the intended Supabase project's SQL editor before importing.
begin;
create table public.minute_bars (
    feed text not null check (feed in ('sip', 'iex')),
    symbol text not null check (symbol <> 'FAKEPACA'),
    timestamp timestamptz not null check (extract(second from timestamp) = 0),
    open numeric not null check (open > 0),
    high numeric not null,
    low numeric not null check (low > 0),
    close numeric not null check (close > 0),
    volume bigint not null check (volume >= 0),
    trade_count bigint not null check (trade_count >= 0),
    vwap numeric check (vwap > 0),
    primary key (feed, symbol, timestamp),
    check (high >= greatest(open, close, low) and low <= least(open, close))
);
create table public.backfill_jobs (
    id text primary key,
    end_time timestamptz not null,
    symbols jsonb not null check (jsonb_typeof(symbols) = 'array'),
    created_at timestamptz not null default now()
);
create table public.backfill_progress (
    job_id text not null references public.backfill_jobs(id),
    symbol text not null,
    bar_count bigint not null check (bar_count >= 0),
    completed_at timestamptz not null default now(),
    primary key (job_id, symbol)
);
alter table public.minute_bars enable row level security;
alter table public.backfill_jobs enable row level security;
alter table public.backfill_progress enable row level security;
revoke all on public.minute_bars, public.backfill_jobs, public.backfill_progress from public, anon, authenticated;
grant select, insert, update on public.minute_bars, public.backfill_jobs, public.backfill_progress to service_role;
commit;
