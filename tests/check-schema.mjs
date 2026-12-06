// Pass the path to a temporary npm installation of @electric-sql/pglite.
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { resolve } from 'node:path';
const { PGlite } = await import(pathToFileURL(resolve(process.argv[2], 'node_modules/@electric-sql/pglite/dist/index.js')));
const db = new PGlite();
await db.exec('create role anon; create role authenticated; create role service_role bypassrls;');
await db.exec(readFileSync(process.argv[3], 'utf8'));
await db.exec("insert into minute_bars values ('sip','NVDA','2026-01-02T14:30:00Z',10,11,9,10,20,2,10);");
await db.exec("insert into minute_bars values ('sip','NVDA','2026-01-02T14:30:00Z',10,11,9,10,30,3,10) on conflict(feed,symbol,timestamp) do update set volume=excluded.volume;");
const result = await db.query('select count(*)::int as count, max(volume)::int as volume from minute_bars');
if (result.rows[0].count !== 1 || result.rows[0].volume !== 30) throw Error('upsert failed');
const permissions = await db.query("select has_table_privilege('anon','minute_bars','select') as anonymous, relrowsecurity as rls from pg_class where oid='minute_bars'::regclass");
if (permissions.rows[0].anonymous || !permissions.rows[0].rls) throw Error('access control failed');
console.log('PASS: SQL migration, unique-key upsert, read query, RLS and anonymous grants.');
await db.close();
