"""End-to-end tests for SidekickClient Python SDK and MCP stdio server against a mock CoopBridge/v1 HTTP host."""
from __future__ import annotations

import io
import json
import os
import sys
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import patch

from sdk.mcp import server as mcp_server
from sdk.python.game_sidekick import SidekickClient


class SdkAndMcpTest(unittest.TestCase):
    def setUp(self) -> None:
        self.token = "a" * 32
        self.receipts: dict[str, dict] = {}
        receipts = self.receipts
        token = self.token

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, fmt, *args):
                return

            def _send(self, code: int, body: dict):
                raw = json.dumps(body, ensure_ascii=False).encode("utf-8")
                self.send_response(code)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            def _auth(self) -> bool:
                return self.headers.get("Authorization") == f"Bearer {token}"

            def do_GET(self):
                if not self._auth():
                    self._send(401, {"error": "unauthorized"})
                    return
                if self.path == "/coop/v1/capabilities":
                    self._send(200, {"protocol": "coop-bridge/v1", "game_id": "stardew-valley", "role": "coop_host", "ready": True})
                elif self.path == "/coop/v1/observe":
                    self._send(200, {
                        "protocol": "coop-bridge/v1", "session_id": "sess-xyz", "role": "coop_host", "ready": True,
                        "live_state": {"peers": [{"actor_id": "1", "name": "CoopHelper", "running": True, "active_job": "water"}]},
                    })
                elif self.path == "/coop/v1/tools":
                    self._send(200, {"protocol": "coop-bridge/v1", "role": "coop_host", "peers": [{"name": "CoopHelper", "capabilities": ["water", "fishing"]}]})
                elif self.path.startswith("/coop/v1/events"):
                    self._send(200, {"protocol": "coop-bridge/v1", "after": 0, "next_cursor": 1, "events": [{"seq": 1, "kind": "peer_chat", "text": "早呀"}]})
                elif self.path.startswith("/coop/v1/receipts/"):
                    cid = self.path[len("/coop/v1/receipts/"):]
                    self._send(200, receipts.get(cid, {"protocol": "coop-bridge/v1", "command_id": cid, "unknown": True}))
                else:
                    self._send(404, {"error": "not_found"})

            def do_POST(self):
                if not self._auth():
                    self._send(401, {"error": "unauthorized"})
                    return
                body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", "0"))).decode("utf-8"))
                cid = body["command_id"]
                if cid not in receipts:
                    receipts[cid] = {
                        "protocol": "coop-bridge/v1", "command_id": cid, "session_id": body["session_id"],
                        "command_status": "committed", "op": body.get("op", "chat"), "detail": body.get("text", "ok"),
                    }
                self._send(200, receipts[cid])

        self.srv = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.port = self.srv.server_address[1]
        self.thread = threading.Thread(target=self.srv.serve_forever, daemon=True)
        self.thread.start()

        self.tmp = tempfile.TemporaryDirectory()
        self.conn_file = Path(self.tmp.name) / "stardew-valley.json"
        self.conn_file.write_text(json.dumps({"url": f"http://127.0.0.1:{self.port}/", "token": self.token}), encoding="utf-8")
        self._old_env = os.environ.get("SIDEKICK_CONNECTION")
        os.environ["SIDEKICK_CONNECTION"] = str(self.conn_file)

    def tearDown(self) -> None:
        if self._old_env is None:
            os.environ.pop("SIDEKICK_CONNECTION", None)
        else:
            os.environ["SIDEKICK_CONNECTION"] = self._old_env
        self.srv.shutdown()
        self.srv.server_close()
        self.tmp.cleanup()

    def test_sdk_auto_discover_and_operations(self) -> None:
        client = SidekickClient.auto_discover()
        obs = client.observe()
        self.assertEqual(obs["session_id"], "sess-xyz")
        rec = client.advise("先浇水再去钓鱼", command_id="cmd-1")
        self.assertEqual(rec["command_status"], "committed")
        self.assertEqual(client.receipt("cmd-1")["detail"], "先浇水再去钓鱼")
        self.assertTrue(client.receipt("missing")["unknown"])
        chat = client.chat("昨天忙得怎么样？", command_id="chat-1")
        self.assertEqual(chat["command_status"], "committed")

    def test_minecraft_connection_file_does_not_collide_with_mindserver(self) -> None:
        with patch.dict(os.environ, {"SIDEKICK_CONNECTION": ""}), patch.object(Path, "home", return_value=Path(self.tmp.name)):
            self.assertEqual(SidekickClient.connection_path("minecraft").name, "minecraft-sidekick.json")
            self.assertEqual(SidekickClient.connection_path("dont-starve-together").name, "dont-starve-together.json")

    def test_mcp_rpc_initialize_list_and_call(self) -> None:
        stdin = io.StringIO('{"broken":\n{"jsonrpc":"2.0","id":1,"method":"ping"}\n')
        stdout = io.StringIO()
        with patch.object(sys, "stdin", stdin), patch.object(sys, "stdout", stdout):
            mcp_server.main()
        error, ping = map(json.loads, stdout.getvalue().splitlines())
        self.assertEqual((error["id"], error["error"]["code"]), (None, -32700))
        self.assertEqual(ping["result"], {})

        init = mcp_server.handle_rpc({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05"}})
        self.assertEqual(init["result"]["serverInfo"]["name"], "game-sidekick")

        listed = mcp_server.handle_rpc({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})
        names = [t["name"] for t in listed["result"]["tools"]]
        self.assertIn("sidekick_observe", names)
        self.assertIn("sidekick_advise", names)
        self.assertIn("sidekick_control", names)

        called = mcp_server.handle_rpc({
            "jsonrpc": "2.0", "id": 3, "method": "tools/call",
            "params": {"name": "sidekick_observe", "arguments": {}},
        })
        self.assertFalse(called["result"]["isError"])
        payload = json.loads(called["result"]["content"][0]["text"])
        self.assertEqual(payload["role"], "coop_host")

        adv = mcp_server.handle_rpc({
            "jsonrpc": "2.0", "id": 4, "method": "tools/call",
            "params": {"name": "sidekick_advise", "arguments": {"text": "去海边钓鱼", "command_id": "mcp-1"}},
        })
        self.assertFalse(adv["result"]["isError"])
        self.assertEqual(json.loads(adv["result"]["content"][0]["text"])["command_status"], "committed")


if __name__ == "__main__":
    unittest.main()
