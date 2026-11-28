-- CHG-230 - export the lab's registered loops for seed_otsim.py --layout synthetic --loops-csv. READ-ONLY (a SELECT).
-- Run against the lab Postgres database traverse_cplm (host port 5436), password from the env, never echoed:
--   PGPASSWORD="$LAB_PG_PASSWORD" psql -h 127.0.0.1 -p 5436 -U <user> -d traverse_cplm -A -F ',' -t \
--     -f scripts/otsim/export-loops.sql -o loops.csv        (the header row is part of the output)
-- Columns: loop_id, fcs, cls, unit, type. cls is the MQTT class level (Flow Pressure Level Temperature, the same
-- mapping as TYPE_CLASS in scripts/sim/loop_step_sim.py). fcs is NOT in this database: it is left empty here and comes
-- from export-fcs.sql (ingestion database) via --fcs-csv; a loop with no fcs there uses its own loop id, exactly like
-- loop_step_sim.py does (fcs = loop).
-- The unit is OUR registry's unit; edit this column first if the scenario needs plant-style names (U100_PowderProduction).
SELECT 'loop_id' AS loop_id, 'fcs' AS fcs, 'cls' AS cls, 'unit' AS unit, 'type' AS type
UNION ALL
(SELECT loop_id, '',
        CASE loop_type WHEN 'FIC' THEN 'Flow' WHEN 'LIC' THEN 'Level' WHEN 'TIC' THEN 'Temperature'
                       WHEN 'PIC' THEN 'Pressure' WHEN 'PIC_GAS' THEN 'Pressure' WHEN 'PIC_VAPOUR' THEN 'Pressure'
                       ELSE '' END,
        COALESCE(unit, ''), loop_type
   FROM cpm.loop_registry
  WHERE is_active
  ORDER BY loop_id);

-- mode_value_map (optional): the numeric mode codes live in the ingestion data source, database traverse_ingestion:
--   SELECT profile_config->'loop_ingest'->'mode_value_map' FROM ingestion.data_source_configs WHERE is_active;
-- Turn it into a CSV mode_text,code (e.g. AUT,1 / MAN,2 / CAS,3) and pass it with --mode-map.
-- Without it the seeder uses AUT=1, MAN=2, CAS=3 (documented default).
