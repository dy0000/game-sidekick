"""Run the CoopBridge/v1 contract against a live loopback adapter."""
from __future__ import annotations

import argparse
import json
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path
from typing import Any


SCHEMA = json.loads((Path(__file__).resolve().parents[1] / "coop-bridge-v1.schema.json").read_text(encoding="utf-8"))
TYPES = {"object": dict, "array": list, "string": str, "boolean": bool, "integer": int, "null": type(None)}


class ConformanceError(ValueError):
    pass


def require(condition: bool, message: str) -> None:
    if not condition:
        raise ConformanceError(message)


def validate(value: Any, schema: dict, path: str) -> None:
    if "$ref" in schema:
        target = SCHEMA
        for key in schema["$ref"].removeprefix("#/").split("/"):
            target = target[key]
        validate(value, target, path)
    if "type" in schema:
        require(type(value) is TYPES[schema["type"]], f"{path}: expected {schema['type']}, got {type(value).__name__}")
    if "const" in schema:
        expected = schema["const"]
        require(type(value) is type(expected) and value == expected, f"{path}: expected {expected!r}, got {value!r}")
    if "enum" in schema:
        require(value in schema["enum"], f"{path}: unexpected value {value!r}")
    if "oneOf" in schema:
        matches = 0
        errors = []
        for option in schema["oneOf"]:
            try:
                validate(value, option, path)
            except ConformanceError as exc:
                errors.append(str(exc))
            else:
                matches += 1
        require(matches == 1, f"{path}: expected one matching shape, found {matches}: {'; '.join(errors)}")
    if isinstance(value, dict):
        fields = schema.get("properties", {})
        missing = set(schema.get("required", ())) - value.keys()
        require(not missing, f"{path}: missing fields {sorted(missing)}")
        extra = schema.get("additionalProperties", {})
        for key, item in value.items():
            spec = fields.get(key, extra)
            require(spec is not False, f"{path}: unexpected field {key!r}")
            if isinstance(spec, dict):
                validate(item, spec, f"{path}.{key}")
    if isinstance(value, list):
        require(schema.get("minItems", 0) <= len(value) <= schema.get("maxItems", len(value)), f"{path}: wrong array length")
        for idx, item in enumerate(value):
            validate(item, schema.get("items", {}), f"{path}[{idx}]")
    if isinstance(value, str):
        require(schema.get("minLength", 0) <= len(value) <= schema.get("maxLength", len(value)), f"{path}: wrong string length")
        if "pattern" in schema:
            require(re.search(schema["pattern"], value) is not None, f"{path}: invalid value {value!r}")
    if type(value) is int:
        require(schema.get("minimum", value) <= value <= schema.get("maximum", value), f"{path}: integer out of bounds")


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def run(url: str, token: str) -> list[str]:
    """Return passed check names or raise with the failed endpoint and reason."""
    parsed = urllib.parse.urlsplit(url)
    require(parsed.scheme == "http" and parsed.hostname in ("127.0.0.1", "localhost", "::1")
            and parsed.username is None and not parsed.fragment and not parsed.query, "expected a loopback HTTP URL")
    base = url.rstrip("/")
    if not base.endswith("/coop/v1"):
        base += "/coop/v1"
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), _NoRedirect())

    def request(path: str, body: dict | None = None, *, status: int = 200, shape: str | None = None) -> Any:
        headers = {"Authorization": f"Bearer {token}"} if token else {}
        encoded = None
        if body is not None:
            headers["Content-Type"] = "application/json"
            encoded = json.dumps(body).encode()
        req = urllib.request.Request(base + path, data=encoded, headers=headers)
        try:
            response = opener.open(req, timeout=6)
        except urllib.error.HTTPError as exc:
            response = exc
        except OSError as exc:
            raise ConformanceError(f"{path}: {exc}") from exc
        with response:
            require(response.code == status, f"{path}: expected HTTP {status}, got {response.code}")
            try:
                data = json.load(response)
            except (UnicodeError, json.JSONDecodeError) as exc:
                raise ConformanceError(f"{path}: invalid JSON: {exc}") from exc
        if shape:
            validate(data, SCHEMA["$defs"][shape], path)
        return data

    def receipt(command_id: str) -> dict:
        return request("/receipts/" + urllib.parse.quote(command_id, safe=""), shape="ReceiptResponse")

    capabilities = request("/capabilities", shape="CapabilitiesResponse")
    observation = request("/observe", shape="ObserveResponse")
    require(observation["game_id"] == capabilities["game_id"], "observe and capabilities disagree on game_id")
    tools = request("/tools", shape="ToolsResponse")
    if "game_id" in tools:
        require(tools["game_id"] == capabilities["game_id"], "tools and capabilities disagree on game_id")
    if "peers" in observation["live_state"]:
        validate(observation["live_state"]["peers"], {"type": "array", "items": {"$ref": "#/$defs/PeerSnapshot"}},
                 "/observe.live_state.peers")
    ops = capabilities["control_ops"]
    all_ops = SCHEMA["$defs"]["ControlRequest"]["properties"]["op"]["enum"]
    require(len(ops) == len(set(ops)) and set(ops) <= set(all_ops), "invalid advertised control_ops")

    prefix = f"conformance-{uuid.uuid4().hex}"
    session = observation["session_id"]
    op = next((op for op in all_ops if op not in ops), "conformance_unknown_op")
    body = {"session_id": session, "command_id": prefix, "op": op}
    rejected = request("/control", body, shape="CommandReceipt")
    require(rejected.get("command_status") == "rejected" and rejected.get("rejection_code") == "unsupported_op",
            f"/control: expected unsupported_op for {op}, got {rejected!r}")
    require(rejected["command_id"] == prefix and rejected["session_id"] == session, "/control: wrong receipt identity")
    require(request("/control", body, shape="CommandReceipt") == rejected, "/control: duplicate changed the receipt")
    require(receipt(prefix) == rejected, "/receipts: stored receipt differs from the command response")
    unknown_id = prefix + "-unknown"
    require(receipt(unknown_id) == {"protocol": "coop-bridge/v1", "command_id": unknown_id, "unknown": True},
            "/receipts: wrong unknown receipt")

    wrong_session = request("/control", {**body, "session_id": prefix, "command_id": prefix + "-stale"}, shape="CommandReceipt")
    require(wrong_session["command_status"] == "rejected" and wrong_session.get("rejection_code") == "stale_session",
            "/control: wrong session did not reject with stale_session")
    for path, fields in (("/control", {"op": op}), ("/chat", {"text": "conformance"})):
        for command_id in ({}, {"command_id": ""}):
            invalid = request(path, {"session_id": session, **fields, **command_id}, status=400)
            require(invalid == {"error": "command_id_required"}, f"{path}: invalid command ID response {invalid!r}")

    cursor = 0
    for _ in range(2):
        events = request(f"/events?after={cursor}&limit=2", shape="EventsResponse")
        seqs = [event["seq"] for event in events["events"]]
        require(events["after"] == cursor and events["next_cursor"] >= cursor, "/events: cursor moved backwards")
        require(seqs == sorted(set(seqs)) and all(seq > cursor for seq in seqs),
                "/events: duplicate or out-of-order event")
        require(not seqs or events["next_cursor"] == seqs[-1], "/events: cursor does not match last event")
        cursor = events["next_cursor"]

    return ["capabilities, observe, tools and receipts", "command idempotency and validation",
            "stale session and unsupported op rejection", "monotonic event cursors"]


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--connection", type=Path)
    source.add_argument("--url")
    parser.add_argument("--token")
    args = parser.parse_args()
    if args.connection and args.token is not None:
        parser.error("--token is only used with --url")
    if args.url and args.token is None:
        parser.error("--url requires --token")
    try:
        if args.connection:
            conn = json.loads(args.connection.read_text(encoding="utf-8-sig"))
            checks = run(conn["url"], conn["token"])
        else:
            checks = run(args.url, args.token)
    except (OSError, ValueError, KeyError, TypeError) as exc:
        print(f"FAIL CoopBridge/v1: {exc}", file=sys.stderr)
        return 1
    for check in checks:
        print(f"PASS {check}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
