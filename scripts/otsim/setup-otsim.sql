-- CHG-230 - OT test database standing in for the OT IoTDB. LAB ONLY, never shipped.
-- This is IoTDB SQL (CLI / REST nonQuery), NOT Postgres. Creating root.otsim is a lab write: owner approval first.
-- MUST be edited before use: substitute ${OTSIM_READER_PASSWORD} and ${OTSIM_WRITER_PASSWORD} (the file is never run unedited).
-- IoTDB 1.3 statements below: confirm syntax on the lab IoTDB before running.

-- 1. Database. Confirm syntax on the lab IoTDB (1.3: CREATE DATABASE; older: CREATE STORAGE GROUP).
CREATE DATABASE root.otsim;

-- 2. TTL 30 days = 2592000000 ms. Confirm syntax on the lab IoTDB (1.3: SET TTL TO <path> <ms>).
SET TTL TO root.otsim.** 2592000000;

-- 3. Read-only user for the ingestion service.
--    ${OTSIM_READER_PASSWORD} is a variable to substitute; never commit a real password. Confirm syntax on the lab IoTDB.
--    READ_SCHEMA is needed besides READ_DATA: ingestion lists the OT devices with SHOW DEVICES (OtDeviceDirectory), and a
--    reader without schema rights sees no devices (lab drill D0: "Not found on the OT side").
CREATE USER otsim_reader '${OTSIM_READER_PASSWORD}';
GRANT READ_DATA, READ_SCHEMA ON root.otsim.** TO USER otsim_reader;

-- 4. Writer used by seed_otsim.py and the twin (password in env OTSIM_WRITER_PASSWORD). Confirm syntax on the lab IoTDB.
--    WRITE_SCHEMA creates the series (auto-creation of a new device / measurement), WRITE_DATA inserts the points,
--    READ_SCHEMA + READ_DATA let it list and read back what it wrote.
CREATE USER otsim_writer '${OTSIM_WRITER_PASSWORD}';
GRANT WRITE_SCHEMA, WRITE_DATA ON root.otsim.** TO USER otsim_writer;
GRANT READ_SCHEMA, READ_DATA ON root.otsim.** TO USER otsim_writer;
-- seed_otsim.py --cut-gap and its source reads also touch the loop root (lab: root.hdpev2.cpm.**):
-- grant otsim_writer READ_SCHEMA + READ_DATA + WRITE_DATA there only on the lab; confirm syntax on the lab IoTDB.

-- Nanosecond test (--ns): needs timestamp_precision=ns in iotdb-system.properties of a dedicated test instance;
-- it cannot be switched per database.
