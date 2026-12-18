"""Loop-types lab test plant (plan item 0.8): shared settings, lab credentials, gateway calls and the OT envelope.

LAB ONLY, never shipped. Credentials come from the process environment first, then from the lab env file
(infra/docker/.env of the main checkout). Values are never printed: callers print only where a value came from.

Transport (the same path the lab uses today, nothing new):
  OT gateway stand-in  -> mosquitto-test (host 1886, in-network mqtt://mosquitto-test:1883)
                       -> traverse-ingestion-service (active MQTT_LOOP_SAMPLES data source, mode map 1 AUT 2 MAN 3 CAS 4 IMAN)
                       -> Kafka traverse.cpa.loop.samples.v1 -> Flink CPLM jobs / RawLoopIotDbConsumer (IoTDB root.hdpev2.cpm)
"""
from __future__ import annotations

import json
import os
import urllib.error
import urllib.request
from datetime import datetime, timedelta, timezone

HERE = os.path.dirname(os.path.abspath(__file__))
ENV_FILES = [
    os.environ.get("LT_LAB_ENV_FILE", ""),
    os.path.normpath(os.path.join(HERE, "..", "..", "..", "infra", "docker", ".env")),
    "D:/HMI_Project_Usama/AMS-open/infra/docker/.env",
]

# 127.0.0.1, not localhost: on the lab PC "localhost" tries ::1 first and every call stalls about 21 s
GATEWAY = os.environ.get("LT_GATEWAY", "http://127.0.0.1:8081")

# OT broker stand-in. The compose default is host 1884, but on this lab 1884 belongs to another product's broker and the
# existing ams-mosquitto-test container publishes host port 1886 (see memory/trend-live-updates notes). Override with
# LT_MQTT_HOST / LT_MQTT_PORT. The test broker's user is a fixed lab default (compose MOSQUITTO_TEST_USER/PASSWORD).
MQTT_HOST = os.environ.get("LT_MQTT_HOST", "127.0.0.1")
MQTT_PORT = int(os.environ.get("LT_MQTT_PORT", "1886"))
MQTT_USER_KEYS = ("LT_MQTT_USERNAME", "MOSQUITTO_TEST_USER")
MQTT_PASS_KEYS = ("LT_MQTT_PASSWORD", "MOSQUITTO_TEST_PASSWORD")
MQTT_DEFAULT_USER, MQTT_DEFAULT_PASS = "ams_ingest", "ams-ingest-test"

SITE = "HDPE"                 # topic level 2, as the plant gateway sends it
TEHRAN = timedelta(hours=3, minutes=30)

# CENTUM mode words -> the numbers the plant gateway sends (ingestion mode_value_map 1 AUT, 2 MAN, 3 CAS, 4 IMAN).
# TRK, O/S, PRD and RCAS have no number yet (DCS input 0.3): publishing them sends the word itself, which the
# ingestion passes through unmapped and the engine reads as "unknown" (never a false finding).
MODE_CODES = {"AUT": 1.0, "MAN": 2.0, "CAS": 3.0, "IMAN": 4.0}


# ── settings and credentials ─────────────────────────────────────────────────

def _read_env_file(path: str) -> dict:
    out = {}
    try:
        with open(path, encoding="utf-8-sig") as f:
            for line in f:
                line = line.strip()
                if not line or line.startswith("#") or "=" not in line:
                    continue
                key, _, val = line.partition("=")
                key = key.strip().removeprefix("export ").strip()
                val = val.strip()
                if len(val) >= 2 and val[0] == val[-1] and val[0] in "'\"":
                    val = val[1:-1]
                out[key] = val
    except OSError:
        pass
    return out


def lookup(names, default=None):
    """(value, where-it-came-from). Never print the value."""
    names = [names] if isinstance(names, str) else list(names)
    for n in names:
        if os.environ.get(n):
            return os.environ[n], f"environment {n}"
    for path in [p for p in ENV_FILES if p]:
        vals = _read_env_file(path)
        for n in names:
            if vals.get(n):
                return vals[n], f"{path} {n}"
    return default, ("built-in lab default" if default is not None else "not set")


def mqtt_credentials():
    user, _ = lookup(MQTT_USER_KEYS, MQTT_DEFAULT_USER)
    password, src = lookup(MQTT_PASS_KEYS, MQTT_DEFAULT_PASS)
    return user, password, src


# ── gateway ──────────────────────────────────────────────────────────────────

class Api:
    """Minimal JSON client for the API gateway (stdlib only). Login as admin with AUTH_BOOTSTRAP_PASSWORD."""

    def __init__(self, base=GATEWAY):
        self.base = base.rstrip("/")
        self.token = None

    def login(self, username=None):
        user, _ = lookup(("LT_ADMIN_USERNAME",), "admin")
        user = username or user
        password, src = lookup(("LT_ADMIN_PASSWORD", "AUTH_BOOTSTRAP_PASSWORD"))
        if not password:
            raise SystemExit("No admin password: set LT_ADMIN_PASSWORD or AUTH_BOOTSTRAP_PASSWORD in infra/docker/.env")
        status, body = self.call("POST", "/api/auth/login", {"username": user, "password": password}, auth=False)
        token = (body or {}).get("token") or (body or {}).get("accessToken") if isinstance(body, dict) else None
        if status != 200 or not token:
            raise SystemExit(f"Login as '{user}' failed (HTTP {status}); password from {src}")
        self.token = token
        return user

    def call(self, method, path, body=None, auth=True, timeout=60):
        data = None if body is None else json.dumps(body).encode("utf-8")
        req = urllib.request.Request(self.base + path, data=data, method=method)
        req.add_header("Accept", "application/json")
        if data is not None:
            req.add_header("Content-Type", "application/json")
        if auth and self.token:
            req.add_header("Authorization", "Bearer " + self.token)
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                return resp.status, _json(resp.read())
        except urllib.error.HTTPError as e:
            return e.code, _json(e.read())
        except (urllib.error.URLError, TimeoutError, ConnectionError) as e:
            return 0, {"error": "UNREACHABLE", "message": str(e)}


def _json(raw: bytes):
    if not raw:
        return None
    try:
        return json.loads(raw.decode("utf-8"))
    except (ValueError, UnicodeDecodeError):
        return {"raw": raw[:300].decode("utf-8", "replace")}


# ── OT envelope (the plant gateway's message, docs/ot-data-integration/08 §1.3) ──

def utc_iso(t: datetime | None = None) -> str:
    t = t or datetime.now(timezone.utc)
    return t.astimezone(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def ot_topic(fcs: str, cls: str, loop: str, item: str) -> str:
    return f"OT/{SITE}/{fcs}/{cls}/{loop}/PIDParams/{item}"


def ot_envelope(fcs, cls, loop, item, value, unit="", quality="GOOD", ts: datetime | None = None) -> str:
    return json.dumps({
        "value": value, "unit": unit, "quality": quality, "ts": utc_iso(ts),
        "source": "opc_ua", "seq": 0,
        "device": loop, "area": fcs, "line": cls, "enterprise": "",
        "site": SITE, "process_unit": cls, "equipment": loop, "item": item,
    })


def mode_value(word: str):
    """The number the gateway sends for a CENTUM mode word, or the word itself when it has no number."""
    return MODE_CODES.get(word, word)


def mqtt_connect(client_id: str, host=None, port=None):
    """paho client connected to the OT broker stand-in (paho-mqtt is already used by the existing lab sims)."""
    import warnings
    warnings.filterwarnings("ignore", category=DeprecationWarning)
    import paho.mqtt.client as mqtt
    user, password, _ = mqtt_credentials()
    try:
        client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION1, client_id=client_id)
    except AttributeError:          # paho < 2
        client = mqtt.Client(client_id=client_id)
    client.username_pw_set(user, password)
    client.connect(host or MQTT_HOST, port or MQTT_PORT, keepalive=30)
    client.loop_start()
    return client
