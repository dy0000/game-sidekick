"""Automated HTTP & security tests for the Game Sidekick local WebUI server."""
from __future__ import annotations

import json
import tempfile
import threading
import unittest
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from unittest.mock import patch

from webui import server as webui_server


class WebUITest(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        # Windows runners hand out 8.3 short temp paths; the code under test resolves them.
        self.root = Path(self.tmp.name).resolve()
        self.together_dir = self.root / "Together"
        self.together_dir.mkdir(parents=True, exist_ok=True)
        self.srv, self.state = webui_server.create_server(port=0, together_dir=self.together_dir)
        self.port = self.srv.server_address[1]
        self.thread = threading.Thread(target=self.srv.serve_forever, daemon=True)
        self.thread.start()
        self.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def test_project_connection_keeps_config_and_mcp_on_same_instance(self):
        conn = self.root / ".local.json"
        conn.write_text(json.dumps({"url": "http://127.0.0.1:18765", "token": "t" * 32,
                                    "together_dir": str(self.together_dir)}), encoding="utf-8")
        with patch.dict("os.environ", {"SIDEKICK_CONNECTION": str(conn), "SIDEKICK_TOGETHER_DIR": ""}):
            state = webui_server.WebUIState()
            self.assertEqual(state.together_dir, self.together_dir)
            self.assertEqual(state._bridge_client().base_url, "http://127.0.0.1:18765")
            self.assertEqual(state.ai_integration_info()["mcp_config"]["mcpServers"]["game-sidekick"]["env"],
                             {"SIDEKICK_CONNECTION": str(conn)})

    def tearDown(self) -> None:
        self.srv.shutdown()
        self.srv.server_close()
        for bridge in self.state.push_bridges.values():
            bridge.close()
        self.tmp.cleanup()

    def req(self, method: str, path: str, body: dict | None = None, origin: str | None = None, host: str | None = None):
        raw = json.dumps(body, ensure_ascii=False).encode("utf-8") if body is not None else None
        r = urllib.request.Request(f"http://127.0.0.1:{self.port}{path}", data=raw, method=method)
        if raw is not None:
            r.add_header("Content-Type", "application/json")
        if origin is not None:
            r.add_header("Origin", origin)
        if host is not None:
            r.add_header("Host", host)
        with self.opener.open(r, timeout=5) as resp:
            ctype = resp.headers.get("Content-Type", "")
            text = resp.read().decode("utf-8")
            return resp.status, (json.loads(text) if "json" in ctype else text)

    def test_index_html_and_integration(self) -> None:
        code, html = self.req("GET", "/")
        self.assertEqual(code, 200)
        self.assertIn("Game Sidekick", html)
        _, info = self.req("GET", "/api/integration")
        self.assertIn("game-sidekick", info["mcp_config"]["mcpServers"])

    def test_games_and_unknown_profile(self) -> None:
        _, response = self.req("GET", "/api/games")
        games = {game["id"]: game for game in response["games"]}
        self.assertEqual(set(games), {"stardew-valley", "dont-starve-together", "minecraft"})
        self.assertIn("Minecraft", games["minecraft"]["title"])
        self.assertEqual({spec["key"] for spec in games["minecraft"]["permission_specs"]},
                         {"gather", "follow", "sleep", "mine", "craft", "store", "combat", "build"})
        with self.assertRaises(urllib.error.HTTPError) as response:
            self.req("GET", "/api/live?game=unknown")
        self.assertEqual(response.exception.code, 400)

    def test_static_assets_stay_under_static_root(self) -> None:
        self.assertIn("import", self.req("GET", "/static/app.js")[1])
        for url in ("/static/%2e%2e/server.py", "/static/%2e%2e%5cserver.py", "/static/%00.js"):
            with self.assertRaises(urllib.error.HTTPError) as invalid:
                self.req("GET", url)
            self.assertEqual(invalid.exception.code, 404)

    def test_minecraft_default_connection_file_is_not_mindserver_file(self) -> None:
        from webui import games
        with patch.object(Path, "home", return_value=self.root):
            self.assertEqual(games._mc_connection(), self.root / ".game-sidekick" / "minecraft-sidekick.json")

    def test_minecraft_memory_and_settings_use_the_profile_directory(self) -> None:
        root = self.root
        conn = root / "minecraft-sidekick.json"
        conn.write_text(json.dumps({"config_dir": str(root)}), encoding="utf-8")
        game = "minecraft"
        self.state.connection_files[game] = conn
        path = root / "memory.json"
        note = {"id": "mc-note", "kind": "promise", "content": "Bring oak logs", "created_at": 1, "resolved": True}
        path.write_text(json.dumps({"notes": [note]}), encoding="utf-8")
        _, data = self.req("GET", "/api/memories?game=minecraft&q=oak")
        self.assertEqual(data["files"][0]["entries"][0], {"index": 0, "day": 0, "kind": "promise",
                                                         "text": "Bring oak logs", "entity": "", "status": "done"})
        _, original = self.req("GET", "/api/settings?game=" + game)
        self.assertFalse(original["config"]["CoopSharedMemory"])
        _, saved = self.req("POST", "/api/settings", {"game": game, "config": {
            "CoopMemoryProvider": "http", "CoopPersona": "小鲸", "CoopSharedMemory": True,
            "CoopMemoryEndpoint": "http://127.0.0.1:6191", "CoopMemoryTokenFile": "~/.game-sidekick/shared-memory/token.txt",
        }})
        self.assertEqual(saved["config"]["CoopMemoryProvider"], "http")
        self.assertTrue(saved["config"]["CoopSharedMemory"])
        self.assertEqual(saved["together_dir"], str(root))
        _, stardew = self.req("GET", "/api/settings?game=stardew-valley")
        self.assertFalse(stardew["config"]["CoopSharedMemory"])
        _, renamed = self.req("POST", "/api/settings", {"game": game, "config": {"CoopPersona": "另一人格"}})
        self.assertFalse(renamed["config"]["CoopSharedMemory"])
        _, deleted = self.req("POST", "/api/memories/delete", {"game": game, "index": 0, "file": "memory.json"})
        self.assertEqual(deleted["removed"], note)
        self.assertEqual(json.loads(path.read_text(encoding="utf-8")), {"notes": []})

    def test_select_directory_rebinds_dst_memory(self) -> None:
        directory = self.together_dir.parent / "dst-data"
        _, settings = self.req("POST", "/api/settings/select-dir", {"game": "dont-starve-together", "dir": str(directory)})
        bridge = self.state.push_bridges["dont-starve-together"]
        self.assertEqual(bridge.memory.path.parent, directory / "data" / "memory")
        self.assertEqual(settings["together_dir"], str(directory))

    def test_minecraft_live_and_mcp_use_the_registered_bridge(self) -> None:
        seen = []
        token = "minecraft-test-token"
        spec = {"key": "combat", "tier": 3, "default": False, "label": "Combat"}
        observe = {
            "protocol": "coop-bridge/v1", "game_id": "minecraft", "ready": True, "session_id": "mc-session",
            "live_state": {"peers": [{"actor_id": "xiaomai", "name": "XiaoMai", "running": True}]},
            "game_data": {"permission_specs": [spec]},
        }
        events = {"after": 3, "next_cursor": 4, "events": [{"seq": 4, "text": "XiaoMai joined"}]}

        class MockBridge(BaseHTTPRequestHandler):
            def log_message(self, *_args):
                pass

            def respond(self, payload):
                raw = json.dumps(payload).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            def do_GET(self):
                seen.append((self.path, self.headers.get("Authorization"), None))
                if self.path == "/coop/v1/observe":
                    self.respond(observe)
                elif self.path == "/coop/v1/events?after=3&limit=30":
                    self.respond(events)
                else:
                    self.send_error(404)

            def do_POST(self):
                body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                seen.append((self.path, self.headers.get("Authorization"), body))
                if self.path == "/coop/v1/control":
                    if (body.get("session_id") != observe["session_id"] or body.get("op") != "set_perms"
                            or body.get("key") != spec["key"] or type(body.get("enabled")) is not bool):
                        self.send_error(400, "Invalid Minecraft permission command")
                        return
                    self.respond({"command_id": body["command_id"], "command_status": "committed"})
                elif self.path == "/coop/v1/chat":
                    self.respond({"ok": True, "actor_id": "xiaomai", "reply": "背包：空"})
                else:
                    self.send_error(404)

        bridge = ThreadingHTTPServer(("127.0.0.1", 0), MockBridge)
        self.addCleanup(bridge.server_close)
        bridge_thread = threading.Thread(target=bridge.serve_forever, daemon=True)
        bridge_thread.start()
        self.addCleanup(bridge.shutdown)
        conn = self.root / "minecraft-sidekick.json"
        conn.write_text(json.dumps({
            "url": f"http://127.0.0.1:{bridge.server_address[1]}", "token": token, "game_id": "minecraft",
        }), encoding="utf-8")
        self.state.connection_files["minecraft"] = conn
        self.assertEqual(self.state.resolve_game_id("minecraft"), "minecraft")

        _, live = self.req("GET", "/api/live?game=minecraft&after=3")
        self.assertTrue(live["connected"])
        self.assertEqual((live["game_id"], live["observe"], live["events"], live["permission_specs"]),
                         ("minecraft", observe, events, [spec]))
        _, receipt = self.req("POST", "/api/live/control", {
            "game": "minecraft", "peer_id": "xiaomai", "op": "set_perms", "key": live["permission_specs"][0]["key"],
            "enabled": False, "command_id": "mc-perms",
        })
        self.assertEqual(receipt, {"command_id": "mc-perms", "command_status": "committed"})
        _, chat = self.req("POST", "/api/live/chat", {
            "game": "minecraft", "peer_name": "XiaoMai", "text": "bag", "command_id": "mc-chat",
        })
        self.assertEqual(chat, {"ok": True, "actor_id": "xiaomai", "reply": "背包：空"})
        _, info = self.req("GET", "/api/ai-integration?game=minecraft")
        self.assertTrue(info["connection_file_exists"])
        self.assertEqual(info["mcp_config"]["mcpServers"]["game-sidekick"]["env"], {"SIDEKICK_CONNECTION": str(conn)})
        self.assertEqual([path for path, _, _ in seen], [
            "/coop/v1/observe", "/coop/v1/events?after=3&limit=30",
            "/coop/v1/observe", "/coop/v1/control", "/coop/v1/observe", "/coop/v1/chat",
        ])
        self.assertTrue(all(auth == f"Bearer {token}" for _, auth, _ in seen))
        self.assertEqual(seen[3][2], {
            "session_id": "mc-session", "command_id": "mc-perms", "op": "set_perms",
            "peer_id": "xiaomai", "key": "combat", "enabled": False,
        })
        self.assertEqual(seen[5][2], {
            "session_id": "mc-session", "command_id": "mc-chat", "mode": "chat", "peer_name": "XiaoMai", "text": "bag",
        })

    def test_settings_masking_and_secret_preservation(self) -> None:
        with self.assertRaises(urllib.error.HTTPError) as missing:
            self.req("POST", "/api/settings", {"config": {"CoopMemoryProvider": "hybrid"}})
        self.assertEqual(missing.exception.code, 400)
        self.assertIn("CoopMemoryEndpoint", json.load(missing.exception)["error"])
        _, saved = self.req("POST", "/api/settings", {
            "base_url": "https://api.deepseek.com",
            "api_key": "sk-supersecret1234567890",
            "config": {"Model": "deepseek-flash", "CoopPersona": "钓鱼搭子", "CoopMemoryProvider": "hybrid",
                       "CoopMemoryEndpoint": "http://127.0.0.1:6191"},
        })
        self.assertTrue(saved["ok"])
        self.assertTrue(saved["api_key_set"])
        self.assertNotIn("supersecret", saved["api_key_masked"])
        self.assertEqual(saved["config"]["CoopPersona"], "钓鱼搭子")

        # Saving again with blank api_key must preserve existing key in .env
        _, saved2 = self.req("POST", "/api/settings", {
            "base_url": "https://api.deepseek.com",
            "api_key": "",
            "config": {"CoopCurfewTime": 2130},
        })
        self.assertTrue(saved2["api_key_set"])
        env_text = (self.together_dir / ".env").read_text(encoding="utf-8")
        self.assertIn("sk-supersecret1234567890", env_text)

        _, moved = self.req("POST", "/api/settings", {"base_url": "https://example.com"})
        self.assertFalse(moved["api_key_set"])
        self.req("POST", "/api/settings", {"api_key": "sk-supersecret1234567890"})
        # Explicit clear_api_key still removes the key without changing the endpoint.
        _, cleared = self.req("POST", "/api/settings", {"clear_api_key": True})
        self.assertFalse(cleared["api_key_set"])
        self.assertEqual(cleared["api_key_masked"], "")
        self.assertNotIn("supersecret", (self.together_dir / ".env").read_text(encoding="utf-8"))

    def test_config_directory_selection_and_corrupt_config(self) -> None:
        other = self.together_dir.parent / "other"
        other.mkdir()
        _, settings = self.req("GET", "/api/settings?" + urllib.parse.urlencode({"dir": str(other)}))
        self.assertEqual(Path(settings["together_dir"]), self.together_dir)
        with self.assertRaises(urllib.error.HTTPError) as invalid:
            self.req("POST", "/api/settings/select-dir", {"dir": str(other)}, origin="https://example.com")
        self.assertEqual(invalid.exception.code, 403)
        _, settings = self.req("POST", "/api/settings/select-dir", {"dir": str(other)})
        self.assertEqual(Path(settings["together_dir"]), other)

        config = other / "config.json"
        config.write_bytes(b"{ broken")
        for method, body in (("GET", None), ("POST", {"config": {"Model": "test"}})):
            with self.assertLogs(webui_server.LOG, level="ERROR"), self.assertRaises(urllib.error.HTTPError) as invalid:
                self.req(method, "/api/settings", body)
            self.assertEqual(invalid.exception.code, 500)
            self.assertIn("config.json", json.load(invalid.exception)["error"])
        self.assertEqual(config.read_bytes(), b"{ broken")

    def test_dst_auth_rejects_missing_token_and_invalid_connection_file(self) -> None:
        conn = self.together_dir.parent / "dont-starve-together.json"
        self.state.connection_files["dont-starve-together"] = conn
        conn.write_text('{"token":"fixture-token"}', encoding="utf-8")
        sync = "/api/adapter/dont-starve-together/sync"
        with self.assertRaises(urllib.error.HTTPError) as invalid:
            self.req("POST", sync, {"session_id": "fixture"})
        self.assertEqual(invalid.exception.code, 401)
        self.assertTrue(self.req("POST", sync, {"session_id": "fixture", "token": "fixture-token"})[1]["ok"])

        conn.write_bytes(b"{ invalid")
        with self.assertLogs(webui_server.LOG, level="ERROR"), self.assertRaises(urllib.error.HTTPError) as invalid:
            self.req("POST", sync, {})
        self.assertEqual(invalid.exception.code, 500)
        self.assertIn("dont-starve-together.json", json.load(invalid.exception)["error"])

    def test_custom_persona_fields_and_bias_validation(self) -> None:
        _, saved = self.req("POST", "/api/settings", {
            "config": {
                "CoopPersona": "元气小猫娘",
                "CoopPersonaRole": "爱帮忙的合租农场猫娘",
                "CoopPersonaStyle": "俏皮轻快，句尾偶尔带喵",
                "CoopPersonaPrompt": "最喜欢雨天和草莓，干活麻利但不抢主人的风头",
                "CoopPersonaBias": "fish",
            },
        })
        self.assertEqual(saved["config"]["CoopPersona"], "元气小猫娘")
        self.assertEqual(saved["config"]["CoopPersonaRole"], "爱帮忙的合租农场猫娘")
        self.assertEqual(saved["config"]["CoopPersonaStyle"], "俏皮轻快，句尾偶尔带喵")
        self.assertEqual(saved["config"]["CoopPersonaPrompt"], "最喜欢雨天和草莓，干活麻利但不抢主人的风头")
        self.assertEqual(saved["config"]["CoopPersonaBias"], "fish")

        # Invalid bias falls back to empty string and blank persona falls back to default
        _, saved2 = self.req("POST", "/api/settings", {
            "config": {
                "CoopPersona": "   ",
                "CoopPersonaBias": "invalid_mode",
            },
        })
        self.assertEqual(saved2["config"]["CoopPersona"], "农场伙伴")
        self.assertEqual(saved2["config"]["CoopPersonaBias"], "")
        self.assertTrue(saved2["config"]["CoopAutoSummon"])

    def test_cross_origin_and_dns_rebinding_rejected(self) -> None:
        with self.assertRaises(urllib.error.HTTPError) as ctx:
            self.req("POST", "/api/settings", {"config": {}}, origin="https://evil.example.com")
        self.assertEqual(ctx.exception.code, 403)
        with self.assertRaises(urllib.error.HTTPError) as loopback_origin:
            self.req("POST", "/api/settings", {}, origin=f"http://127.0.0.1:{self.port - 1}")
        self.assertEqual(loopback_origin.exception.code, 403)
        self.assertEqual(self.req("POST", "/api/settings", {}, origin=f"http://127.0.0.1:{self.port}")[0], 200)
        with self.assertRaises(urllib.error.HTTPError) as ctx2:
            self.req("GET", "/api/settings", host="evil.rebind.test:6199")
        self.assertEqual(ctx2.exception.code, 403)

    def test_api_key_file_escape_and_ssrf_rejected(self) -> None:
        # WebUI must reject changing ApiKeyFile to an arbitrary host path
        with self.assertRaises(urllib.error.HTTPError) as ctx:
            self.req("POST", "/api/settings", {
                "api_key": "sk-evil",
                "config": {"ApiKeyFile": str(self.root / "outside.env")},
            })
        self.assertEqual(ctx.exception.code, 400)
        self.assertFalse((self.root / "outside.env").exists())

        # file:// and non-loopback plain http:// must be rejected
        _, r1 = self.req("POST", "/api/test-model", {"base_url": "file:///etc/passwd", "model": "x", "api_key": "k"})
        self.assertFalse(r1["ok"])
        self.assertEqual(r1["error"], "invalid_base_url_scheme")

        _, r2 = self.req("POST", "/api/test-model", {"base_url": "http://192.168.1.50:8000/v1", "model": "x", "api_key": "k"})
        self.assertFalse(r2["ok"])
        self.assertEqual(r2["error"], "non_loopback_http_rejected")

        _, r3 = self.req("POST", "/api/test-memory", {"endpoint": "file:///C:/Windows/win.ini"})
        self.assertFalse(r3["ok"])
        self.assertEqual(r3["error"], "invalid_http_url")

    def test_reload_dir_and_game_root_normalization(self) -> None:
        game_root = self.root / "MockStardew"
        (game_root / "Mods" / "Together").mkdir(parents=True, exist_ok=True)
        (game_root / "Stardew Valley.dll").write_bytes(b"mock")
        (game_root / "Mods" / "Together" / "config.json").write_text(json.dumps({"CoopPersona": "冒险搭子"}), encoding="utf-8")

        _, loaded = self.req("POST", "/api/settings/select-dir", {"dir": str(game_root)})
        self.assertEqual(Path(loaded["together_dir"]), game_root / "Mods" / "Together")
        self.assertEqual(loaded["config"]["CoopPersona"], "冒险搭子")

    def test_local_memories_list_and_delete(self) -> None:
        mem_dir = self.together_dir / "data" / "farmhand"
        mem_dir.mkdir(parents=True, exist_ok=True)
        (mem_dir / "farm1.json").write_text(json.dumps([
            {"Day": 1, "Kind": "preference", "Text": "不要卖草莓种子"},
            {"Day": 2, "Kind": "work_summary", "Text": "第2天浇水10格"},
        ], ensure_ascii=False), encoding="utf-8")

        _, listed = self.req("GET", "/api/memories?q=%E8%8D%89%E8%8E%93")
        self.assertEqual(listed["files"][0]["count"], 1)

        _, deleted = self.req("POST", "/api/memories/delete", {"file": "farm1.json", "index": 0})
        self.assertTrue(deleted["ok"])
        _, after = self.req("GET", "/api/memories")
        self.assertEqual(after["files"][0]["count"], 1)

    def test_model_connectivity_endpoint(self) -> None:
        seen_paths: list[str] = []
        seen_keys: list[str | None] = []

        class MockLLM(BaseHTTPRequestHandler):
            def log_message(self, fmt, *args):
                return

            def do_POST(self):
                seen_paths.append(self.path)
                seen_keys.append(self.headers.get("Authorization"))
                _ = self.rfile.read(int(self.headers.get("Content-Length", "0")))
                if self.path.endswith("/responses"):
                    body = json.dumps({"output_text": "OK_RESP"}).encode("utf-8")
                else:
                    body = json.dumps({"choices": [{"message": {"content": "OK_CHAT"}}]}).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

        llm = ThreadingHTTPServer(("127.0.0.1", 0), MockLLM)
        port = llm.server_address[1]
        t = threading.Thread(target=llm.serve_forever, daemon=True)
        t.start()
        try:
            saved_url = f"http://localhost:{port}"
            self.req("POST", "/api/settings", {"base_url": saved_url, "api_key": "saved-key"})
            with self.assertRaises(urllib.error.HTTPError) as invalid:
                self.req("POST", "/api/test-model", {"base_url": saved_url + "/v1"})
            self.assertEqual(invalid.exception.code, 400)
            self.assertEqual(seen_paths, [])
            _, res_chat = self.req("POST", "/api/test-model", {
                "base_url": f"HTTP://LOCALHOST:{port}/",
                "model": "deepseek-flash",
                "api_mode": "chat_completions",
            })
            self.assertTrue(res_chat["ok"])
            self.assertEqual(res_chat["api_mode"], "chat_completions")
            self.assertEqual(res_chat["reply"], "OK_CHAT")

            _, res_resp = self.req("POST", "/api/test-model", {
                "base_url": f"http://127.0.0.1:{port}/v1",
                "model": "gpt-4o-mini",
                "api_key": "sk-test",
                "api_mode": "responses",
            })
            self.assertTrue(res_resp["ok"])
            self.assertEqual(res_resp["api_mode"], "responses")
            self.assertEqual(res_resp["reply"], "OK_RESP")
            self.assertEqual(seen_paths, ["/chat/completions", "/v1/responses"])
            self.assertEqual(seen_keys, ["Bearer saved-key", "Bearer sk-test"])

            # Saving ModelApiMode persists cleanly
            _, saved = self.req("POST", "/api/settings", {
                "base_url": "https://api.openai.com/v1",
                "config": {"Model": "gpt-4o-mini", "ModelApiMode": "responses"},
            })
            self.assertEqual(saved["config"]["Model"], "gpt-4o-mini")
            self.assertEqual(saved["config"]["ModelApiMode"], "responses")
        finally:
            llm.shutdown()
            llm.server_close()

    def test_voice_settings_ssrf_and_key_masking(self) -> None:
        _, init = self.req("GET", "/api/voice")
        self.assertEqual(init["voice"]["tts_provider"], "browser")
        self.assertEqual(init["voice"]["stt_provider"], "browser")
        self.assertTrue(len(init["presets"]) >= 4)

        _, saved = self.req("POST", "/api/voice", {
            "voice": {
                "tts_provider": "openai",
                "tts_base_url": "https://api.siliconflow.cn/v1",
                "tts_model": "FunAudioLLM/CosyVoice2-0.5B",
                "tts_voice": "FunAudioLLM/CosyVoice2-0.5B:anna",
                "tts_speed": 1.25,
                "tts_volume": 0.85,
                "stt_provider": "openai",
                "stt_base_url": "https://api.siliconflow.cn/v1",
                "stt_model": "FunAudioLLM/SenseVoiceSmall",
                "voice_command_mode": "smart",
            },
            "tts_api_key": "sk-tts-secret-999999",
            "stt_api_key": "sk-stt-secret-888888",
        })
        self.assertTrue(saved["ok"])
        self.assertTrue(saved["tts_key_set"])
        self.assertTrue(saved["stt_key_set"])
        self.assertNotIn("secret", saved["tts_key_masked"])
        self.assertEqual(saved["voice"]["tts_speed"], 1.25)

        # Reject non-loopback plain HTTP SSRF on voice endpoints
        with self.assertRaises(urllib.error.HTTPError) as ctx:
            self.req("POST", "/api/voice", {
                "voice": {"tts_provider": "openai", "tts_base_url": "http://192.168.1.9:8000/v1"},
            })
        self.assertEqual(ctx.exception.code, 400)

        # Clear keys cleanly
        _, cleared = self.req("POST", "/api/voice", {"clear_tts_key": True, "clear_stt_key": True})
        self.assertFalse(cleared["tts_key_set"])
        self.assertFalse(cleared["stt_key_set"])

    def test_voice_tts_and_stt_proxies(self) -> None:
        import base64
        seen: list[str] = []
        auth: list[str | None] = []

        class MockVoiceServer(BaseHTTPRequestHandler):
            def log_message(self, fmt, *args):
                return

            def do_POST(self):
                seen.append(self.path)
                auth.append(self.headers.get("Authorization"))
                raw = self.rfile.read(int(self.headers.get("Content-Length", "0")))
                if self.path.endswith("/audio/speech"):
                    out = b"ID3MOCKMP3DATA"
                    ctype = "audio/mpeg"
                elif self.path.endswith("/tts"):
                    out = b"RIFFMOCKWAVDATA"
                    ctype = "audio/wav"
                elif self.path.endswith("/audio/transcriptions"):
                    assert b"multipart/form-data" in self.headers.get("Content-Type", "").encode("ascii")
                    assert b"FAKEAUDIO" in raw
                    out = json.dumps({"text": "先去浇水再去钓鱼"}).encode("utf-8")
                    ctype = "application/json"
                else:
                    out = b"{}"
                    ctype = "application/json"
                self.send_response(200)
                self.send_header("Content-Type", ctype)
                self.send_header("Content-Length", str(len(out)))
                self.end_headers()
                self.wfile.write(out)

        srv = ThreadingHTTPServer(("127.0.0.1", 0), MockVoiceServer)
        port = srv.server_address[1]
        t = threading.Thread(target=srv.serve_forever, daemon=True)
        t.start()
        try:
            base_url = f"http://127.0.0.1:{port}/v1"
            self.req("POST", "/api/voice", {
                "tts_api_key": "tts-test", "stt_api_key": "stt-test",
                "voice": {"tts_provider": "openai", "stt_provider": "openai",
                          "tts_base_url": base_url + "/", "stt_base_url": base_url},
            })
            # OpenAI /audio/speech proxy
            r_tts = urllib.request.Request(
                f"http://127.0.0.1:{self.port}/api/voice/tts",
                data=json.dumps({
                    "provider": "openai",
                    "base_url": f"http://127.0.0.1:{port}/v1",
                    "text": "你好搭子",
                }).encode("utf-8"),
                method="POST",
                headers={"Content-Type": "application/json"},
            )
            with self.opener.open(r_tts, timeout=5) as resp:
                self.assertEqual(resp.status, 200)
                self.assertEqual(resp.read(), b"ID3MOCKMP3DATA")

            # GPT-SoVITS /tts proxy
            r_sovits = urllib.request.Request(
                f"http://127.0.0.1:{self.port}/api/voice/tts",
                data=json.dumps({
                    "provider": "gpt_sovits",
                    "base_url": f"http://127.0.0.1:{port}",
                    "text": "去河边钓鱼啦",
                }).encode("utf-8"),
                method="POST",
                headers={"Content-Type": "application/json"},
            )
            with self.opener.open(r_sovits, timeout=5) as resp:
                self.assertEqual(resp.status, 200)
                self.assertEqual(resp.read(), b"RIFFMOCKWAVDATA")

            # OpenAI /audio/transcriptions multipart proxy
            _, stt = self.req("POST", "/api/voice/stt", {
                "base_url": f"http://127.0.0.1:{port}/v1",
                "model": "FunAudioLLM/SenseVoiceSmall",
                "audio_base64": base64.b64encode(b"FAKEAUDIO").decode("ascii"),
                "mime_type": "audio/webm",
            })
            self.assertTrue(stt["ok"])
            self.assertEqual(stt["text"], "先去浇水再去钓鱼")
            self.assertEqual(seen, ["/v1/audio/speech", "/tts", "/v1/audio/transcriptions"])
            self.assertEqual(auth, ["Bearer tts-test", None, "Bearer stt-test"])
        finally:
            srv.shutdown()
            srv.server_close()

    def test_voice_intent_parser_and_dispatch(self) -> None:
        self.assertEqual(webui_server.parse_voice_intent("暂停帮手")["op"], "pause")
        self.assertEqual(webui_server.parse_voice_intent("恢复运行")["op"], "resume")
        b = webui_server.parse_voice_intent("把采购预算设为 1500 金")
        self.assertEqual((b["kind"], b["op"], b["gold_limit"]), ("control", "set_budget", 1500))
        p_on = webui_server.parse_voice_intent("开启钓鱼")
        self.assertEqual((p_on["kind"], p_on["key"], p_on["enabled"]), ("control", "fishing", True))
        p_off = webui_server.parse_voice_intent("禁止下矿")
        self.assertEqual((p_off["kind"], p_off["key"], p_off["enabled"]), ("control", "mining", False))
        mem = webui_server.parse_voice_intent("记住不要卖草莓种子")
        self.assertEqual((mem["kind"], mem["mode"], mem["text"]), ("chat", "remember", "不要卖草莓种子"))
        fgt = webui_server.parse_voice_intent("忘掉草莓")
        self.assertEqual((fgt["kind"], fgt["mode"], fgt["text"]), ("chat", "forget", "草莓"))
        adv = webui_server.parse_voice_intent("先去浇水再去河边钓鱼")
        self.assertEqual((adv["kind"], adv["mode"]), ("chat", "advice"))
        chat = webui_server.parse_voice_intent("今天天气真好，你累不累呀")
        self.assertEqual((chat["kind"], chat["mode"]), ("chat", "chat"))

        # Test end-to-end /api/voice/dispatch against a mock CoopBridge
        dispatched: list[tuple[str, dict]] = []

        class MockBridge(BaseHTTPRequestHandler):
            def log_message(self, fmt, *args):
                return

            def do_GET(self):
                body = json.dumps({
                    "session_id": "sess-voice-1",
                    "live_state": {"peers": [{"actor_id": "p1", "name": "小麦"}, {"actor_id": "p2", "name": "阿渔"}]},
                }).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def do_POST(self):
                raw = json.loads(self.rfile.read(int(self.headers.get("Content-Length", "0"))).decode("utf-8"))
                dispatched.append((self.path, raw))
                body = json.dumps({"ok": True, "command_status": "committed"}).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

        br = ThreadingHTTPServer(("127.0.0.1", 0), MockBridge)
        bport = br.server_address[1]
        bt = threading.Thread(target=br.serve_forever, daemon=True)
        bt.start()
        conn_file = self.root / "bridge.json"
        conn_file.write_text(json.dumps({"url": f"http://127.0.0.1:{bport}/", "token": "t" * 32}), encoding="utf-8")
        self.state.connection_files["stardew-valley"] = conn_file
        try:
            _, r1 = self.req("POST", "/api/voice/dispatch", {"text": "开启钓鱼", "peer_id": "peer1"})
            self.assertTrue(r1["ok"])
            self.assertEqual(r1["intent"]["op"], "set_perms")
            self.assertEqual(r1["receipt"]["command_status"], "committed")

            _, r2 = self.req("POST", "/api/voice/dispatch", {"text": "今天过得怎么样", "peer_id": "peer1"})
            self.assertTrue(r2["ok"])
            self.assertEqual(r2["intent"]["mode"], "chat")

            # Multi-peer spoken targeting without explicit peer_id (e.g. global F9 hotkey)
            _, r3 = self.req("POST", "/api/voice/dispatch", {"text": "让阿渔暂停帮手"})
            self.assertTrue(r3["ok"])
            self.assertEqual(r3["intent"]["op"], "pause")
            self.assertEqual(r3["intent"]["target_peer"], "阿渔")
            self.assertEqual(dispatched[-1][1].get("peer_name"), "阿渔")

            _, r4 = self.req("POST", "/api/voice/dispatch", {"text": "小麦，开启钓鱼"})
            self.assertTrue(r4["ok"])
            self.assertEqual(r4["intent"]["key"], "fishing")
            self.assertEqual(r4["intent"]["target_peer"], "小麦")
            self.assertEqual([p for p, _ in dispatched], ["/coop/v1/control", "/coop/v1/chat", "/coop/v1/control", "/coop/v1/control"])
        finally:
            br.shutdown()
            br.server_close()

    def test_dst_voice_commands_reach_the_dst_partner(self) -> None:
        game = "dont-starve-together"
        bridge = self.state.push_bridges["dont-starve-together"]
        sync = {
            "session_id": "dst-voice",
            "world_id": "dst-voice-world",
            "peers": [{"actor_id": "p1", "name": "小麦"}, {"actor_id": "p2", "name": "阿渔"}],
        }
        bridge.handle_game_sync(sync)
        for spoken in ("开启战斗", "关闭挖矿", "关闭存箱", "开启砍树", "一起行动", "各自行动", "回营地",
                       "做饭", "给我 5 个木头", "把物资给我", "钓鱼", "挖树桩", "今天去哪儿？", "算了"):
            with self.subTest(spoken=spoken):
                _, result = self.req("POST", "/api/voice/dispatch", {"game": game, "text": "阿渔" + spoken})
                self.assertEqual(result["intent"]["target_peer"], "阿渔")
                self.assertEqual(result["receipt"]["command_status"], "accepted")
                order, = bridge.handle_game_sync(sync)["orders"]
                self.assertEqual((order["op"], order["peer_id"], order["mode"], order["text"]),
                                 ("player_chat", "p2", "chat", spoken))
                sync["acks"] = [{"order_id": order["order_id"], "accepted": True}]

    def test_background_voice_daemon_and_wake_word(self) -> None:
        from webui import voice_daemon as vd

        # Wake word stripping
        self.assertEqual(vd.strip_wake_word("先去浇水", ""), (True, "先去浇水"))
        self.assertEqual(vd.strip_wake_word("搭子，开启钓鱼", "搭子,小麦"), (True, "开启钓鱼"))
        self.assertEqual(vd.strip_wake_word("小麦今天累不累", "搭子,小麦"), (True, "今天累不累"))
        self.assertEqual(vd.strip_wake_word("随便聊天不叫名字", "搭子,小麦"), (False, ""))

        # Mock OS audio player so test runs fast & silent
        spoken: list[str] = []

        class FakePlayer(vd.OsAudioPlayer):
            def play_os_direct_tts(self, text: str, speed: float = 1.0, volume: float = 0.9) -> bool:
                spoken.append(text)
                return True

            def play_audio_bytes(self, data: bytes, content_type: str = "audio/mpeg", volume: float = 0.9) -> bool:
                spoken.append(f"BYTES:{len(data)}")
                return True

        daemon = vd.BackgroundVoiceDaemon(self.state, player=FakePlayer())
        self.state.voice_daemon = daemon
        # Save background voice settings + hotkey
        _, saved = self.req("POST", "/api/voice", {
            "voice": {
                "voice_background_enabled": True,
                "voice_global_hotkey": "F9",
                "voice_hotkey_mode": "toggle",
                "voice_wake_words": "搭子,小麦",
                "tts_provider": "system",
                "tts_auto_speak": True,
                "tts_speak_milestones": False,
            }
        })
        self.assertEqual(saved["voice"]["voice_global_hotkey"], "F9")
        self.assertEqual(saved["voice"]["voice_hotkey_mode"], "toggle")
        self.assertEqual(saved["voice"]["voice_wake_words"], "搭子,小麦")

        # Primed background event ingestion queues only peer_chat (not milestone when off)
        n = daemon.process_incoming_events([
            {"seq": 1, "kind": "milestone", "text": "浇水 10 格"},
            {"seq": 2, "kind": "peer_chat", "text": "水浇完啦，我去钓鱼咯！"},
        ], primed=True)
        self.assertEqual(n, 1)
        self.assertTrue(daemon.speak_text_once("水浇完啦，我去钓鱼咯！"))
        self.assertEqual(spoken, ["水浇完啦，我去钓鱼咯！"])

        _, st = self.req("GET", "/api/voice/daemon")
        self.assertEqual(st["spoken_count"], 1)
        self.assertEqual(st["last_spoken"], "水浇完啦，我去钓鱼咯！")

        # Sanitize stt_lang against command injection
        self.assertEqual(webui_server.sanitize_bcp47_lang("zh-CN'; calc; '"), "zh-CN")
        self.assertEqual(vd.sanitize_lang_tag("en-US"), "en-US")

        # Synchronous /api/voice/daemon/speak works cleanly even when daemon threads are not running
        _, spk = self.req("POST", "/api/voice/daemon/speak", {"text": "试听一句"})
        self.assertTrue(spk["ok"])
        self.assertIn("试听一句", spoken)

        _, stop_res = self.req("POST", "/api/voice/daemon/stop-tts", {})
        self.assertTrue(stop_res["ok"])

        # Regression: extract_target_peer_name must NOT strip ordinary nouns or 1-char prefixes
        self.assertEqual(webui_server.extract_target_peer_name("小麦熟了帮我收一下", ["小麦", "阿渔"]), (None, "小麦熟了帮我收一下"))
        self.assertEqual(webui_server.extract_target_peer_name("小动物喂一下", ["小"]), (None, "小动物喂一下"))
        self.assertEqual(webui_server.extract_target_peer_name("小，开启钓鱼", ["小"]), ("小", "开启钓鱼"))
        self.assertEqual(webui_server.extract_target_peer_name("小麦去河边钓鱼", ["小麦"]), ("小麦", "去河边钓鱼"))

        # Regression: priming drains >30 historical events silently and only speaks new events afterwards
        history = [{"seq": i, "kind": "peer_chat", "text": f"旧消息{i}"} for i in range(1, 76)]
        live_new = [{"seq": 76, "kind": "peer_chat", "text": "刚收完小麦啦！"}]
        all_events = list(history)

        class PaginatedState:
            def read_voice_config(self):
                return {"tts_provider": "system", "tts_auto_speak": True, "tts_speak_milestones": False}

            def live_snapshot(self, after_event: int = 0):
                batch = [e for e in all_events if e["seq"] > after_event][:30]
                nxt = batch[-1]["seq"] if batch else after_event
                return {"connected": True, "observe": {"session_id": "sess-big-1"}, "events": {"events": batch, "next_cursor": nxt}}

        d_big = vd.BackgroundVoiceDaemon(PaginatedState(), player=FakePlayer())
        queued_prime = d_big.poll_once()
        self.assertEqual(queued_prime, 0)
        self.assertTrue(d_big._primed)
        self.assertEqual(d_big._last_seq, 75)
        self.assertTrue(d_big._tts_queue.empty())

        all_events.extend(live_new)
        queued_live = d_big.poll_once()
        self.assertEqual(queued_live, 1)
        self.assertEqual(d_big._tts_queue.get_nowait(), "刚收完小麦啦！")

        # Regression: OsAudioPlayer serializes concurrent play_audio_file calls via _play_lock
        import time
        active = 0
        max_concurrent = 0
        guard = threading.Lock()

        class SlowPlayer(vd.OsAudioPlayer):
            def _play_audio_file_locked(self, path: Path, volume: float = 0.9) -> bool:
                nonlocal active, max_concurrent
                with guard:
                    active += 1
                    max_concurrent = max(max_concurrent, active)
                time.sleep(0.08)
                with guard:
                    active -= 1
                return True

        sp = SlowPlayer()
        dummy_wav = self.root / "dummy.wav"
        dummy_wav.write_bytes(b"RIFF")
        t1 = threading.Thread(target=sp.play_audio_file, args=(dummy_wav,))
        t2 = threading.Thread(target=sp.play_audio_file, args=(dummy_wav,))
        t1.start()
        t2.start()
        t1.join(timeout=3)
        t2.join(timeout=3)
        self.assertEqual(max_concurrent, 1)

        # Regression: VadSpeechSegmenter filters silence & single clicks, emits complete speech with pre-roll
        import struct
        quiet = struct.pack("<1600h", *([20] * 1600))
        loud = struct.pack("<1600h", *([2400] * 1600))
        self.assertLess(vd.pcm16_rms(quiet), 50.0)
        self.assertGreater(vd.pcm16_rms(loud), 2000.0)

        vad = vd.VadSpeechSegmenter(min_rms=450.0, pre_roll_chunks=2, confirm_chunks=2, silence_chunks=4)
        # Quiet frames never emit
        for _ in range(5):
            self.assertIsNone(vad.feed(quiet))
        # Single click frame (1 chunk) followed by silence never emits
        self.assertIsNone(vad.feed(loud))
        self.assertIsNone(vad.feed(quiet))
        self.assertFalse(vad.active)
        # Sustained speech (4 chunks) + 4 silent tail chunks emits pre-roll + speech + short tail
        for _ in range(4):
            self.assertIsNone(vad.feed(loud))
        self.assertTrue(vad.active)
        emitted = None
        for _ in range(4):
            res = vad.feed(quiet)
            if res is not None:
                emitted = res
        self.assertIsNotNone(emitted)
        self.assertFalse(vad.active)
        self.assertGreaterEqual(len(emitted), 3200 * 6)

        # Headless VAD handler respects wake words & dispatches matched voice commands
        dispatched_cmds: list[dict] = []

        class VadMockState:
            def read_voice_config(self):
                return {"stt_provider": "openai", "voice_wake_words": "搭子,小麦"}

            def transcribe_stt(self, body):
                return {"ok": True, "text": next_transcript[0]}

            def dispatch_voice_command(self, body):
                dispatched_cmds.append(body)
                return {"ok": True, "intent": {"summary": "开启钓鱼"}}

        next_transcript = ["随便聊天没喊名字"]
        d_vad = vd.BackgroundVoiceDaemon(VadMockState(), player=FakePlayer())
        self.assertFalse(d_vad._handle_vad_pcm(emitted))
        self.assertEqual(dispatched_cmds, [])

        next_transcript = ["搭子，开启钓鱼"]
        self.assertTrue(d_vad._handle_vad_pcm(emitted))
        self.assertEqual(dispatched_cmds, [{"text": "开启钓鱼"}])
        self.assertEqual(d_vad.status()["command_count"], 1)

    def test_live_auto_summon_toggle_and_manual_summon(self) -> None:
        # Toggling auto-summon persists to config.json even before game connects
        _, r_off = self.req("POST", "/api/live/auto-summon", {"enabled": False})
        self.assertTrue(r_off["ok"])
        self.assertFalse(r_off["auto_summon"])
        _, live_off = self.req("GET", "/api/live")
        self.assertFalse(live_off["auto_summon"])

        # Manual summon forwards to mock bridge and auto-summon syncs live
        seen_ops: list[tuple[str, dict]] = []

        class FakeBridge:
            def control(self, op: str, **kwargs):
                seen_ops.append((op, kwargs))
                return {"command_status": "committed", "op": op, "detail": f"ok:{op}"}

        with patch.object(self.state, "_bridge_client", return_value=FakeBridge()):
            _, r_on = self.req("POST", "/api/live/auto-summon", {"enabled": True})
            self.assertTrue(r_on["ok"])
            self.assertTrue(r_on["auto_summon"])
            self.assertTrue(r_on["live_synced"])

            _, r_sum = self.req("POST", "/api/live/summon", {})
            self.assertEqual(r_sum["command_status"], "committed")
            self.assertEqual(r_sum["op"], "summon")

        self.assertEqual(seen_ops[0][0], "set_auto_summon")
        self.assertEqual(seen_ops[0][1].get("enabled"), True)
        self.assertEqual(seen_ops[1][0], "summon")


if __name__ == "__main__":
    unittest.main()
