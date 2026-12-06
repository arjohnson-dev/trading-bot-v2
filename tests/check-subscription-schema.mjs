// Uses an isolated in-memory Postgres instance; never connects to Supabase.
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { resolve } from 'node:path';
const { PGlite } = await import(pathToFileURL(resolve(process.argv[2], 'node_modules/@electric-sql/pglite/dist/index.js')));
const db = new PGlite();
await db.exec('create role anon; create role authenticated; create role service_role bypassrls; grant usage on schema public to anon, authenticated, service_role;');
// Existing Supabase projects may automatically grant all table privileges on creation.
await db.exec('alter default privileges in schema public grant all on tables to anon, authenticated, service_role;');
await db.exec(readFileSync(process.argv[3], 'utf8'));
await db.exec(readFileSync(process.argv[4], 'utf8'));
const permissions = await db.query(`select relrowsecurity as rls,
  has_table_privilege('anon','webhook_subscriptions','select') as anonymous,
  has_table_privilege('authenticated','webhook_subscriptions','insert') as authenticated,
  has_table_privilege('service_role','webhook_subscriptions','insert') as backend_insert,
  has_table_privilege('service_role','webhook_subscriptions','update') as backend_update
  from pg_class where oid='webhook_subscriptions'::regclass`);
const grants = permissions.rows[0];
if (!grants.rls || grants.anonymous || grants.authenticated || !grants.backend_insert || grants.backend_update) throw Error('subscription grants/RLS incorrect');
await db.exec('set role service_role');
const insert = `insert into webhook_subscriptions(id,slot,name,url,secret,symbols,deletion_token_hash)
  values ($1,$2,'project',$3,$4,'{NVDA}',$5)`;
for (let slot = 0; slot < 100; slot++) {
  await db.query(insert, [`00000000-0000-4000-8000-${String(slot).padStart(12, '0')}`, slot, `https://project-${slot}.example/webhooks/ticker`, 's'.repeat(32), 'a'.repeat(64)]);
}
for (const [id, slot, url] of [
  ['10000000-0000-4000-8000-000000000000', 100, 'https://overflow.example/'],
  ['10000000-0000-4000-8000-000000000001', 0, 'https://duplicate-slot.example/'],
  ['10000000-0000-4000-8000-000000000002', 99, 'https://project-0.example/webhooks/ticker']
]) {
  let rejected = false;
  try { await db.query(insert, [id, slot, url, 's'.repeat(32), 'a'.repeat(64)]); } catch { rejected = true; }
  if (!rejected) throw Error('capacity or duplicate constraints failed');
}
await db.query('delete from webhook_subscriptions where slot=99');
await db.query(insert, ['10000000-0000-4000-8000-000000000099', 99, 'https://public.example/webhook', null, 'a'.repeat(64)]);
const publicRow = await db.query('select secret from webhook_subscriptions where slot=99');
if (publicRow.rows[0].secret !== null) throw Error('unsigned subscription required a secret');
const wrong = await db.query("delete from webhook_subscriptions where id=$1 and deletion_token_hash=$2 returning id", ['00000000-0000-4000-8000-000000000000', 'b'.repeat(64)]);
if (wrong.rows.length !== 0) throw Error('incorrect deletion token removed subscription');
const removed = await db.query("delete from webhook_subscriptions where id=$1 and deletion_token_hash=$2 returning id", ['00000000-0000-4000-8000-000000000000', 'a'.repeat(64)]);
if (removed.rows.length !== 1) throw Error('matching deletion token did not remove subscription');
for (const role of ['anon', 'authenticated']) {
  await db.exec(`reset role; set role ${role}`);
  let rejected = false;
  try { await db.query('select secret from webhook_subscriptions'); } catch { rejected = true; }
  if (!rejected) throw Error(`${role} read signing secrets`);
}
await db.close();
console.log('PASS: unsigned and signed subscriptions, RLS/grants, hard 100-slot cap, uniqueness, and token-scoped deletion.');
