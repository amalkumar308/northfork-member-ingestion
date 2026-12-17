CREATE TABLE IF NOT EXISTS member_events (
    tenant_id text NOT NULL,
    member_key text NOT NULL,
    fingerprint text NOT NULL,
    payload jsonb NOT NULL,
    PRIMARY KEY (tenant_id, member_key, fingerprint)
);
-- Keep deployed v1 fingerprints intact. The versioned envelope carries independent clocks.
CREATE TABLE IF NOT EXISTS member_events_v2 (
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
ALTER TABLE quarantine
    ADD COLUMN IF NOT EXISTS ticket uuid NOT NULL DEFAULT gen_random_uuid(),
    ADD COLUMN IF NOT EXISTS first_seen timestamptz NOT NULL DEFAULT clock_timestamp(),
    ADD COLUMN IF NOT EXISTS attempts integer NOT NULL DEFAULT 1,
    ADD COLUMN IF NOT EXISTS last_attempt timestamptz,
    ADD COLUMN IF NOT EXISTS resolved_at timestamptz,
    ADD COLUMN IF NOT EXISTS source_position text,
    ADD COLUMN IF NOT EXISTS original text;
CREATE UNIQUE INDEX IF NOT EXISTS quarantine_ticket ON quarantine (tenant_id, ticket);
CREATE TABLE IF NOT EXISTS members (
    tenant_id text NOT NULL,
    member_key text NOT NULL,
    manager text NOT NULL,
    profile jsonb NOT NULL,
    reasons text[] NOT NULL,
    PRIMARY KEY (tenant_id, member_key)
);
CREATE INDEX IF NOT EXISTS manager_members ON members (tenant_id, manager);
CREATE TABLE IF NOT EXISTS golden_versions (
    tenant_id text NOT NULL,
    generation text NOT NULL,
    member_key text NOT NULL,
    manager text NOT NULL,
    profile jsonb NOT NULL,
    reasons text[] NOT NULL,
    PRIMARY KEY (tenant_id,generation,member_key)
);
CREATE INDEX IF NOT EXISTS version_manager ON golden_versions (tenant_id,generation,manager);
CREATE TABLE IF NOT EXISTS active_versions (
    tenant_id text PRIMARY KEY,
    generation text NOT NULL,
    previous_generation text,
    mode text NOT NULL
);
-- Capture the exact legacy view once, before any mixed projection is published.
WITH legacy AS (
    INSERT INTO active_versions (tenant_id,generation,mode)
    SELECT DISTINCT tenant_id,'pre-v2','v1' FROM members
    ON CONFLICT DO NOTHING RETURNING tenant_id,generation
)
INSERT INTO golden_versions
SELECT m.tenant_id,l.generation,m.member_key,m.manager,m.profile,m.reasons
FROM members m JOIN legacy l USING (tenant_id);
CREATE TABLE IF NOT EXISTS history (
    seq bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    tenant_id text NOT NULL,
    member_key text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    source text NOT NULL,
    decision text NOT NULL,
    details jsonb NOT NULL
);
CREATE INDEX IF NOT EXISTS member_history ON history (tenant_id, member_key, seq DESC);
REVOKE ALL ON history FROM PUBLIC;

-- Never infer the original writer or commit time of pre-audit data.
INSERT INTO history (tenant_id, member_key, source, decision, details)
SELECT m.tenant_id, m.member_key, 'migration', 'profile_baseline',
       jsonb_build_object('reasons', m.reasons, 'open_gaps', m.profile->'open_gaps')
FROM members m WHERE NOT EXISTS (
    SELECT 1 FROM history h WHERE h.tenant_id=m.tenant_id AND h.member_key=m.member_key
    AND h.decision IN ('profile_baseline','merge_changed'));
INSERT INTO history (tenant_id, member_key, source, decision, details)
SELECT c.tenant_id, c.member_key, 'migration', 'contact_baseline',
       jsonb_build_object('at', c.event_time, 'channel', c.channel, 'outcome', c.outcome)
FROM contacts c WHERE NOT EXISTS (
    SELECT 1 FROM history h WHERE h.tenant_id=c.tenant_id AND h.member_key=c.member_key
    AND h.decision IN ('contact_baseline','contact_written'));
