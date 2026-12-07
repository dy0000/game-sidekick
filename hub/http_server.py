"""Shared localhost HTTP handling and configuration for the push Hub."""
from __future__ import annotations

import hmac
import json
import logging
import threading
import urllib.parse
from http.server import BaseHTTPRequestHandler
from pathlib import Path
from typing import TYPE_CHECKING, Any, Callable

if TYPE_CHECKING:
    from .push_bridge import PushAdapterBridge

LOG = logging.getLogger(__name__)


class ConfigFileError(Exception):
    pass


def read_json_object(path: Path) -> dict[str, Any]:
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        if not isinstance(data, dict):
            raise ValueError("expected a JSON object")
        return data
    except FileNotFoundError:
        raise
    except (OSError, ValueError) as exc:
        raise ConfigFileError(f"Cannot read {path}: {exc}") from exc


def parse_env_file(path: Path) -> dict[str, str]:
    out: dict[str, str] = {}
    if not path.is_file():
        return out
    for raw in path.read_text(encoding="utf-8-sig", errors="replace").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        k, v = line.split("=", 1)
        out[k.strip()] = v.strip().strip('"').strip("'")
    return out


class ConfigFiles:
    """Read each config file once per mtime; return copies to settings writers."""

    def __init__(self, defaults: dict[str, Any]):
        self.defaults = defaults
        self._lock = threading.Lock()
        self._cache: dict[Path, tuple[int | None, dict]] = {}

    def _read(self, path: Path, reader: Callable) -> dict:
        with self._lock:
            try:
                mtime = path.stat().st_mtime_ns
            except FileNotFoundError:
                mtime = None
            if path not in self._cache or self._cache[path][0] != mtime:
                self._cache[path] = (mtime, reader(path) if mtime is not None else {})
            return self._cache[path][1].copy()

    def read_config(self, path: Path) -> dict[str, Any]:
        return {**self.defaults, **self._read(path, read_json_object)}

    def read_env(self, path: Path) -> dict[str, str]:
        return self._read(path, parse_env_file)

    def load(self, directory: Path) -> tuple[dict[str, Any], dict[str, str]]:
        cfg = self.read_config(directory / "config.json")
        return cfg, self.read_env(directory / str(cfg.get("ApiKeyFile") or ".env").strip())

    def persist_auto_summon(self, directory: Path, enabled: bool) -> bool:
        path = directory / "config.json"
        cfg = self.read_config(path)
        path.parent.mkdir(parents=True, exist_ok=True)
        cfg["CoopAutoSummon"] = enabled
        path.write_text(json.dumps(cfg, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        return enabled


class LocalHandler(BaseHTTPRequestHandler):
    def log_message(self, fmt: str, *args: Any) -> None:
        return

    def _send_json(self, code: int, payload: dict[str, Any]) -> None:
        raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(raw)

    def _check_host(self) -> bool:
        host_hdr = (self.headers.get("Host") or "").strip()
        if not host_hdr:
            return True
        parsed = urllib.parse.urlparse(f"http://{host_hdr}")
        return (parsed.hostname or "").lower() in ("127.0.0.1", "localhost", "::1")

    def _check_origin(self) -> bool:
        origin = self.headers.get("Origin")
        if not origin:
            return True
        try:
            parsed = urllib.parse.urlsplit(origin)
            return (parsed.scheme == "http" and parsed.port == self.server.server_address[1]
                    and parsed.netloc.lower() == (self.headers.get("Host") or "").strip().lower()
                    and not (parsed.path or parsed.query or parsed.fragment))
        except ValueError:
            return False

    def _read_json(self, max_bytes: int = 65536) -> dict[str, Any]:
        length = int(self.headers.get("Content-Length", "0"))
        if length <= 0 or length > max_bytes:
            return {}
        body = json.loads(self.rfile.read(length).decode("utf-8"))
        if not isinstance(body, dict):
            raise ValueError("invalid_body")
        return body


def mount_routes(handler: LocalHandler, bridge: PushAdapterBridge, connection_file: Path, path: str,
                 *, query: dict | None = None, body: dict | None = None) -> bool:
    """Dispatch the public Hub routes once, for either server entry point."""
    prefix = f"/adapters/{bridge.game_id}/coop/v1/"
    sync = handler.command == "POST" and path == f"/api/adapter/{bridge.game_id}/sync"
    if not sync and not path.startswith(prefix):
        return False
    try:
        connection = read_json_object(connection_file)
    except FileNotFoundError:
        connection = None
    if connection is not None:
        token = connection.get("token")
        if not isinstance(token, str) or not token.strip():
            raise ConfigFileError(f"Invalid token in {connection_file}")
        auth = handler.headers.get("Authorization") or ""
        if sync:
            provided = auth[7:].strip() if auth.startswith("Bearer ") else str(body.get("token") or "").strip()
            expected = token.strip()
        else:
            provided, expected = auth, f"Bearer {token.strip()}"
        if not hmac.compare_digest(provided.encode(), expected.encode()):
            handler._send_json(401, {"error": "unauthorized"})
            return True

    sub = path.removeprefix(prefix)
    if sync:
        reply = bridge.handle_game_sync(body)
    elif handler.command == "GET":
        reads = {"capabilities": bridge.capabilities, "observe": bridge.observe, "tools": bridge.tools}
        if sub in reads:
            reply = reads[sub]()
        elif sub == "events":
            after = int(query.get("after", ["0"])[0])
            limit = int(query.get("limit", ["50"])[0])
            reply = bridge.events(after=after, limit=limit)
        elif sub.startswith("receipts/"):
            reply = bridge.receipt(urllib.parse.unquote(sub.removeprefix("receipts/")))
        else:
            reply = None
    elif sub == "control":
        reply = bridge.control(body)
    elif sub == "chat":
        reply = bridge.chat(body)
    else:
        reply = None
    if reply is None:
        handler._send_json(404, {"error": "not_found"})
    else:
        handler._send_json(200, reply)
    return True


def standalone_handler(bridge: PushAdapterBridge, connection_file: Path) -> type[LocalHandler]:
    class Handler(LocalHandler):
        def _serve(self) -> None:
            try:
                if not self._check_host():
                    self._send_json(403, {"error": "invalid_host"})
                    return
                if self.command == "POST" and not self._check_origin():
                    self._send_json(403, {"error": "cross_origin_rejected"})
                    return
                parsed = urllib.parse.urlsplit(self.path)
                body = self._read_json() if self.command == "POST" else None
                if not mount_routes(self, bridge, connection_file, parsed.path,
                                    query=urllib.parse.parse_qs(parsed.query), body=body):
                    self._send_json(404, {"error": "not_found"})
            except ValueError as exc:
                self._send_json(400, {"error": str(exc)})
            except ConfigFileError as exc:
                LOG.error("%s", exc)
                self._send_json(500, {"error": str(exc)})

        do_GET = do_POST = _serve

    return Handler
