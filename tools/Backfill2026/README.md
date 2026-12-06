# 2026 five-minute backfill tool

The original 4,365,585 one-minute rows were cleared at the owner's request to reduce database size. The replacement import uses native five-minute SIP bars for the same 25 stocks. This standalone project is outside the main application and has no project reference to it. Building the solution does not execute this tool.

The replacement completed with 1,006,349 rows and a measured database size of approximately 183 MB (previously 753 MB). Repeating the recovery command skips the completed replacement job.

**Default execution is disabled.** Running this command only prints help, without loading credentials or making requests:

```powershell
dotnet run --project tools/Backfill2026/Backfill2026.csproj
```

Recovery is available only through an explicit command, for a genuinely interrupted existing job:

```powershell
dotnet run --project tools/Backfill2026/Backfill2026.csproj -- --resume-existing-2026
```

Do not run recovery as part of application startup, deployment, or scheduling. The owner-requested reset seeds the replacement job; this executable never creates or clears jobs automatically.

The tool reads the original project's user-secrets store and then environment variables. It requires `Supabase:Url`, `Supabase:SecretKey`, `Alpaca:Key`, and `Alpaca:Secret`. Environment names use double underscores. `Backfill:Feed` defaults to `sip`; `iex` can only resume an already existing IEX job. Supabase requires its backend secret key, never a browser key.

Recovery reads `backfill_jobs` (job ID `five-minute-bars-2026-sip`) and refuses to create a new job. It retains the stored cutoff and watchlist, skips completed symbols, and excludes `FAKEPACA`. If a symbol is unfinished, it replays that symbol using `5Min`, raw prices, ascending order, and all pagination tokens. It writes batches of 1,000 with at most four requests in parallel. The primary key `(feed, symbol, timestamp)` prevents duplicate bars. Exact row counts are checked before saving completion to `backfill_progress`. Network failures, 429, and 5xx responses have bounded retries. Ctrl+C cancels; unfinished symbols remain resumable. Run only one recovery process at a time.

Completed markers assume the database rows have been preserved. This tool deliberately does not repair deleted data behind a completion marker. Do not clear those markers to restart the completed import.

The [replacement migration](../../supabase/migrations/20261206005149_replace_one_minute_with_five_minute_bars.sql) truncates the original bar data and checkpoints, renames the table to `five_minute_bars`, enforces five-minute alignment, and seeds the replacement job. It has already been applied and must not be rerun. The original [schema migration](../../supabase/migrations/20261206000555_backfill_minute_bars.sql) is retained as database history. It has already been applied and should not be reapplied to the populated database. RLS is enabled on all three tables, with browser access revoked.

Read-only verification in Supabase's SQL editor:

```sql
select id, end_time, jsonb_array_length(symbols) as symbols from public.backfill_jobs;
select symbol, bar_count, completed_at from public.backfill_progress
where job_id = 'five-minute-bars-2026-sip' order by symbol;
```

Offline regression checks use fake HTTP responses and cannot populate Supabase:

```powershell
dotnet run --project tests/BackfillChecks/BackfillChecks.csproj
```

These verify missing-job refusal, pagination, interrupted-symbol replay, upsert deduplication, row-count verification, and completed-run skipping.
