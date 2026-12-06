-- Destructive replacement requested by the project owner. Run this migration exactly once.
-- Only this application's imported prices and import checkpoints are cleared.
begin;
do $$
declare
    watchlist jsonb;
    cutoff timestamptz;
begin
    select symbols into strict watchlist from public.backfill_jobs where id = 'minute-bars-2026-sip';
    if jsonb_typeof(watchlist) <> 'array' or jsonb_array_length(watchlist) <> 25 then
        raise exception 'Expected the existing 25-symbol SIP backfill before replacement';
    end if;
    cutoff := least(date_bin('5 minutes', now() - interval '20 minutes', '2026-01-01 00:00:00+00'::timestamptz), '2027-01-01 00:00:00+00'::timestamptz);
    if cutoff <= '2026-01-01 00:00:00+00'::timestamptz then
        raise exception 'No completed 2026 five-minute window is available';
    end if;

    truncate table public.minute_bars, public.backfill_progress, public.backfill_jobs;
    alter table public.minute_bars rename to five_minute_bars;
    alter table public.five_minute_bars rename constraint minute_bars_pkey to five_minute_bars_pkey;
    alter table public.five_minute_bars add constraint five_minute_alignment check (mod(extract(epoch from timestamp), 300) = 0);
    comment on table public.five_minute_bars is 'Five-minute OHLCV bars only; UTC timestamps identify five-minute interval starts.';
    insert into public.backfill_jobs(id, end_time, symbols) values ('five-minute-bars-2026-sip', cutoff, watchlist);
end $$;
-- Existing RLS settings and backend-only table grants survive the rename.
commit;
