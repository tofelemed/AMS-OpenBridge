"""CHG-248 (v2.10.2, DEF-6): the edge node's plant log levels, and the log cap of every plant container.

    python -m pytest migration/deploy/test_plant_logging.py -q

The edge-node image carries tahu-core 1.0.7's logback.xml (root TRACE). The plant overlay mounts
infra/docker/sparkplug-logback-plant.xml and selects it with -Dlogback.configurationFile (no image rebuild);
the next image ships its own logback.xml and drops tahu's from the shaded jar.
"""
from __future__ import annotations

import re
import xml.etree.ElementTree as ET          # repo files only (trusted input)
from pathlib import Path

import yaml

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
OVERLAY = HERE / "docker-compose.marun.yml"
BASE = REPO / "infra/docker/docker-compose.yml"
PLANT_LOGBACK = REPO / "infra/docker/sparkplug-logback-plant.xml"
EDGE = REPO / "src/services/sparkplug-edge-node"
MOUNT = "./sparkplug-logback-plant.xml:/app/logback-plant.xml:ro"
PROP = "-Dlogback.configurationFile=/app/logback-plant.xml"
POM_NS = {"m": "http://maven.apache.org/POM/4.0.0"}


class _ComposeLoader(yaml.SafeLoader):
    """SafeLoader that reads Compose's !override / !reset tags (v2.24+) as plain values."""


def _plain(loader: yaml.SafeLoader, node: yaml.Node):
    if isinstance(node, yaml.MappingNode):
        return loader.construct_mapping(node, deep=True)
    if isinstance(node, yaml.SequenceNode):
        return loader.construct_sequence(node, deep=True)
    return loader.construct_scalar(node)


for _t in ("!override", "!reset"):
    _ComposeLoader.add_constructor(_t, _plain)


def compose(path: Path) -> dict:
    # the base file's box-drawing comments are double-encoded (C1 control characters), which PyYAML refuses;
    # they sit in comments only, so dropping them changes no value
    text = re.sub("[\u0080-\u009f]", "", path.read_text(encoding="utf-8"))
    return yaml.load(text, Loader=_ComposeLoader)      # a SafeLoader subclass: no Python object tags


def test_the_overlay_mounts_the_plant_logback_file_and_selects_it():
    svc = compose(OVERLAY)["services"]["sparkplug-edge-node"]
    assert MOUNT in svc["volumes"]
    assert PROP in str(svc["environment"]["JAVA_TOOL_OPTIONS"]).split()
    # the property names the path the file is mounted at
    assert MOUNT.split(":")[1] == PROP.split("=", 1)[1]
    # relative to the compose project directory infra/docker (deploy.sh --project-directory)
    assert (REPO / "infra/docker" / MOUNT.split(":")[0]).resolve() == PLANT_LOGBACK.resolve()
    assert PLANT_LOGBACK.is_file()


def test_nothing_else_sets_java_tool_options_for_the_edge_node():
    # the overlay's value would replace it, not add to it
    base = compose(BASE)["services"]["sparkplug-edge-node"]
    assert "JAVA_TOOL_OPTIONS" not in (base.get("environment") or {})
    assert "JAVA_TOOL_OPTIONS" not in (EDGE / "Dockerfile").read_text(encoding="utf-8")


def _assert_quiet(path: Path) -> None:
    root = ET.parse(path).getroot()
    levels: dict[str, str] = {}
    for el in root.iter():
        if el.tag in ("logger", "root"):
            levels["ROOT" if el.tag == "root" else el.get("name", "")] = (el.get("level") or "").upper()
        if el.tag == "level":                                    # <level value="..."/> form
            assert (el.get("value") or "").upper() not in ("TRACE", "DEBUG", "ALL"), path
    assert not any(v in ("TRACE", "DEBUG", "ALL") for v in levels.values()), levels
    assert not any("${" in v for v in levels.values()), "fixed names only: an unknown level maps to DEBUG in logback 1.2"
    assert levels["ROOT"] == "INFO"
    for name in ("org.apache.kafka", "org.eclipse.tahu", "redis.clients"):
        assert levels[name] == "WARN", name
    # console only: docker's json-file cap bounds the stream, nothing writes inside the container
    assert [a.get("class") for a in root.iter("appender")] == ["ch.qos.logback.core.ConsoleAppender"]
    assert root.find("root/appender-ref").get("ref") == "STDOUT"


def test_the_plant_logback_file_has_no_trace_or_debug_and_kafka_at_warn():
    _assert_quiet(PLANT_LOGBACK)


def test_the_next_edge_node_image_ships_its_own_quiet_logback_xml():
    _assert_quiet(EDGE / "src/main/resources/logback.xml")


def test_the_shaded_jar_leaves_out_tahus_logback_xml_and_slf4j_simple_is_gone():
    pom = ET.parse(EDGE / "pom.xml").getroot()
    deps = [d.findtext("m:artifactId", namespaces=POM_NS) for d in pom.findall("m:dependencies/m:dependency", POM_NS)]
    assert "tahu-core" in deps                 # brings logback-classic 1.2.11 + slf4j-api 1.7.32, the real backend
    assert "slf4j-simple" not in deps          # dead with slf4j-api 1.7.x; a reorder could have flipped the binding
    shade = [p for p in pom.iter("{%s}plugin" % POM_NS["m"])
             if p.findtext("m:artifactId", namespaces=POM_NS) == "maven-shade-plugin"]
    assert len(shade) == 1
    tahu = [f for f in shade[0].iter("{%s}filter" % POM_NS["m"])
            if f.findtext("m:artifact", namespaces=POM_NS) == "org.eclipse.tahu:tahu-core"]
    assert len(tahu) == 1
    assert "logback.xml" in [e.text for e in tahu[0].findall("m:excludes/m:exclude", POM_NS)]


def _plant_services() -> dict[str, dict | None]:
    """Services the plant starts (--profile cpa, plus cpa-ams-api), with their merged logging block."""
    base, over = compose(BASE)["services"], compose(OVERLAY)["services"]
    out: dict[str, dict | None] = {}
    for name in sorted(set(base) | set(over)):
        b, o = base.get(name) or {}, over.get(name) or {}
        profiles = o.get("profiles", b.get("profiles"))
        if profiles and not set(profiles) & {"cpa", "cpa-ams-api"}:
            continue
        out[name] = o["logging"] if "logging" in o else b.get("logging")
    return out


def test_every_plant_service_keeps_the_json_file_10m_x_3_cap():
    svcs = _plant_services()
    assert {"sparkplug-edge-node", "cplm-api", "flink-taskmanager", "gateway", "iotdb"} <= set(svcs)
    for name, logging in svcs.items():
        assert logging and logging.get("driver") == "json-file", f"{name}: no json-file logging"
        opts = logging.get("options") or {}
        assert opts.get("max-size") == "10m" and str(opts.get("max-file")) == "3", f"{name}: {opts}"
