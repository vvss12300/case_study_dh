-- =============================================================================
-- Lakebase (managed Postgres) schema read by the Insights API.
--
-- Writers:
--   campaign_minute / campaign_hour  <- Spark Structured Streaming job 4 (Roll ups), idempotent upsert
--   campaign_day                     <- nightly Lakeflow reconcile job (exact, T+1 by 09:00 tenant time)
--   campaigns                        <- catalog CDC
--   tenant_config / reconcile_status <- control plane / reconcile job
-- Reader:
--   insights_api role, on read replicas, under row-level security.
--
-- Primary keys are (tenant_id, campaign_id, metric, time) so every API read is a short key-range scan.
-- `metric` is 'click' | 'impression' | 'click_to_basket', so all three endpoints share one table per tier.
-- `hll` uses the format of HyperLogLog.ToBytes(): [version=1][precision][2^p registers].
-- =============================================================================

CREATE TABLE IF NOT EXISTS tenant_config (
    tenant_id     text PRIMARY KEY,
    display_name  text        NOT NULL,
    time_zone     text        NOT NULL,          -- IANA id, e.g. 'Europe/London'
    tier          text        NOT NULL DEFAULT 'pool' CHECK (tier IN ('pool', 'bridge', 'silo')),
    created_at    timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS reconcile_status (
    tenant_id       text PRIMARY KEY REFERENCES tenant_config (tenant_id),
    last_final_day  date        NOT NULL,         -- "F": last day with exact final rows
    updated_at      timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS campaigns (
    tenant_id    text NOT NULL REFERENCES tenant_config (tenant_id),
    campaign_id  text NOT NULL,
    name         text,
    PRIMARY KEY (tenant_id, campaign_id)
);

-- Kept 48 hours (drop partitions older than that).
CREATE TABLE IF NOT EXISTS campaign_minute (
    tenant_id    text        NOT NULL,
    campaign_id  text        NOT NULL,
    metric       text        NOT NULL,
    minute       timestamptz NOT NULL,
    hll          bytea       NOT NULL,
    events       bigint      NOT NULL,
    updated_at   timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, campaign_id, metric, minute)
) PARTITION BY RANGE (minute);

-- Kept 35 days.
CREATE TABLE IF NOT EXISTS campaign_hour (
    tenant_id    text        NOT NULL,
    campaign_id  text        NOT NULL,
    metric       text        NOT NULL,
    hour         timestamptz NOT NULL,
    hll          bytea       NOT NULL,
    events       bigint      NOT NULL,
    updated_at   timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, campaign_id, metric, hour)
) PARTITION BY RANGE (hour);

-- Kept 13 months. `day` is the tenant-local date; day_start_utc is its local midnight in UTC.
CREATE TABLE IF NOT EXISTS campaign_day (
    tenant_id      text        NOT NULL,
    campaign_id    text        NOT NULL,
    metric         text        NOT NULL,
    day            date        NOT NULL,
    day_start_utc  timestamptz NOT NULL,
    bitmap         bytea       NOT NULL,          -- exact customer set (Roaring in production)
    hll            bytea       NOT NULL,          -- kept so mixed ranges can merge with live rows
    uniques        bigint      NOT NULL,
    events         bigint      NOT NULL,
    updated_at     timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, campaign_id, metric, day)
) PARTITION BY RANGE (day);

-- -----------------------------------------------------------------------------
-- Row-level security: the second tenant check. The API sets app.tenant_id per
-- transaction (set_config(..., is_local => true)) from the JWT; policies filter on it.
-- -----------------------------------------------------------------------------
DO $$
DECLARE t text;
BEGIN
    FOREACH t IN ARRAY ARRAY['tenant_config', 'reconcile_status', 'campaigns',
                             'campaign_minute', 'campaign_hour', 'campaign_day']
    LOOP
        EXECUTE format('ALTER TABLE %I ENABLE ROW LEVEL SECURITY', t);
        EXECUTE format('ALTER TABLE %I FORCE ROW LEVEL SECURITY', t);
        EXECUTE format('DROP POLICY IF EXISTS tenant_isolation ON %I', t);
        EXECUTE format($p$CREATE POLICY tenant_isolation ON %I
                          USING (tenant_id = current_setting('app.tenant_id', true))$p$, t);
    END LOOP;
END $$;

-- Read-only role for the API (connects to replicas).
DO $$ BEGIN
    CREATE ROLE insights_api LOGIN;
EXCEPTION WHEN duplicate_object THEN NULL; END $$;

GRANT SELECT ON tenant_config, reconcile_status, campaigns,
                campaign_minute, campaign_hour, campaign_day TO insights_api;
