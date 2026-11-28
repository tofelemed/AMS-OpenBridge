-- CHG-230 - export each loop's MQTT fcs level for --fcs-csv. READ-ONLY (a SELECT).
-- Run against the lab Postgres database traverse_ingestion (host port 5436), password from the env, never echoed:
--   PGPASSWORD="$LAB_PG_PASSWORD" psql -h 127.0.0.1 -p 5436 -U <user> -d traverse_ingestion -A -F ',' -t \
--     -f scripts/otsim/export-fcs.sql -o fcs.csv
-- ingestion.loop_state.source_fcs is the fcs the loop was last seen with on OT/HDPE/{fcs}/{cls}/{loop}/PIDParams/{item}.
SELECT 'loop_id', 'fcs'
UNION ALL
(SELECT DISTINCT ON (loop_id) loop_id, source_fcs
   FROM ingestion.loop_state
  WHERE source_fcs IS NOT NULL AND source_fcs <> ''
  ORDER BY loop_id, updated_at DESC);
