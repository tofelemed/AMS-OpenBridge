# Loop types: the lab test plant

Plan item 0.8 of [loop-types-implementation-plan.md](loop-types-implementation-plan.md) (section 7). A repeatable,
simulated plant on the lab with one loop of every structure type plus standalone loops, scripted scenarios with the
result CPA must show after each phase, and a PRM device-diagnostics simulator. LAB ONLY: nothing here ships.

Code: `scripts/sim/looptypes/` (Python 3 + paho-mqtt, already used by the other lab simulators).

| File | What it does |
|---|---|
| `lt_plant.py`, `lt_models.py` | The plant: first-order-plus-dead-time and integrating processes, valves (lag, stiction, stuck, limit), transmitters (noise, failure), CENTUM-style PI controllers |
| `lt_scenarios.py` | The scenarios and their expected results (the table below is generated from it: `python lt_sim.py list --markdown`) |
| `lt_sim.py` | Runs scenarios and publishes the plant like the OT gateway |
| `lt_setup.py` | Registers the LT_ loops, normal modes and structures in CPA through the gateway; `--teardown` removes them |
| `prm_sim.py` | Publishes PRM device-diagnostics rows (change-only, hourly or fast) |
| `lt_verify.py` | Read-only checks: Kafka samples, structure envelopes, IoTDB, registry |
| `test_lt_plant.py` | Offline checks of the CENTUM mode behaviour and the PRM feed rules (`python -m unittest test_lt_plant`) |

## 1. How it is fed (the lab path, nothing new)

```mermaid
flowchart LR
  SIM[lt_sim.py] -->|"OT/HDPE/FCS/class/LT_x/PIDParams/PV,SP,OP,MODE,VP"| MQ[mosquitto-test<br/>host 1886]
  MQ --> ING[traverse-ingestion-service<br/>active MQTT_LOOP_SAMPLES source]
  ING -->|5 s tuples| K[(traverse.cpa.loop.samples.v1)]
  K --> F[Flink CPLM jobs]
  K --> IOT[(IoTDB root.hdpev2.cpm)]
  SET[lt_setup.py] -->|gateway :8081| API[cplm-api]
  API -->|cplm.loop.structure| MD[(traverse.cpa.ams.metadata.updates)]
  PRM[prm_sim.py] -->|"prm/data/lt-relay-1/device_diagnostics"| MQ
```

- MODE is published as the gateway's number: **1 AUT, 2 MAN, 3 CAS, 4 IMAN** (the active data source's `mode_value_map`).
  TRK, O/S, PRD and RCAS have no number yet (DCS input 0.3); the simulator would send the word, which reads "unknown".
- The OT broker stand-in is `ams-mosquitto-test` (compose profile `mqtt-test`). On this lab it publishes **host port
  1886** (1884 belongs to another product's broker). Start it with `docker start ams-mosquitto-test`.
- The PRM simulator uses the same broker by default: it is the broker CPA's ingestion data sources connect to, which is
  how the plant works ("same broker CPA already uses", plan 4.3). The lab **EMQX** cannot take these messages: its
  ACL is deny-by-default and only allows `spBv1.0/#` (`infra/docker/emqx/acl.conf`), and its 1883 is not published to
  the host here. Use `--host/--port` if a PRM-capable broker is added later.
- Credentials: admin password from `infra/docker/.env` (`AUTH_BOOTSTRAP_PASSWORD`, never printed); the test broker
  uses its fixed lab user (`MOSQUITTO_TEST_USER`, default `ams_ingest`). Override with `LT_*` environment variables.

## 2. Start and stop

```powershell
cd scripts\sim\looptypes
docker start ams-mosquitto-test                   # OT broker stand-in (host 1886)
python lt_setup.py --dry-run                      # what would be registered
python lt_setup.py                                # register loops, normal modes, structures (idempotent)
python lt_sim.py list                             # scenarios + expected results
python lt_sim.py run --scenario cascade-closed,cascade-open      # publishes; stops by itself
python lt_sim.py run --scenario baseline --minutes 60            # whole plant, normal operation
python lt_verify.py all --minutes 10              # samples (last 10 min), structure envelopes, IoTDB, registry
python lt_verify.py prm --seconds 60              # listen for PRM rows (start it before prm_sim.py)
python prm_sim.py --mode fast --cycle-s 10        # PRM timeline, one export every 10 s
python lt_setup.py --teardown                     # retire the structures and the LT_ loops
```

- Every run starts the whole plant from a settled steady state; the scenario changes only its own loops after its lead-in
  (60 s unless stated). `--minutes` overrides the duration, `--dry-run` simulates offline at full speed.
- A simulator stops when its scenarios end, or with Ctrl+C. Nothing runs as a service.
- `--extra-signals` also publishes the Phase 5 leaves `VPB` (valve B position, on LT_PIC30320), `SEL` (selected flag, on
  the override pair) and `FF` (feedforward part, on LT_TIC10501). Leave it off until the data source maps them in
  `param_roles` (for example `{"VPB": "vp_b", "SEL": "sel", "FF": "ff"}`); otherwise ingestion dead-letters them as
  unknown parameters. Phase 5 (CHG-356/357): `lt_setup.py` declares these leaves in the Loop Registry (VP_B, SEL, FF) and
  gives the split range its split points, so all five lab structures are confirmed at setup; see
  `loop-types-phase5-design.md`.
- Do not run `ams-sims/sim_ot_gateway_mqtt.py` against the same loops at the same time (it has no LT_ loops, so the two
  can run side by side).

## 3. The loops

All in `hdpe / section_100 / u1001_polymerization_reactor_1` (an existing unit), criticality low, prefix `LT_`.

| Loop | Type | Range | Structure, role | Normal mode | VP | Models (plant example) |
|---|---|---|---|---|---|---|
| LT_FIC10302 | FIC | 0-60 m3/h | standalone | AUT | yes | Hexane feed flow |
| LT_LIC30101 | LIC | 0-100 % | standalone (integrating) | AUT | - | Flash drum level |
| LT_TIC10101 | TIC | 0-150 degC | CASCADE master, output drives slave SP | AUT | - | TIC10101 reactor temperature |
| LT_FIC10102 | FIC | 0-200 m3/h | CASCADE slave | CAS | yes | cooling water flow (like TIC10102) |
| LT_FIC10405 | FIC | 0-50 kg/h | none; SP from outside | CAS | - | FIC10405 hydrogen feed (no master in the list) |
| LT_FIC10401 | FIC | 0-40 t/h | RATIO wild flow | AUT | yes | ethylene feed |
| LT_FIC10403 | FIC | 0-4 t/h | RATIO ratio slave (0.08) | CAS | - | FIC10403 butene feed |
| LT_PIC30320 | PIC | 0-10 barg | SPLIT_RANGE controller (MASTER) | AUT | - | degasser pressure; OP 0-50 % vent B, 50-100 % gas in A |
| LT_PV30320A | PIC | 0-100 % | SPLIT_RANGE valve A block, monitoring off | CAS | - | PV = valve A position |
| LT_PV30320B | PIC | 0-100 % | SPLIT_RANGE valve B block, monitoring off | CAS | - | PV = valve B position |
| LT_FIC10601 | FIC | 0-100 t/h | OVERRIDE candidate (low select) | AUT | yes | recycle gas flow |
| LT_PIC10601 | PIC | 0-10 barg | OVERRIDE candidate (limit 3 barg) | AUT | - | suction pressure limit |
| LT_FIC10501 | FIC | 0-80 t/h | FEEDFORWARD input | AUT | - | slurry feed flow |
| LT_TIC10501 | TIC | 0-200 degC | FEEDFORWARD controlled loop (SLAVE role) | AUT | yes | heater outlet temperature |

Structures created by `lt_setup.py`: the **cascade is CONFIRMED** (admin decides alone) and reaches the engine in
`cplm.loop.structure`. Ratio, split range, override and feedforward are **PROPOSED** only: this version confirms only a
cascade (they need their Phase 5 member signals). The split-range structure model needs each valve as a member loop,
hence the two valve-block loops (CENTUM: the split block's two outputs), registered with monitoring off.

CENTUM behaviour built into the cascade (loop-types-centum-mode-logic.md): slave SP % = master OP % (master output range
= slave SP range); slave out of CAS -> master actual mode IMAN, its output tracks the slave SP; back to CAS -> bumpless,
master returns to its set mode; a loop put in AUT from CAS keeps the last cascade SP; MAN holds the last output.

PRM devices (`prm_sim.py`): LT_TT10101, LT_FT10102, LT_FV10102, LT_FT10302, LT_FV10302, LT_LT30101, LT_FT10405,
LT_FT10401, LT_FT10403, LT_PT30320, LT_PV30320A, LT_PV30320B, LT_FT10601, LT_PT10601, LT_FT10501, LT_TT10501,
LT_TV10501; plus LT_LT30199 (in the device list, never reports) and LT_XT99999 (sent, not in the list).

## 4. Scenarios and expected results

Phase 1 is built (structure foundation, no judgement change); the other columns are what the later phases must show.
Pair the transmitter and valve scenarios with the PRM simulator when testing Phase H2 (for example
`cascade-slave-tx-failed` with `prm_sim.py --scenario set --set LT_FT10102=F`).

| Scenario | Loops | Min | Expected |
|---|---|---|---|
| `baseline`<br>Every loop in its normal mode, healthy | all | 15 | **Phase 1 (built)**: All 14 LT_ loops deliver samples every grid step; modes match the normal modes<br>**after Phase 2**: Cascade closed; no findings caused by structure |
| `standalone-steady`<br>Two standalone loops, healthy | LT_FIC10302, LT_LIC30101 | 10 | **Phase 1 (built)**: Results identical to today (compare with the run before the change)<br>**after Phase 2**: Results identical to today (compare with the run before the change)<br>**after Phase 3**: Results identical to today (compare with the run before the change)<br>**after Phase 4**: Results identical to today (compare with the run before the change) |
| `standalone-sp-step`<br>Set point steps on the standalone flow and level loops | LT_FIC10302, LT_LIC30101 | 12 | **Phase 1 (built)**: Results identical to today (compare with the run before the change)<br>**after Phase 3**: Servo events captured as today<br>**after Phase 4**: Results identical to today (compare with the run before the change) |
| `standalone-valve-sticky`<br>Sticking valve on the standalone flow loop | LT_FIC10302 | 15 | **Phase 1 (built)**: Results identical to today (compare with the run before the change)<br>**after Phase 2**: Valve finding exactly as today<br>**after Phase 4**: Results identical to today (compare with the run before the change) |
| `cascade-closed`<br>Cascade closed, healthy (slave CAS, master AUT) | LT_TIC10101, LT_FIC10102 | 10 | **Phase 1 (built)**: MODE codes as sent (1 AUT, 2 MAN, 3 CAS, 4 IMAN); both samples carry cplm.loop.structure; results as today<br>**after Phase 2**: Cascade state Closed; both loops judged; no pair findings<br>**after Phase 3**: Master set-point steps give outer events (path SLAVE_SP_TO_PV) with both modes stored; slave events inner; pair record with the speed ratio from the two models well above 3 (GET /structures/{id}/response)<br>**after Phase 4**: The pair counts once in KPIs and Loop Events; drill-downs list both loops |
| `cascade-open`<br>Slave put in AUT: cascade open, master drops to IMAN and tracks the slave SP | LT_TIC10101, LT_FIC10102 | 10 | **Phase 1 (built)**: Slave MODE 1, master MODE 4 from the change; master OP equals the slave SP (in %); results as today<br>**after Phase 2**: Cascade state Open; master 'waiting for slave' (not judged); slave 'not in normal mode'<br>**after Phase 3**: A master event open at the change is censored CASCADE_NOT_CLOSED; no master events while open; the slave is captured in AUT as before, its events store partner mode IMAN<br>**after Phase 4**: 'Cascade open' KPI counts the open time; one event for the pair, not two |
| `cascade-slave-man`<br>Slave put in MAN: cascade open, one problem (the slave's) | LT_TIC10101, LT_FIC10102 | 10 | **Phase 1 (built)**: Slave MODE 2, master MODE 4 from the change; results as today<br>**after Phase 2**: Cascade state 'Open, slave in manual'; one problem, the slave's; master not blamed<br>**after Phase 3**: No response events on either loop while the slave is in MAN (master not closed, slave not automatic)<br>**after Phase 4**: The pair counts once in KPIs and Loop Events; drill-downs list both loops |
| `cascade-master-man`<br>Master put in MAN, slave stays in CAS and follows the operator's value | LT_TIC10101, LT_FIC10102 | 10 | **Phase 1 (built)**: Master MODE 2, slave MODE 3; slave SP steps with the operator's output at 4 min; results as today<br>**after Phase 2**: Cascade state 'Master in manual'; slave judged as following; master shown as in manual<br>**after Phase 3**: No master events (not in automatic); the slave's set-point step at 4 min is a CASCADE_SP_STEP (reference REMOTE, partner mode MAN)<br>**after Phase 4**: The pair counts once in KPIs and Loop Events; drill-downs list both loops |
| `cascade-slave-sticky`<br>Sticking slave valve (stick-slip: sticks 8 %, jumps 3 %; VP lags OP) | LT_TIC10101, LT_FIC10102 | 15 | **Phase 1 (built)**: MODE codes as sent (1 AUT, 2 MAN, 3 CAS, 4 IMAN); both samples carry cplm.loop.structure; results as today<br>**after Phase 2**: Cause 'slave valve'; master 'affected'; the problem counted once<br>**after Phase 4**: One event on the slave, linked to the master; KPI counts one problem |
| `cascade-slave-at-limit`<br>Slave valve at its limit (cooling water supply drops, slave OP pinned at 100 %) | LT_TIC10101, LT_FIC10102 | 10 | **Phase 1 (built)**: MODE codes as sent (1 AUT, 2 MAN, 3 CAS, 4 IMAN); both samples carry cplm.loop.structure; results as today<br>**after Phase 2**: Cause 'slave at limit'; master 'affected' (cannot reach its SP), not blamed for tuning<br>**after Phase 4**: The pair counts once in KPIs and Loop Events; drill-downs list both loops |
| `cascade-master-tuning`<br>Master badly tuned (oscillates), slave follows well | LT_TIC10101, LT_FIC10102 | 20 | **Phase 1 (built)**: MODE codes as sent (1 AUT, 2 MAN, 3 CAS, 4 IMAN); both samples carry cplm.loop.structure; results as today<br>**after Phase 2**: Cause 'master tuning'; slave judged healthy<br>**after Phase 3**: Outer model shows the oscillation; inner model unchanged<br>**after Phase 4**: The pair counts once in KPIs and Loop Events; drill-downs list both loops |
| `cascade-speed-close`<br>Slave too slow: speed ratio master / slave at or below 3 | LT_TIC10101, LT_FIC10102 | 20 | **Phase 1 (built)**: MODE codes as sent (1 AUT, 2 MAN, 3 CAS, 4 IMAN); both samples carry cplm.loop.structure; results as today<br>**after Phase 2**: Cause 'too close in speed' on the pair<br>**after Phase 3**: Speed ratio from the inner and outer models <= 3<br>**after Phase 4**: The pair counts once in KPIs and Loop Events; drill-downs list both loops |
| `cascade-slave-tx-failed`<br>Slave PV transmitter failed (value frozen, quality BAD) | LT_TIC10101, LT_FIC10102 | 10 | **Phase 1 (built)**: Slave PV quality BAD and frozen from the change; results as today (data-quality exclusion)<br>**after Phase 2**: Slave excluded for data quality; no tuning or valve cause on either loop<br>**after Phase 4**: The pair counts once in KPIs and Loop Events; drill-downs list both loops<br>**after Phase H2**: Instrument cause on the slave (with PRM device LT_FT10102 in F); master 'limited' |
| `extsp-normal`<br>Hydrogen feed in CAS following an outside set point | LT_FIC10405 | 10 | **Phase 1 (built)**: MODE 3 (CAS); normalMode CAS on the sample; no memberships<br>**after Phase 2**: Judged as a single loop; CAS counts as normal operation; no pair judgement |
| `extsp-operator-aut`<br>Operator takes the hydrogen feed set point over (AUT) | LT_FIC10405 | 10 | **Phase 1 (built)**: MODE 1 from the change; results as today<br>**after Phase 2**: 'Not in normal mode' (normal is CAS); no pair claim<br>**after Phase 4**: Off-normal time counted for this loop only |
| `ratio-normal`<br>Butene follows ethylene at ratio 0.08 | LT_FIC10401, LT_FIC10403 | 10 | **Phase 1 (built)**: Wild flow MODE 1, ratio slave MODE 3; ratio structure PROPOSED only (not sent to the engine)<br>**after Phase 5**: Ratio slave judged on following the ratio; wild flow judged as a single loop |
| `ratio-wild-near-zero`<br>Wild flow (ethylene) cut to near zero | LT_FIC10401, LT_FIC10403 | 10 | **Phase 1 (built)**: Ratio slave SP falls to about 0.03 t/h; results as today<br>**after Phase 5**: No ratio-error finding while the wild flow is near zero |
| `split-normal`<br>Pressure on valve A (gas in), vent B closed | LT_PIC30320, LT_PV30320A, LT_PV30320B | 10 | **Phase 1 (built)**: Controller and both valve blocks (MODE 3) deliver; split structure PROPOSED only<br>**after Phase 5**: Controller judged; per-valve checks on A |
| `split-at-split-point`<br>Controller output sits at the split point (50 %) | LT_PIC30320, LT_PV30320A, LT_PV30320B | 12 | **Phase 1 (built)**: Controller OP hovers around 50 %, both valves near closed; results as today<br>**after Phase 5**: Not 'at limit'; per-valve checks see each valve near its closed end |
| `split-valve-b-stuck`<br>Vent valve B stuck while venting, then the load rises | LT_PIC30320, LT_PV30320A, LT_PV30320B | 15 | **Phase 1 (built)**: Valve B position frozen; controller OP saturates low; results as today<br>**after Phase 5**: Valve finding names valve B (per-valve check), not valve A |
| `override-normal`<br>Flow controller selected, pressure limit not selected | LT_FIC10601, LT_PIC10601 | 10 | **Phase 1 (built)**: Both loops MODE 1; override structure PROPOSED only<br>**after Phase 5**: Pressure loop (not selected): no control, tuning or valve finding |
| `override-constraint`<br>Flow set point raised until the pressure limit takes over | LT_FIC10601, LT_PIC10601 | 15 | **Phase 1 (built)**: Selected loop changes from flow to pressure (SEL leaf when --extra-signals); results as today<br>**after Phase 5**: While not selected the flow loop is not judged; the pressure loop is |
| `ff-step`<br>Feed flow step with feedforward on | LT_FIC10501, LT_TIC10501 | 12 | **Phase 1 (built)**: Temperature OP jumps with the feed; PV barely moves; results as today<br>**after Phase 5**: No 'excessive effort' on the temperature loop for the feedforward move |
| `ff-off-step`<br>Same feed step with feedforward switched off (reference) | LT_FIC10501, LT_TIC10501 | 12 | **Phase 1 (built)**: Temperature PV dips clearly before the PI recovers; results as today<br>**after Phase 5**: Judged as a feedback loop (the reference for ff-step) |

### PRM simulator: the timeline (`prm_sim.py`, default)

| Export | Rows | Checks (Phase H1 / H2) |
|---|---|---|
| 1 | OK on LT_TT10101, LT_FT10102, LT_FV10102, LT_FT10302, LT_FT10403, LT_PV30320B; M on LT_FV10302; S on LT_PT30320; C on LT_FT10401 | states shown with "since"; M = note only, S = limited, C = not used for learning |
| 2 | LT_FT10102 F (code 50); LT_FT10403 code 30 (labelled F) | F = measurement not valid; code 30 = keep the last real state + "No comm", never F |
| 3 | LT_FT10403 F (code 50, the real failure after no-comm); LT_FT10401 OK; LT_FT10102 duplicate `event_id`; LT_XT99999 F | the real F is not hidden by the earlier code 30; duplicate dropped; unknown tag listed, not dropped |
| 4 | LT_FT10102 OK; LT_PV30320B F (valve travel deviation); LT_FV10302 OK | a cleared fault clears; positioner F counts |
| 5 | LT_FT10403 OK; LT_PT30320 OK; LT_PV30320B OK | |
| never | LT_LT30199 | shown "not checked" |

Every row: `ts_start` is Tehran local time labelled Z (CPA corrects by 3 h 30 min), `ts_end` "", `active_flag` false,
`source_vendor` "Yokogawa PRM", `source_code` 0. Change-only: an unchanged device sends nothing, at most one row per
device per export. `--mode realistic` exports once an hour (just after the hour), `--mode fast --cycle-s N` every N s.
`--scenario random` is a change-only random walk; `--scenario set --set TAG=STATE` sends single rows now.

## 5. Proven on the lab (18 Dec 2026)

| Check | Result |
|---|---|
| `lt_setup.py` | 14 loops activated, normal modes set, cascade CONFIRMED, ratio / split range / override / feedforward PROPOSED; a second run changes nothing |
| `cascade-closed` then `cascade-open`, 4 min each | `traverse.cpa.loop.samples.v1`: 86 tuples per LT_ loop (5 s grid); LT_TIC10101 modes AUT -> IMAN, LT_FIC10102 CAS -> AUT at the event; master OP 59.68 % = slave SP 119.37 / 200 m3/h; all quality GOOD |
| IoTDB `root.hdpev2.cpm.LT_*` | last rows for all 14 loops, the same values and modes |
| `traverse.cpa.ams.metadata.updates` | `cplm.loop.structure` for all 14 loops: normal modes as set; memberships only on the confirmed cascade pair |
| `prm_sim.py --mode fast` | 21 rows on `prm/data/lt-relay-1/device_diagnostics`, all received by a subscriber, incl. the duplicate `event_id` and the unknown tag |

Lab notes: use `127.0.0.1`, not `localhost` (on the lab PC every `localhost` call first tries `::1` and stalls ~21 s);
the Kafka checks read through the host listener `127.0.0.1:9093` with confluent-kafka in assign mode, because a
console-consumer group join can take minutes on a busy lab. The loops stay registered; remove them with
`python lt_setup.py --teardown`.
