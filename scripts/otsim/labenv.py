"""CHG-237 (task 6.1c) - lab settings and credentials for the OT twin and the drill harness (LAB ONLY, never shipped).

A value comes from the process environment first, then from the lab's env file (infra/docker/.env of the main
checkout, never printed). Callers print only WHERE a credential came from, never the value.
"""
from __future__ import annotations

import os

DEFAULT_ENV_FILE = os.environ.get("OTSIM_LAB_ENV_FILE", "D:/HMI_Project_Usama/AMS-open/infra/docker/.env")


def read_env_file(path: str) -> dict:
    """KEY=VALUE lines; comments, blank lines and 'export ' prefixes are ignored; surrounding quotes stripped."""
    out = {}
    try:
        with open(path, encoding="utf-8-sig") as f:
            for line in f:
                line = line.strip()
                if not line or line.startswith("#") or "=" not in line:
                    continue
                key, _, val = line.partition("=")
                key = key.strip()
                if key.startswith("export "):
                    key = key[7:].strip()
                val = val.strip()
                if len(val) >= 2 and val[0] == val[-1] and val[0] in "'\"":
                    val = val[1:-1]
                out[key] = val
    except OSError:
        pass
    return out


def lookup(names, env_file: str | None = DEFAULT_ENV_FILE, default: str | None = None) -> tuple[str | None, str]:
    """(value, source) for the first of `names` set in the environment, else in the env file, else (default, ...)."""
    names = [names] if isinstance(names, str) else list(names)
    for n in names:
        if os.environ.get(n):
            return os.environ[n], f"environment {n}"
    file_vals = read_env_file(env_file) if env_file else {}
    for n in names:
        if file_vals.get(n):
            return file_vals[n], f"{os.path.basename(env_file)} {n}"
    return default, "built-in default" if default is not None else "not set"
