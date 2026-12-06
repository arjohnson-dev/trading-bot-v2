begin;

-- No login or receiver handshake is required. NULL selects unsigned public delivery;
-- existing non-null signing secrets and their length constraint remain valid.
alter table public.webhook_subscriptions alter column secret drop not null;
comment on table public.webhook_subscriptions is
    'Backend-only storage for public HTTPS webhook subscriptions. Signing is optional; registration requires only a callback URL.';

notify pgrst, 'reload schema';
commit;
