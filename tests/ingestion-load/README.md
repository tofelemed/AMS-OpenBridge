# Ingestion load rig (CHG-454, CPA-DEV-ING-001)

The real `traverse-ingestion-service` image between its own MQTT broker, Kafka and Postgres and a stub loop registry.
Separate from the lab stack (compose project `ingload`, port 15000 on localhost only).

```bash
docker build -t ingload-ingestion:local src/services/ingestion-service
cd tests/ingestion-load
python run.py steady --minutes 30 --bad 0.5      # T-1, T-2, T-4: 600 messages/s, 20 % of them for registered loops
python run.py burst --minutes 4                  # T-3: plus 1,000 messages of an unknown loop every 45 s
python run.py broker-restart --minutes 3         # T-5
python run.py stall                              # T-6: the feed stops for 3 minutes
python run.py kafka-slow --minutes 4             # T-6: Kafka stops for 100 s, the lag alarm must fire
python run.py kafka-freeze --minutes 4           # T-8: Kafka stops for 60 s, no sample may be lost
python run.py kafka-freeze --minutes 15 --pause 720 --outbox 1000   # Kafka away longer than the outbox lasts: one data gap
python run.py steady --loops 1171 --rate 1400 --share 0.84   # T-9: every loop registered
python run.py kill --minutes 3 --clean-session false         # T-10: the process is killed under load
docker compose down -v                           # clean up
```

Each run prints one JSON result. `slots` is the check that matters: one sample per loop per 5 s slot (counted by
`ingest_ts_ms`), no empty slot, event time strictly rising per loop. `cpuStarvedSeconds` is the time the whole service waited for a CPU.
The rig has CPU priority over other containers; a run with a high value measured the PC, not the service, so repeat it. Another image can be measured with `--image`.
