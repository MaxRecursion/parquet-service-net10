CREATE TABLE clients (
    id text PRIMARY KEY,
    name text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    submissions_per_minute integer CHECK (submissions_per_minute > 0),
    reads_per_minute integer CHECK (reads_per_minute > 0),
    max_unfinished_jobs integer CHECK (max_unfinished_jobs > 0)
);
CREATE TABLE api_keys (
    id text PRIMARY KEY,
    client_id text NOT NULL REFERENCES clients,
    key_hash bytea UNIQUE NOT NULL CHECK (octet_length(key_hash) = 32),
    created_at timestamptz NOT NULL DEFAULT now(),
    revoked_at timestamptz,
    slot smallint NOT NULL DEFAULT 1 CHECK (slot IN (1, 2))
);
CREATE UNIQUE INDEX active_key_slot ON api_keys (client_id, slot) WHERE revoked_at IS NULL;
CREATE TABLE read_grants (
    reader_id text REFERENCES clients,
    owner_id text REFERENCES clients,
    PRIMARY KEY (reader_id, owner_id)
);
CREATE TABLE rate_buckets (
    client_id text REFERENCES clients,
    bucket text CHECK (bucket IN ('submit', 'read')),
    tokens float8 NOT NULL,
    refilled_at timestamptz NOT NULL,
    PRIMARY KEY (client_id, bucket)
);
CREATE TABLE jobs (
    id uuid PRIMARY KEY,
    client_id text NOT NULL REFERENCES clients,
    state text NOT NULL CHECK (state IN ('QUEUED', 'RUNNING', 'SUCCEEDED', 'FAILED')),
    format text NOT NULL CHECK (format IN ('csv', 'xlsx', 'json')),
    filename text,
    options jsonb NOT NULL,
    correlation_id text NOT NULL,
    idempotency_key text,
    traceparent text,
    tracestate text,
    input_key text NOT NULL,
    input_bytes bigint NOT NULL,
    input_sha256 text NOT NULL,
    output_key text,
    output_bytes bigint,
    output_sha256 text,
    rows bigint,
    schema jsonb,
    error_code text,
    error_message text,
    error_hint text,
    error_line bigint,
    error_column text,
    attempt integer NOT NULL DEFAULT 0,
    lease_until timestamptz,
    worker text,
    command jsonb,
    created_at timestamptz NOT NULL DEFAULT now(),
    queued_at timestamptz NOT NULL DEFAULT now(),
    started_at timestamptz,
    finished_at timestamptz,
    input_deleted_at timestamptz,
    output_deleted_at timestamptz,
    UNIQUE (client_id, idempotency_key)
);
CREATE INDEX queue_age ON jobs (state, queued_at);
CREATE INDEX client_history ON jobs (client_id, id DESC);
CREATE INDEX correlation ON jobs (correlation_id);
CREATE TABLE job_events (
    id bigserial PRIMARY KEY,
    job_id uuid NOT NULL REFERENCES jobs,
    at timestamptz NOT NULL DEFAULT now(),
    type text NOT NULL CHECK (type IN ('received','started','converted','succeeded',
        'failed','requeued','downloaded','expired')),
    attempt integer NOT NULL,
    actor text NOT NULL,
    detail jsonb NOT NULL DEFAULT '{}'
);
CREATE INDEX history ON job_events (job_id, id);
CREATE FUNCTION immutable_history() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'Job events are append-only';
            END
        $$;
CREATE TRIGGER append_only BEFORE UPDATE OR DELETE ON job_events
    FOR EACH ROW EXECUTE FUNCTION immutable_history();
CREATE TABLE outbox (
    id bigserial PRIMARY KEY,
    job_id uuid NOT NULL REFERENCES jobs,
    exchange text NOT NULL,
    routing_key text NOT NULL,
    payload jsonb NOT NULL,
    headers jsonb NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now(),
    available_at timestamptz NOT NULL DEFAULT now(),
    sent_at timestamptz,
    last_error text
);
CREATE INDEX pending ON outbox (id) WHERE sent_at IS NULL;
CREATE INDEX delivery_history ON outbox (job_id, id DESC);
