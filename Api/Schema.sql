CREATE TABLE IF NOT EXISTS member_events (
    tenant_id text NOT NULL,
    member_key text NOT NULL,
    fingerprint text NOT NULL,
    payload jsonb NOT NULL,
    PRIMARY KEY (tenant_id, member_key, fingerprint)
);
CREATE TABLE IF NOT EXISTS claims (
    tenant_id text NOT NULL,
    member_key text NOT NULL,
    code text NOT NULL,
    service_date date NOT NULL,
    PRIMARY KEY (tenant_id, member_key, code, service_date)
);
CREATE TABLE IF NOT EXISTS contacts (
    tenant_id text NOT NULL,
    member_key text NOT NULL,
    event_time timestamptz NOT NULL,
    channel text NOT NULL,
    outcome text NOT NULL,
    fingerprint text NOT NULL,
    PRIMARY KEY (tenant_id, member_key, event_time, channel, outcome)
);
CREATE INDEX IF NOT EXISTS latest_contact ON contacts
    (tenant_id, member_key, event_time DESC, fingerprint);
-- Within a tenant/member/instant, only channel and outcome distinguish events.
CREATE OR REPLACE FUNCTION contact_fingerprint(channel text, outcome text)
RETURNS text LANGUAGE SQL STRICT AS $$
    SELECT upper(encode(sha256(convert_to(channel || ':' || outcome, 'UTF8')), 'hex'))
$$;
UPDATE contacts SET fingerprint = contact_fingerprint(channel, outcome)
WHERE fingerprint IS DISTINCT FROM contact_fingerprint(channel, outcome);
CREATE TABLE IF NOT EXISTS quarantine (
    tenant_id text NOT NULL,
    feed text NOT NULL,
    fingerprint text NOT NULL,
    reason text NOT NULL,
    PRIMARY KEY (tenant_id, feed, fingerprint)
);
REVOKE ALL ON quarantine FROM PUBLIC;
CREATE TABLE IF NOT EXISTS members (
    tenant_id text NOT NULL,
    member_key text NOT NULL,
    manager text NOT NULL,
    profile jsonb NOT NULL,
    reasons text[] NOT NULL,
    PRIMARY KEY (tenant_id, member_key)
);
CREATE INDEX IF NOT EXISTS manager_members ON members (tenant_id, manager);
