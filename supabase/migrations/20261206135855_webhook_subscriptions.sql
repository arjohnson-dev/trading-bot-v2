begin;

create table public.webhook_subscriptions (
    id uuid primary key,
    -- A unique bounded slot enforces the global 100-subscription cap, including concurrent inserts.
    slot smallint not null unique check (slot between 0 and 99),
    name text not null check (char_length(name) between 1 and 100),
    url text not null unique check (char_length(url) <= 2048 and url like 'https://%'),
    secret text not null check (char_length(secret) between 32 and 256),
    symbols text[] not null default '{}' check (
        cardinality(symbols) <= 26 and array_position(symbols, null) is null
    ),
    deletion_token_hash text not null check (deletion_token_hash ~ '^[0-9a-f]{64}$'),
    created_at timestamptz not null default now()
);

alter table public.webhook_subscriptions enable row level security;
revoke all on table public.webhook_subscriptions from public, anon, authenticated, service_role;
grant select, insert, delete on table public.webhook_subscriptions to service_role;

comment on table public.webhook_subscriptions is
    'Backend-only verified HTTPS webhook receivers. Registration is public through the app, never through direct table access.';

notify pgrst, 'reload schema';
commit;
