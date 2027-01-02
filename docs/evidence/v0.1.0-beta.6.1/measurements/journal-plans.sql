\set ON_ERROR_STOP on
CREATE TEMP TABLE deliveries (id integer PRIMARY KEY, campaign_id integer, transition_count integer);
CREATE TEMP TABLE delivery_status_journal (delivery_id integer, campaign_id integer, transition_no integer, occurred_at timestamptz);
CREATE INDEX ON deliveries (campaign_id, id);
CREATE INDEX ON delivery_status_journal (delivery_id, occurred_at);
CREATE INDEX ON delivery_status_journal (campaign_id, occurred_at);
INSERT INTO deliveries
SELECT id, CASE WHEN id <= 1000 THEN 1 ELSE 2 END, 4
FROM generate_series(1, 101000) AS id;
INSERT INTO delivery_status_journal
SELECT id, campaign_id, CASE WHEN n > 0 THEN n END, TIMESTAMPTZ '2026-01-01' + n * interval '1 second'
FROM deliveries CROSS JOIN generate_series(0, 4) AS n WHERE NOT (id % 100 = 0 AND n = 2);
ANALYZE deliveries;
ANALYZE delivery_status_journal;

CREATE TEMP TABLE variants(name text, query text);
INSERT INTO variants VALUES
('current', $sql$
    SELECT delivery.id, delivery.transition_count, journal.max_no,
        delivery.transition_count - coalesce(journal.numbered_count, 0) AS missing
    FROM deliveries AS delivery
    LEFT JOIN (
        SELECT delivery_id, max(transition_no) AS max_no, count(DISTINCT transition_no) AS numbered_count
        FROM delivery_status_journal
        WHERE transition_no IS NOT NULL
        GROUP BY delivery_id
    ) AS journal ON journal.delivery_id = delivery.id
    WHERE delivery.campaign_id = %s
        AND (coalesce(journal.max_no, 0) <> delivery.transition_count
            OR coalesce(journal.numbered_count, 0) <> delivery.transition_count)
    ORDER BY delivery.id
$sql$),
('prefiltered', $sql$
    WITH selected AS MATERIALIZED (SELECT id, transition_count FROM deliveries WHERE campaign_id = %s)
    SELECT delivery.id, delivery.transition_count, journal.max_no,
        delivery.transition_count - coalesce(journal.numbered_count, 0) AS missing
    FROM selected AS delivery
    LEFT JOIN (
        SELECT entry.delivery_id, max(entry.transition_no) AS max_no,
            count(DISTINCT entry.transition_no) AS numbered_count
        FROM selected AS target JOIN delivery_status_journal AS entry ON entry.delivery_id = target.id
        WHERE entry.transition_no IS NOT NULL
        GROUP BY entry.delivery_id
    ) AS journal ON journal.delivery_id = delivery.id
    WHERE coalesce(journal.max_no, 0) <> delivery.transition_count
        OR coalesce(journal.numbered_count, 0) <> delivery.transition_count
    ORDER BY delivery.id
$sql$);

CREATE FUNCTION pg_temp.examine(sql_query text, cid integer)
RETURNS TABLE (elapsed_ms numeric, matching bigint, nodes text) LANGUAGE plpgsql AS $$
DECLARE
    plan jsonb;
BEGIN
    EXECUTE 'EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) ' || format(sql_query,cid) INTO plan;
    RETURN QUERY SELECT (plan->0->>'Execution Time')::numeric,
            (plan->0->'Plan'->>'Actual Rows')::numeric::bigint,
            (SELECT string_agg(node#>>'{}', ', ') FROM jsonb_path_query(plan, '$.**."Node Type"') AS node);
END
$$;
DO $$
DECLARE
    original text := (SELECT query FROM variants WHERE name = 'current');
    proposed text := (SELECT query FROM variants WHERE name = 'prefiltered');
    cid integer;
    mismatches bigint;
BEGIN
    FOREACH cid IN ARRAY ARRAY[1, 2] LOOP
        EXECUTE format('SELECT count(*) FROM (((%1$s) EXCEPT ALL (%2$s)) UNION ALL ((%2$s) EXCEPT ALL (%1$s))) u',
            format(original, cid), format(proposed, cid)) INTO mismatches;
        IF mismatches <> 0 THEN
            RAISE EXCEPTION 'Mismatch campaign %: %', cid, mismatches;
        END IF;
    END LOOP;
END $$;
CREATE TEMP TABLE results AS
SELECT name, campaign_id, iteration, probe.*
FROM variants CROSS JOIN (VALUES (1), (2)) AS campaigns(campaign_id)
CROSS JOIN generate_series(1, 8) AS iterations(iteration)
CROSS JOIN LATERAL pg_temp.examine(query || format(' /* %s */', iteration), campaign_id) AS probe;
SELECT campaign_id, name, min(matching) AS gaps, count(*) AS runs,
    round(percentile_cont(0.5) WITHIN GROUP (ORDER BY elapsed_ms)::numeric, 3) AS p50_ms,
    round(percentile_cont(0.95) WITHIN GROUP (ORDER BY elapsed_ms)::numeric, 3) AS p95_ms
FROM results GROUP BY campaign_id, name ORDER BY campaign_id, name;
SELECT campaign_id, name, matching, nodes FROM results WHERE iteration = 8 ORDER BY campaign_id, name;
