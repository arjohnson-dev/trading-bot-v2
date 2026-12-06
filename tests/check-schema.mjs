// Pass the path to a temporary npm installation of @electric-sql/pglite.
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { resolve } from 'node:path';
const { PGlite } = await import(pathToFileURL(resolve(process.argv[2], 'node_modules/@electric-sql/pglite/dist/index.js')));
const db = new PGlite();
await db.exec('create role anon; create role authenticated; create role service_role bypassrls;');
await db.exec(readFileSync(process.argv[3], 'utf8'));
await db.exec("insert into minute_bars values ('sip','NVDA','2026-01-02T14:31:00Z',10,11,9,10,20,2,10);");
await db.query("insert into backfill_jobs(id,end_time,symbols) values ('minute-bars-2026-sip','2026-12-05T23:49:00Z',$1::jsonb)", [JSON.stringify(Array.from({ length: 25 }, (_, i) => i === 0 ? 'NVDA' : `TEST${i}`))]);
await db.exec("insert into backfill_progress(job_id,symbol,bar_count) values ('minute-bars-2026-sip','NVDA',1)");
await db.exec(readFileSync(process.argv[4], 'utf8'));
const cleared = await db.query('select (select count(*)::int from five_minute_bars) as bars, (select count(*)::int from backfill_progress) as progress');
if (cleared.rows[0].bars !== 0 || cleared.rows[0].progress !== 0) throw Error('old data was not cleared');
let misalignedRejected = false;
try { await db.exec("insert into five_minute_bars values ('sip','NVDA','2026-01-02T14:31:00Z',10,11,9,10,20,2,10)"); }
catch { misalignedRejected = true; }
if (!misalignedRejected) throw Error('one-minute data accepted');
await db.exec("insert into five_minute_bars values ('sip','NVDA','2026-01-02T14:30:00Z',10,11,9,10,20,2,10);");
await db.exec("insert into five_minute_bars values ('sip','NVDA','2026-01-02T14:30:00Z',10,11,9,10,30,3,10) on conflict(feed,symbol,timestamp) do update set volume=excluded.volume;");
const result = await db.query('select count(*)::int as count, max(volume)::int as volume from five_minute_bars');
if (result.rows[0].count !== 1 || result.rows[0].volume !== 30) throw Error('upsert failed');
const permissions = await db.query("select has_table_privilege('anon','five_minute_bars','select') as anonymous, relrowsecurity as rls from pg_class where oid='five_minute_bars'::regclass");
if (permissions.rows[0].anonymous || !permissions.rows[0].rls) throw Error('access control failed');
console.log('PASS: replacement migration clears old data/checkpoints, rejects one-minute timestamps, preserves RLS/grants, and upserts five-minute bars.');
await db.close();
