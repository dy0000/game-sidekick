"""Automated tests for the shared multi-game AI Hub and Don't Starve Together adapter."""
from __future__ import annotations

import json
import sys
import tempfile
import threading
import unittest
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import patch

REPO_ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO_ROOT))
sys.path.insert(0, str(REPO_ROOT / "sdk" / "python"))

from game_sidekick import SidekickClient
from hub import PushAdapterBridge, SidekickBrain, SidekickMemoryStore
from hub.brain import parse_dst_offline_directive
from webui import server as webui_server


class HubAndDstAdapterTest(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def test_four_bucket_memory_persistence_and_corrupt_recovery(self) -> None:
        mem_path = self.root / "dst-world1.json"
        mem = SidekickMemoryStore(mem_path)
        self.assertTrue(mem.durable)
        for i in range(105):
            mem.note(1, "find", f"在桦树林发现了浆果丛 {i}", tag="berry")
        mem.note(1, "preference", "天黑前先给营地火堆加木头")
        mem.note_promise(1, "明天帮忙砍 20 个木头", tag="wood")
        mem.note(1, "work_summary", "第 1 天采集 18 份草、砍树 6 棵")

        reloaded = SidekickMemoryStore(mem_path)
        prefs = reloaded.recall("有什么偏好", current_day=2, limit=6)
        self.assertTrue(any(e["Kind"] == "preference" and "火堆" in e["Text"] for e in prefs))
        self.assertEqual(len(reloaded.open_promises()), 1)
        self.assertTrue(reloaded.resolve_promise("木头"))
        self.assertEqual(len(reloaded.open_promises()), 0)

        removed = reloaded.forget("火堆")
        self.assertEqual(removed, 1)

        bad_path = self.root / "corrupt.json"
        bad_path.write_text("{broken json", encoding="utf-8")
        bad_mem = SidekickMemoryStore(bad_path)
        self.assertFalse(bad_mem.durable)
        self.assertEqual(bad_mem.recall("任何事"), [])

    def test_dst_offline_activity_switches(self) -> None:
        for command, expected in (
            ("一起行动", "follow"), ("各自行动", "free"), ("自由活动", "free"),
            ("开启战斗", "combat"), ("关闭战斗", "combat_off"), ("做一锅肉丸", "cook"),
            ("建火坑", "build:firepit"), ("帮我建个冷火坑", "build:coldfirepit"),
            ("建一本", "build:researchlab"), ("造个烹饪锅", "build:cookpot"),
            ("别建火坑", None),
        ):
            with self.subTest(command=command):
                self.assertEqual(parse_dst_offline_directive(command)[0], expected)

    def test_dst_offline_supply_and_work_commands(self) -> None:
        brain = SidekickBrain(game_id="dont-starve-together",
                             memory=SidekickMemoryStore(self.root / "supplies.json"),
                             config_loader=lambda: ({"CoopUseModel": False}, {"OPENAI_BASE_URL": "http://localhost:1234"}))
        commands = {
            "查背包": "bag", "背包": "bag", "看看你包里": "bag", "你有什么？": "bag", "包里有什么？": "bag",
            "把木头给我": "give:log:0", "给我木头": "give:log:0", "给我 5 个木头": "give:log:5",
            "把石头给我": "give:rocks:0", "给我 200 个齿轮": "give:gears:99", "给我 pondfish": "give:pondfish:0",
            "把东西给我": "give:all:0", "把物资给我": "give:all:0", "交出物资": "give:all:0",
            "钓鱼": "fish", "去钓鱼": "fish", "挖树桩": "dig", "铲树桩": "dig",
            "建火坑": "build:firepit",
            "今天去哪": "outing:propose", "今天去哪儿？": "outing:propose", "附近有什么": "outing:propose",
            "走吧": "outing:accept", "换个地方": "outing:change", "算了": "outing:cancel",
        }
        for command, directive in commands.items():
            with self.subTest(command=command):
                result = brain.respond_chat(user_text=command, mode="chat", partner_name="小麦", world_snapshot={})
                self.assertEqual(result["directive"], directive)
                self.assertFalse(result["used_model"])
                if directive == "bag" or directive.startswith("outing:"):
                    self.assertEqual(result["reply"], "")  # The partner replies from the live world.

    def test_brain_offline_and_mock_llm_chat(self) -> None:
        mem = SidekickMemoryStore(self.root / "brain.json")
        # 1. Offline zero-key deterministic directive parsing + memory commands
        brain_off = SidekickBrain(
            game_id="dont-starve-together",
            memory=mem,
            config_loader=lambda: ({"CoopUseModel": False, "CoopPersona": "生存伙伴"}, {}),
        )
        r_chop = brain_off.respond_chat(user_text="去附近多砍点木头", mode="chat", partner_name="小麦", world_snapshot={"clock": {"day": 2}})
        self.assertEqual(r_chop["directive"], "chop")
        self.assertFalse(r_chop["used_model"])

        r_rem = brain_off.respond_chat(user_text="别吃我的大肉干", mode="remember", partner_name="小麦", world_snapshot={"clock": {"day": 2}})
        self.assertIn("记下来啦", r_rem["reply"])
        self.assertTrue(any("大肉干" in m["Text"] for m in mem.all_entries()))

        # 2. Mock OpenAI-compatible LLM server
        class MockLLM(BaseHTTPRequestHandler):
            def log_message(self, fmt, *args):
                return

            def do_POST(self):
                _ = self.rfile.read(int(self.headers.get("Content-Length", "0")))
                body = json.dumps({
                    "choices": [{
                        "message": {
                            "content": '{"reply":"放心，我这就回营地给火堆添两根原木！","directive":"fuel_fire"}'
                        }
                    }]
                }, ensure_ascii=False).encode("utf-8")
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
            brain_on = SidekickBrain(
                game_id="dont-starve-together",
                memory=mem,
                config_loader=lambda: (
                    {"CoopUseModel": True, "Model": "deepseek-chat", "CoopMaxModelCallsPerDay": 10},
                    {"DEEPSEEK_BASE_URL": f"http://127.0.0.1:{port}", "DEEPSEEK_API_KEY": "sk-test"},
                ),
            )
            res = brain_on.respond_chat(user_text="天快黑了", mode="chat", partner_name="小麦", world_snapshot={"clock": {"day": 2}})
            self.assertTrue(res["used_model"])
            self.assertEqual(res["directive"], "fuel_fire")
            self.assertIn("火堆", res["reply"])
        finally:
            llm.shutdown()
            llm.server_close()

    def test_model_chooses_chat_and_plan_directives(self) -> None:
        brain = SidekickBrain(
            game_id="dont-starve-together",
            memory=SidekickMemoryStore(self.root / "brain.json"),
            config_loader=lambda: ({"CoopUseModel": True, "CoopMaxModelCallsPerDay": 0},
                                   {"OPENAI_BASE_URL": "http://127.0.0.1:1234"}),
        )
        chats = (
            ("今天去哪儿？", "outing:propose:rock2", "outing:propose:rock2"),
            ("建火坑", "build:firepit", "build:firepit"),
            ("把木头给我", "give:log:5", "give:log:5"),
            ("帮我砍 6 根木头", "order:log:6", "order:log:6"),
            ("去钓鱼", "fish", "fish"),
            ("挖树桩", "dig", "dig"),
            ("包里有什么？", "bag", "bag"),
            ("各自行动", "none", None),  # The parser must not override the model's decision.
            ("今天真冷", "follow", None),
            ("陪我走一段", "follow", "follow"),
            ("给我物资", "give:all", "give:all:0"),
            ("给我木头", "give:log:120", "give:log:99"),
            ("帮我采点浆果", "order:berries:0", "order:berries:1"),
            ("试一试", "outing:propose:imaginary", None),
        )
        plans = (("build:firepit", "build:firepit"), ("fish", "fish"), ("dig", "dig"),
                 ("outing:propose:pond", "outing:propose:pond"), ("follow", None), ("outing:accept", None))
        cases = [("chat", *chat) for chat in chats] + [("plan", "dawn", *plan) for plan in plans]
        for mode, message, directive, expected in cases:
            with self.subTest(directive=directive, mode=mode), patch.object(brain, "_call_llm") as model:
                model.return_value = json.dumps({"directive": directive, "reply": "我已经想好了。"})
                result = brain.respond_chat(user_text=message, mode=mode, partner_name="小麦", world_snapshot={})
                sent = json.loads(model.call_args.args[-1])
                self.assertEqual(sent["reason" if mode == "plan" else "host_message"], message)
                self.assertEqual(result, {"directive": expected, "reply": "我已经想好了。", "used_model": True})

        for error in (OSError("unreachable"), '{"directive":'):
            with self.subTest(error=error), patch.object(brain, "_call_llm") as model:
                if isinstance(error, OSError):
                    model.side_effect = error
                else:
                    model.return_value = error
                result = brain.respond_chat(user_text="建火坑", mode="chat", partner_name="小麦", world_snapshot={})
                self.assertEqual((result["directive"], result["used_model"]), ("build:firepit", False))

    def test_model_configured_and_advertised_in_game_sync(self) -> None:
        cfg, env = {}, {}
        bridge = PushAdapterBridge(game_id="dont-starve-together", version="0.3.0", data_dir=self.root,
                                   config_loader=lambda: (cfg, env))
        for enabled, variables, expected in (
            (True, {}, False),
            (True, {"OPENAI_BASE_URL": "http://127.0.0.1:1234"}, True),
            (True, {"OPENAI_BASE_URL": "https://api.openai.com/v1", "OPENAI_API_KEY": "fixture"}, True),
            (False, {"OPENAI_BASE_URL": "http://127.0.0.1:1234", "OPENAI_API_KEY": "fixture"}, False),
        ):
            with self.subTest(enabled=enabled, variables=variables):
                cfg["CoopUseModel"] = enabled
                env.clear()
                env.update(variables)
                self.assertIs(bridge.brain.is_model_configured(), expected)
                self.assertIs(bridge.handle_game_sync({})["config"]["model_enabled"], expected)

    def test_autoplanning_reserves_model_budget_for_chat(self) -> None:
        cfg = {"CoopUseModel": False, "CoopMaxModelCallsPerDay": 6}
        env = {}
        book = SidekickMemoryStore(self.root / "plan.json")
        book.note(1, "preference", "先补营地木材")
        brain = SidekickBrain(game_id="dont-starve-together", memory=book, config_loader=lambda: (cfg, env))
        scene = {"clock": {"day": 1, "season": "spring"}, "companion": {"wetness": 23, "supplies": {"log": 1}}}
        silent = {"reply": "", "directive": None, "used_model": False}

        def ask(mode="plan"):
            return brain.respond_chat(mode=mode, user_text="dawn", partner_name="小麦", world_snapshot=scene)

        with patch.object(brain, "_call_llm", return_value='{"directive":"chop","reply":""}') as model:
            self.assertEqual(ask(), silent)
            cfg["CoopUseModel"] = True
            self.assertEqual(ask(), silent)
            model.assert_not_called()
            env["OPENAI_BASE_URL"] = "http://127.0.0.1:1234"

            with ThreadPoolExecutor(max_workers=8) as pool:
                results = list(pool.map(lambda _: ask(), range(8)))
            self.assertEqual(results.count(silent), 4)
            self.assertEqual(results.count({"reply": "", "directive": "chop", "used_model": True}), 4)
            sent = json.loads(model.call_args.args[-1])
            self.assertEqual((sent["reason"], sent["world"], sent["memories"]), ("dawn", scene, ["先补营地木材"]))
            self.assertFalse(ask("notice")["used_model"])
            self.assertTrue(all(ask("chat")["used_model"] for _ in range(2)))
            self.assertFalse(ask("chat")["used_model"])
            scene["clock"]["day"] = 2
            model.return_value = '{"directive":"follow","reply":""}'
            self.assertEqual(ask(), {"reply": "", "directive": None, "used_model": True})

    def test_dst_zero_model_budget_is_unlimited(self) -> None:
        cfg = {"CoopUseModel": True, "CoopMaxModelCallsPerDay": 0}
        brain = SidekickBrain(
            game_id="dont-starve-together", memory=SidekickMemoryStore(self.root / "unlimited.json"),
            config_loader=lambda: (cfg, {"OPENAI_BASE_URL": "http://127.0.0.1:1234"}),
        )

        def ask(mode: str, day: int = 1) -> bool:
            return brain.respond_chat(user_text="天亮了", mode=mode, partner_name="小麦",
                                      world_snapshot={"clock": {"day": day}})["used_model"]

        with patch.object(brain, "_call_llm", return_value='{"reply":"早啊","directive":"none"}'):
            self.assertTrue(all(ask(mode) for _ in range(15) for mode in ("plan", "chat")))
            cfg["CoopMaxModelCallsPerDay"] = 30
            self.assertFalse(ask("chat"))  # Unlimited calls still count toward a newly applied limit.
            self.assertTrue(ask("chat", day=2))

    def test_auto_plan_sync_skips_silent_orders(self) -> None:
        cfg = {"CoopUseModel": False}
        bridge = PushAdapterBridge(game_id="dont-starve-together", version="0.3.0", data_dir=self.root,
                                   config_loader=lambda: (cfg, {"OPENAI_BASE_URL": "http://127.0.0.1:1234"}))
        sync = {"session_id": "dst", "peers": [{"actor_id": "partner", "name": "小麦"}]}
        bridge.handle_game_sync(sync)
        event = {"kind": "auto_plan", "peer_id": "partner", "reason": "dawn", "turn": 7}

        # Run the worker inline to assert the exact orders on the next heartbeat.
        with patch("hub.push_bridge.threading.Thread") as worker, patch.object(
            bridge.brain, "_call_llm", return_value='{"directive":"mine","reply":""}'
        ):
            def run_reply():
                call = worker.call_args.kwargs
                call["target"](*call["args"])

            worker.return_value.start.side_effect = run_reply
            bridge.handle_game_sync({**sync, "events": [event]})
            self.assertEqual(bridge.handle_game_sync(sync)["orders"], [])
            cfg["CoopUseModel"] = True
            bridge.handle_game_sync({**sync, "events": [event]})
            order, = bridge.handle_game_sync(sync)["orders"]
            self.assertEqual((order["mode"], order["peer_id"], order["directive"], order["turn"]), ("plan", "partner", "mine", 7))

            bridge.handle_game_sync({**sync, "events": [{"kind": "host_chat", "peer_id": "partner",
                                                        "text": "把木头给我", "turn": 8, "caller_userid": "KU_asker"}]})
            order, = bridge.handle_game_sync(sync)["orders"]
            self.assertEqual((order["mode"], order["turn"], order["caller_userid"]), ("chat", 8, "KU_asker"))

    def test_dst_sync_webui_and_sdk_full_roundtrip(self) -> None:
        together_dir = self.root / "Together"
        together_dir.mkdir(parents=True, exist_ok=True)
        srv, state = webui_server.create_server(port=0, together_dir=together_dir)
        state.dst_connection_file = self.root / "dont-starve-together.json"
        token = "a" * 32
        port = srv.server_address[1]
        state.dst_connection_file.write_text(json.dumps({
            "protocol": "coop-bridge/v1",
            "game_id": "dont-starve-together",
            "url": f"http://127.0.0.1:{port}/adapters/dont-starve-together",
            "token": token,
        }), encoding="utf-8")
        th = threading.Thread(target=srv.serve_forever, daemon=True)
        th.start()
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

        def post_json(path: str, payload: dict, auth_token: str = "") -> dict:
            raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            req = urllib.request.Request(f"http://127.0.0.1:{port}{path}", data=raw, method="POST")
            req.add_header("Content-Type", "application/json")
            if auth_token:
                req.add_header("Authorization", f"Bearer {auth_token}")
            with opener.open(req, timeout=5) as resp:
                return json.loads(resp.read().decode("utf-8"))

        try:
            # 1. Simulate DST Lua Mod heartbeat sync
            sync1 = post_json("/api/adapter/dont-starve-together/sync", {
                "session_id": "dst-sess-1",
                "world_id": "world_abc",
                "clock": {"day": 3, "season": "autumn", "phase": "dusk", "date": "第 3 天 · 秋 · 黄昏"},
                "host": {"name": "威尔逊房主", "location": "永恒领域", "tile": [12, -8]},
                "peers": [{
                    "actor_id": "dst_partner_1",
                    "name": "小麦",
                    "persona": "生存伙伴",
                    "running": True,
                    "phase": "running",
                    "location": "地表",
                    "tile": [14, -7],
                    "vitals": {"hp": 145, "max_hp": 150, "energy": 120, "max_energy": 150},
                    "free_slots": 11,
                    "active_job": "砍树囤木头",
                    "permissions": ["gather", "chop", "mine", "fuel_fire", "store", "follow"],
                }],
                "game_data": {"online_count": 1, "partner_count": 1, "auto_summon": True, "season": "秋", "phase": "黄昏"},
                "events": [{"id": "e1", "kind": "peer_online", "actor_id": "dst_partner_1", "actor_name": "小麦", "text": "小麦来报道啦"}],
                "acks": [],
            }, auth_token=token)
            self.assertTrue(sync1["ok"])
            self.assertEqual(sync1["orders"], [])

            # 2. Verify standard Python SDK SidekickClient talks to DST seamlessly!
            cli = SidekickClient.from_file(state.dst_connection_file)
            obs = cli.observe()
            self.assertEqual(obs["game_id"], "dont-starve-together")
            self.assertTrue(obs["ready"])
            self.assertEqual(obs["live_state"]["peers"][0]["name"], "小麦")

            # 3. WebUI manual summon + permission toggle + chat queue orders for DST
            sum_res = post_json("/api/live/summon", {"game": "dont-starve-together"})
            self.assertEqual(sum_res["command_status"], "accepted")

            perm_res = post_json("/api/live/control", {
                "game": "dont-starve-together",
                "op": "set_perms",
                "peer_id": "dst_partner_1",
                "key": "combat",
                "enabled": True,
            })
            self.assertEqual(perm_res["command_status"], "accepted")

            chat_res = post_json("/api/live/chat", {
                "game": "dont-starve-together",
                "peer_id": "dst_partner_1",
                "mode": "chat",
                "text": "去多采点草和浆果",
            })
            self.assertEqual(chat_res["command_status"], "accepted")

            # 4. Next DST sync picks up all 3 queued orders!
            sync2 = post_json("/api/adapter/dont-starve-together/sync", {
                "session_id": "dst-sess-1",
                "world_id": "world_abc",
                "clock": {"day": 3, "season": "autumn", "phase": "dusk", "date": "第 3 天 · 秋 · 黄昏"},
                "peers": obs["live_state"]["peers"],
                "acks": [{"order_id": perm_res["order_id"], "accepted": True, "detail": "combat=开"}],
            }, auth_token=token)
            ops = [o["op"] for o in sync2["orders"]]
            self.assertEqual(ops, ["summon", "set_perms", "player_chat"])
            self.assertEqual(sync2["orders"][2]["peer_id"], "dst_partner_1")

            # 5. Receipt transitions to committed after DST ACK
            rec = cli.receipt(perm_res["command_id"])
            self.assertEqual(rec["command_status"], "committed")
            self.assertEqual(rec["detail"], "combat=开")

            # 6. Auto-detect in WebUI /api/live switches to DST when DST is online
            with opener.open(f"http://127.0.0.1:{port}/api/live", timeout=5) as resp:
                live = json.loads(resp.read().decode("utf-8"))
            self.assertEqual(live["game_id"], "dont-starve-together")
            self.assertTrue(live["connected"])
        finally:
            srv.shutdown()
            srv.server_close()

    def test_dst_lua_mod_files_present_and_balanced(self) -> None:
        mod_root = REPO_ROOT / "adapters" / "dont-starve-together" / "mod" / "game-sidekick-dst"
        required = [
            "modinfo.lua",
            "modmain.lua",
            "scripts/sidekick/policy.lua",
            "scripts/sidekick/bridge.lua",
            "scripts/sidekick/bridge_config.lua",
            "scripts/sidekick/outings.lua",
            "scripts/sidekick/kitchen.lua",
            "scripts/sidekick/supplies.lua",
            "scripts/components/sidekick_transfers.lua",
            "scripts/prefabs/sidekick_partner.lua",
            "scripts/brains/sidekick_partner_brain.lua",
            "scripts/stategraphs/SGsidekick_partner.lua",
            "scripts/widgets/sidekick_panel.lua",
        ]
        for rel in required:
            p = mod_root / rel
            self.assertTrue(p.is_file(), f"Missing DST Lua file: {rel}")
            text = p.read_text(encoding="utf-8")
            self.assertEqual(text.count("{"), text.count("}"), f"Unbalanced braces in {rel}")
            self.assertEqual(text.count("("), text.count(")"), f"Unbalanced parens in {rel}")
            self.assertEqual(text.count("["), text.count("]"), f"Unbalanced brackets in {rel}")
            # Ensure scripts/* never rely on modmain-only GLOBAL table
            if rel.startswith("scripts/"):
                self.assertNotIn("GLOBAL.", text, f"scripts/* must not reference GLOBAL. directly: {rel}")


    def test_dst_peer_banter_single_exchange_cooldown_and_gates(self) -> None:
        import time
        from hub.push_bridge import PushAdapterBridge

        cfg: dict[str, object] = {
            "Persona": "xiaomai",
            "CoopUseModel": False,
            "CoopPeerBanter": True,
            "CoopPeerBanterIntervalSeconds": 60.0,
        }
        bridge = PushAdapterBridge(
            game_id="dont-starve-together",
            version="0.5.1",
            data_dir=Path(self.tmp.name) / "banter-data",
            config_loader=lambda: (cfg, {}),
            banter_interval_s=60.0,
        )

        peers = [
            {
                "actor_id": "dst_partner_1",
                "name": "小麦",
                "running": True,
                "turn": 2,
                "shard_id": "Master",
                "location": "地表",
                "activity": "autonomous",
                "active_job": "自主求生",
                "free_slots": 8,
                "vitals": {"hp": 140, "energy": 130},
                "permissions": ["gather", "chop", "mine", "store", "cook"],
                "camp_structures": ["treasurechest", "cookpot"],
            },
            {
                "actor_id": "dst_partner_2",
                "name": "阿渔",
                "running": True,
                "turn": 1,
                "shard_id": "Master",
                "location": "地表",
                "activity": "chop",
                "active_job": "砍树",
                "free_slots": 8,
                "vitals": {"hp": 150, "energy": 140},
                "permissions": ["gather", "chop", "mine", "store", "cook"],
                "camp_structures": ["treasurechest", "cookpot"],
            },
        ]
        base_payload = {
            "session_id": "dst-banter-1",
            "world_id": "world-banter",
            "clock": {"day": 2, "season": "autumn", "phase": "day", "date": "第 2 天 · 秋 · 白天"},
            "peers": peers,
            "events": [],
            "acks": [],
        }

        # Disabled gate: no banter when CoopPeerBanter=False
        cfg["CoopPeerBanter"] = False
        bridge.handle_game_sync(base_payload)
        time.sleep(0.05)
        self.assertEqual(bridge.observe()["game_data"]["peer_banter_count"], 0)

        # Single running peer gate: no banter when fewer than 2 running peers
        cfg["CoopPeerBanter"] = True
        bridge.handle_game_sync({**base_payload, "peers": [peers[0]]})
        time.sleep(0.05)
        self.assertEqual(bridge.observe()["game_data"]["peer_banter_count"], 0)

        # Two running peers trigger strictly 1 initiator + 1 responder exchange (offline, zero key)
        bridge.handle_game_sync(base_payload)
        deadline = time.monotonic() + 3.0
        while time.monotonic() < deadline and bridge.observe()["game_data"]["peer_banter_count"] < 1:
            time.sleep(0.02)
        self.assertEqual(bridge.observe()["game_data"]["peer_banter_count"], 1)

        # Queue a player command before draining sync: player order must be delivered ahead of banter
        bridge.chat({"peer_id": "dst_partner_1", "text": "过来", "mode": "chat"})
        sync2 = bridge.handle_game_sync(base_payload)
        ops = [(o["op"], o.get("mode"), o.get("peer_id"), o.get("turn")) for o in sync2["orders"]]
        self.assertEqual(ops[0][0], "player_chat")
        banter_orders = [o for o in sync2["orders"] if o.get("mode") == "banter"]
        self.assertEqual(len(banter_orders), 2)
        self.assertEqual([o["peer_id"] for o in banter_orders], ["dst_partner_1", "dst_partner_2"])
        self.assertEqual([o["turn"] for o in banter_orders], [2, 1])
        self.assertEqual(banter_orders[0]["directive"], "mine")

        # Cooldown + anti-loop: subsequent syncs within 60s never trigger a 3rd turn
        sync3 = bridge.handle_game_sync(base_payload)
        time.sleep(0.05)
        self.assertEqual(sync3["orders"], [])
        self.assertEqual(bridge.observe()["game_data"]["peer_banter_count"], 1)
        banter_events = [e for e in bridge.events()["events"] if e.get("data", {}).get("banter")]
        self.assertEqual(len(banter_events), 2)
        self.assertEqual(banter_events[0]["data"].get("to"), "阿渔")
        self.assertEqual(banter_events[1]["data"].get("reply_to"), "小麦")

    def test_dst_peer_banter_llm_and_player_budget_reserve(self) -> None:
        cfg = {
            "Persona": "xiaomai",
            "Model": "test-model",
            "CoopUseModel": True,
            "CoopMaxModelCallsPerDay": 1,  # proactive cap is 4*limit//5 = 0, reserving budget for player chat
        }
        mem = SidekickMemoryStore(Path(self.tmp.name) / "banter-llm-mem.json")
        calls: list[dict[str, object]] = []

        class StubBrain(SidekickBrain):
            def _call_llm(self, url, api_key, api_mode, model, system_prompt, user_text):
                calls.append(json.loads(user_text))
                return json.dumps({"reply": "你先砍树，我去挖石头。", "directive": "mine"}, ensure_ascii=False)

        speaker = {
            "actor_id": "p1", "name": "小麦", "activity": "autonomous", "active_job": "自主求生",
            "free_slots": 8, "vitals": {"hp": 150, "energy": 150},
            "permissions": ["gather", "mine"], "camp_structures": [],
        }
        partner = {
            "actor_id": "p2", "name": "阿渔", "activity": "chop", "active_job": "砍树",
            "free_slots": 8, "vitals": {"hp": 150, "energy": 140},
            "permissions": ["gather", "chop"], "camp_structures": [],
        }
        clock = {"day": 1, "phase": "day"}

        # With limit=1 (proactive cap=0), proactive banter falls back locally without calling LLM
        brain_reserved = StubBrain(game_id="dont-starve-together", config_loader=lambda: (cfg, {"DEEPSEEK_API_KEY": "sk-test"}), memory=mem)
        reply_r, dir_r, used_r = brain_reserved.respond_peer_banter(
            speaker=speaker, partner=partner, clock=clock, memory=mem
        )
        self.assertFalse(used_r)
        self.assertEqual(calls, [])
        self.assertTrue(reply_r)
        self.assertEqual(dir_r, "mine")

        # With higher daily budget, LLM banter runs and validates directive against allowed set
        cfg["CoopMaxModelCallsPerDay"] = 20
        reply_m, dir_m, used_m = brain_reserved.respond_peer_banter(
            speaker=speaker, partner=partner, clock=clock, memory=mem
        )
        self.assertTrue(used_m)
        self.assertEqual(len(calls), 1)
        self.assertEqual(calls[0]["mode"], "banter")
        self.assertEqual(reply_m, "你先砍树，我去挖石头。")
        self.assertEqual(dir_m, "mine")

if __name__ == "__main__":
    unittest.main()
