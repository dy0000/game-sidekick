"""Automated tests for the shared multi-game AI Hub and Don't Starve Together adapter."""
from __future__ import annotations

import importlib.util
import json
import os
import subprocess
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
from hub.games import dont_starve_together as dst
from hub.llm import validate_model_base_url
from hub.memory import MIRROR
from protocol.conformance.run import run as check_conformance
from webui import server as webui_server


class HubAndDstAdapterTest(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        self.addCleanup(self.tmp.cleanup)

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

    def _reference_memory(self):
        spec = importlib.util.spec_from_file_location("memory_provider", REPO_ROOT / "examples/memory-provider-python/server.py")
        provider = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(provider)
        token = "test-memory-token"
        server, store = provider.create_server("127.0.0.1", 0, self.root / "memory.db", token)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(store.close)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        (self.root / "memory.key").write_text(json.dumps({"token": token}), encoding="utf-8")
        cfg = {"CoopMemoryProvider": "http", "CoopMemoryTokenFile": "memory.key",
               "CoopMemoryEndpoint": f"http://127.0.0.1:{server.server_address[1]}"}
        bridge = PushAdapterBridge(profile=dst, version=dst.installed_version,
                                   data_dir=self.root / "data", config_loader=lambda: (cfg, {}))
        self.addCleanup(bridge.close)
        return store, cfg, bridge, token

    def test_dst_memory_provider_modes_against_reference_server(self) -> None:
        store, cfg, bridge, token = self._reference_memory()
        heartbeat = {"world_id": "forest", "clock": {"day": 2}}
        bridge.handle_game_sync({**heartbeat, "events": [
            {"id": "summary", "kind": "work_summary", "actor_id": "mai", "text": "Built a fire pit"},
        ]})
        MIRROR.submit(lambda: None).result(timeout=5)
        ns = "dont-starve-together:forest:mai"
        self.assertEqual(store.recall(ns, "fire pit", day=2)[0]["text"], "Built a fire pit")
        with bridge._lock:
            book = bridge._peer_book_locked("mai")
            other = bridge._peer_book_locked("yu")
        self.assertEqual(book.recall("fire pit", current_day=2)[0]["Text"], "Built a fire pit")
        self.assertEqual(other.recall("fire pit", current_day=2), [])
        self.assertFalse(book.path.exists())
        self.assertEqual(book.forget("fire pit"), 1)

        cases = json.loads((REPO_ROOT / "protocol/fixtures/memory-provider-cases.json").read_text(encoding="utf-8"))
        example = SidekickMemoryStore(self.root / "provider-example.json", provider="http",
                                      endpoint=cfg["CoopMemoryEndpoint"], token=token, namespace=cases[0]["request"]["ns"],
                                      companion=cases[0]["request"]["companion"])
        for case in cases:
            op, req, expected = case["op"], case["request"], case["response"]
            if op == "note":
                self.assertIsNotNone(example.note(req["day"], req["kind"], req["text"]))
            elif op == "recall":
                entries = example.recall(req["query"], current_day=req["day"], limit=req["limit"], planning=req["planning"])
                self.assertEqual([(entry["Day"], entry["Kind"], entry["Text"]) for entry in entries],
                                 [(entry["day"], entry["kind"], entry["text"]) for entry in expected["entries"]])
            elif op == "resolve":
                self.assertEqual(example.resolve_promise(req["match"]), expected["ok"])
            elif op == "forget":
                self.assertEqual(example.forget(req["keyword"]), expected["removed"])
        self.assertFalse(example.path.exists())

        cfg.update(CoopMemoryProvider="hybrid", CoopMemoryTokenFile="")
        with patch.dict("os.environ", {"GAME_SIDEKICK_MEMORY_TOKEN": token}):
            bridge.handle_game_sync(heartbeat)
        with bridge._lock:
            book = bridge._peer_book_locked("mai")
        book.note(2, "preference", "Keep flint")
        MIRROR.submit(lambda: None).result(timeout=5)
        self.assertEqual(store.recall(ns, "flint", day=2)[0]["text"], "Keep flint")
        self.assertTrue(book.path.is_file())
        offline = SidekickMemoryStore(book.path, provider="hybrid", endpoint=cfg["CoopMemoryEndpoint"],
                                     namespace=ns, token="wrong-token")
        with self.assertLogs("hub.memory", level="WARNING") as failures:
            self.assertEqual(offline.recall("flint", current_day=2)[0]["Text"], "Keep flint")
            self.assertEqual(offline.recall("flint", current_day=2)[0]["Text"], "Keep flint")
        self.assertEqual(len(failures.output), 1)

        cfg["CoopMemoryProvider"] = "none"
        bridge.handle_game_sync(heartbeat)
        with bridge._lock:
            disabled = bridge._peer_book_locked("mai")
        self.assertIsNone(disabled.note(2, "preference", "Keep no notes"))
        self.assertEqual(disabled.recall("flint", current_day=2), [])

    def test_forget_validates_text_and_reports_failures(self) -> None:
        store, cfg, bridge, _ = self._reference_memory()
        cfg.update(CoopMemoryProvider="hybrid", CoopSharedMemory=True, CoopPersona="小鲸")
        bridge.handle_game_sync({"world_id": "forest"})
        book = bridge.memory

        def forget(text):
            return bridge.brain.respond_chat(user_text=text, mode="forget", partner_name="麦",
                                             world_snapshot={})["reply"]

        book.note(1, "preference", "保留火堆", tag="host_pref")
        MIRROR.submit(lambda: None).result(timeout=5)
        with patch.object(book, "_post") as post:
            for short in (" _ ", "%", "火", "[火]", "İ"):
                self.assertIn("至少 2", forget(short))
            post.assert_not_called()
        for tag in ("host_pref", "pref", "st_"):
            self.assertEqual(book.forget(tag), 0)
        self.assertEqual(len(book.all_entries()), 1)
        self.assertEqual(len(store.recall(book.namespace, "火堆", 1, companion="小鲸")), 1)

        # No local entry anywhere. Only the provider can confirm this removal.
        store.note("dont-starve-together:caves:peer", 1, "find", "地下蝙蝠", companion="小鲸")
        self.assertIn("本地删除 0 条，远程删除 1 条", forget("蝙蝠"))
        self.assertIn("没有", forget("蝙蝠"))
        self.assertEqual(book.recall("蝙蝠"), [])
        book.token_path = self.root / "missing.key"
        with self.assertLogs("hub.memory", level="WARNING"):
            self.assertIn("未能确认", forget("蝙蝠"))
        self.assertIn("本地已删除 1 条", forget("火堆"))
        self.assertEqual(book.all_entries(), [])
        self.assertEqual(len(store.recall(book.namespace, "火堆", 1, companion="小鲸")), 1)

    def test_shared_forget_only_removes_enrolled_dst_copies_across_worlds(self) -> None:
        store, cfg, bridge, token = self._reference_memory()
        cfg.update(CoopMemoryProvider="hybrid", CoopSharedMemory=True, CoopPersona="小鲸")

        def peer(world, actor="mai"):
            bridge.handle_game_sync({"world_id": world})
            with bridge._lock:
                return bridge._peer_book_locked(actor)

        cfg["CoopSharedMemory"] = False
        private = peer("private")
        private.note(1, "find", "oak private")
        peer("old").note(1, "find", "oak unshared")
        cfg.update(CoopSharedMemory=True, CoopPersona="鲸鱼")
        other = peer("other")
        other.note(1, "find", "oak other persona")
        peer("old").note(1, "find", "oak old persona")
        cfg["CoopPersona"] = "小鲸"
        old = peer("old")
        old.note(1, "find", "oak shared")
        old.note(1, "find", "keep this", tag="oak")
        detached = peer("detached")
        detached.note(1, "find", "oak detached")
        MIRROR.submit(lambda: None).result(timeout=5)
        cfg["CoopSharedMemory"] = False
        peer("detached").recall("oak")
        cfg["CoopSharedMemory"] = True
        same = peer("new", "yu")
        same.note(1, "find", "oak same world")
        current = peer("new")
        mc = SidekickMemoryStore(old.path.parent / "minecraft-data.json", provider="hybrid",
                                 namespace="minecraft:server:25565:local", endpoint=cfg["CoopMemoryEndpoint"],
                                 token=token, companion="小鲸")
        mc.note(1, "find", "oak other game")
        untouched = {book.path: book.path.read_bytes() for book in (private, other, detached, same, mc)}
        original = peer("forest")
        original.note(1, "preference", "oak forest")
        # The preceding background notes must not arrive after the forget.
        self.assertGreaterEqual(current.forget("OAK"), 2)
        self.assertEqual(current.forget("oak"), 0)
        for path, data in untouched.items():
            self.assertEqual(path.read_bytes(), data)
        self.assertEqual([e["Text"] for e in old.all_entries()], ["oak unshared", "oak old persona", "keep this"])
        self.assertEqual(original.all_entries(), [])
        original.note(2, "find", "new flint")
        MIRROR.submit(lambda: None).result(timeout=5)
        reloaded = peer("forest")
        self.assertEqual([e["Text"] for e in reloaded.all_entries()], ["new flint"])
        self.assertFalse(any("oak forest" in e["Text"] for e in reloaded.recall("oak")))
        self.assertFalse(any("oak forest" in e["text"] for e in store.recall(original.namespace, "oak", 2,
                                                                              companion="小鲸")))

    def test_shared_forget_skips_damaged_files_and_does_not_block_later_writes(self) -> None:
        _, cfg, bridge, _ = self._reference_memory()
        cfg.update(CoopMemoryProvider="hybrid", CoopSharedMemory=True, CoopPersona="小鲸")
        bridge.handle_game_sync({"world_id": "forest"})
        old = bridge.memory
        old.note(1, "preference", "oak grove")
        bridge.handle_game_sync({"world_id": "caves"})
        current = bridge.memory
        arrived, release = threading.Event(), threading.Event()
        original_post = current._post

        def slow_post(op, **fields):
            arrived.set()
            release.wait(3)
            return original_post(op, **fields)

        with patch.object(current, "_post", slow_post), ThreadPoolExecutor(2) as pool:
            deletion = pool.submit(current.forget_result, "oak")
            try:
                self.assertTrue(arrived.wait(2))
                pool.submit(old.note, 2, "preference", "oak again").result(timeout=1)
            finally:
                release.set()
            result = deletion.result(timeout=3)
            self.assertEqual((result.local, result.remote, result.error), (1, 1, ""))
        MIRROR.submit(lambda: None).result(timeout=5)
        self.assertEqual([e["Text"] for e in old.recall("oak")], ["oak again"])

        damaged = '[{"Text":"oak again"}, null]'
        old.path.write_text(damaged, encoding="utf-8")
        with self.assertLogs("hub.memory", level="WARNING"):
            failed = current.forget_result("oak")
        self.assertEqual((failed.local, failed.remote, failed.error), (0, 1, "forget_local_failed"))
        self.assertEqual(old.path.read_text(encoding="utf-8"), damaged)

    def test_dst_and_minecraft_share_with_the_same_opted_in_persona(self) -> None:
        spec = importlib.util.spec_from_file_location("memory_provider", REPO_ROOT / "examples/memory-provider-python/server.py")
        provider = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(provider)
        token = "test-shared-memory-token"
        server, store = provider.create_server("127.0.0.1", 0, self.root / "shared.db", token)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(store.close)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)

        token_path = "~/.game-sidekick/shared-memory/token.txt"
        token_file = self.root / token_path[2:]
        token_file.parent.mkdir(parents=True)
        token_file.write_text(token, encoding="utf-8")
        env = {**os.environ, "HOME": str(self.root), "USERPROFILE": str(self.root)}
        cfg = {"CoopMemoryProvider": "http", "CoopSharedMemory": True, "CoopPersona": " 小鲸 ",
               "CoopMemoryTokenFile": token_path, "CoopMemoryEndpoint": f"http://127.0.0.1:{server.server_address[1]}"}
        bridge = PushAdapterBridge(profile=dst, version=dst.installed_version,
                                   data_dir=self.root / "dst" / "data", config_loader=lambda: (cfg, {}))
        self.addCleanup(bridge.close)

        def dst_book():
            with patch.dict(os.environ, env):
                bridge.handle_game_sync({"world_id": "forest"})
                with bridge._lock:
                    return bridge._peer_book_locked("peer")

        self.assertIsNotNone(dst_book().note(10, "find", "Found an oak grove"))
        mc_dir = self.root / "minecraft"
        mc_dir.mkdir()
        (mc_dir / "config.json").write_text(json.dumps({**cfg, "CoopPersona": "小鲸"}), encoding="utf-8")
        script = """
            import assert from 'node:assert/strict'
            import { MemoryStore } from './adapters/minecraft/src/memory.js'
            import { loadConfig } from './adapters/minecraft/src/runtime.js'
            const memory = new MemoryStore(loadConfig({ configDir: process.argv[1] }).memory)
            if (process.argv[2] === 'joined') {
              const [note] = await memory.recall('oak')
              assert.match(note.content, /^【饥荒联机版·那边的发现·刚才】Found an oak grove$/)
              assert.ok(await memory.note('Found a quartz vein', { kind: 'find', day: 99 }))
            } else {
              assert.deepEqual(await memory.recall('oak'), [])
              assert.equal((await memory.recall('quartz', { day: 99 }))[0].content, 'Found a quartz vein')
            }
        """

        def minecraft(phase):
            result = subprocess.run(["node", "--input-type=module", "-e", script, str(mc_dir), phase],
                                    cwd=REPO_ROOT, env=env, capture_output=True, text=True, encoding="utf-8", timeout=10)
            self.assertEqual(result.returncode, 0, result.stderr)

        minecraft("joined")
        self.assertEqual(dst_book().recall("quartz")[0]["Text"], "【我的世界·那边的发现·刚才】Found a quartz vein")
        cfg["CoopSharedMemory"] = False
        detached = dst_book()
        self.assertEqual(detached.recall("quartz"), [])
        self.assertEqual(detached.recall("oak", current_day=10)[0]["Text"], "Found an oak grove")
        minecraft("detached")

    def test_hybrid_recall_leaves_room_for_relevant_shared_memory(self) -> None:
        book = SidekickMemoryStore(self.root / "hybrid.json", provider="hybrid")
        for i in range(6):
            book.note(1, "find", f"Gathered berries at camp {i}")
        shared = {"Kind": "find", "Day": 1, "Text": "【我的世界】Found an oak grove", "SourceGame": "minecraft"}
        with patch.object(book, "_remote_recall", return_value=[shared]):
            self.assertEqual(book.recall("oak", limit=6), [shared])

    def test_shared_model_urls(self) -> None:
        cases = json.loads((REPO_ROOT / "protocol/fixtures/model-url-cases.json").read_text(encoding="utf-8"))
        for case in cases:
            with self.subTest(case=case["name"]):
                if case["expected"] is None:
                    with self.assertRaises(ValueError):
                        validate_model_base_url(case["base_url"], case["api_mode"])
                else:
                    expected = case["expected"]
                    self.assertEqual(validate_model_base_url(case["base_url"], case["api_mode"]),
                                     (expected["url"], expected["is_loopback"]))

    def test_brain_offline_and_mock_llm_chat(self) -> None:
        mem = SidekickMemoryStore(self.root / "brain.json")
        # 1. Offline chat is delegated to Lua; memory commands stay in the Hub
        brain_off = SidekickBrain(
            profile=dst,
            memory=mem,
            config_loader=lambda: ({"CoopUseModel": False, "CoopPersona": "生存伙伴"}, {}),
        )
        r_chop = brain_off.respond_chat(user_text="去附近多砍点木头", mode="chat", partner_name="小麦", world_snapshot={"clock": {"day": 2}})
        self.assertIsNone(r_chop["directive"])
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
                profile=dst,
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
            profile=dst,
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
            with self.subTest(directive=directive, mode=mode), patch("hub.brain.call_llm") as model:
                model.return_value = json.dumps({"directive": directive, "reply": "我已经想好了。"})
                result = brain.respond_chat(user_text=message, mode=mode, partner_name="小麦", world_snapshot={})
                sent = json.loads(model.call_args.args[-1])
                self.assertEqual(sent["reason" if mode == "plan" else "host_message"], message)
                self.assertEqual(result, {"directive": expected, "reply": "我已经想好了。", "used_model": True})

        for error in (OSError("unreachable"), '{"directive":'):
            with self.subTest(error=error), patch("hub.brain.call_llm") as model:
                if isinstance(error, OSError):
                    model.side_effect = error
                else:
                    model.return_value = error
                result = brain.respond_chat(user_text="建火坑", mode="chat", partner_name="小麦", world_snapshot={})
                self.assertEqual((result["directive"], result["used_model"]), (None, False))

    def test_model_configured_and_advertised_in_game_sync(self) -> None:
        cfg, env = {}, {}
        bridge = PushAdapterBridge(profile=dst, version=dst.installed_version, data_dir=self.root,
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
        brain = SidekickBrain(profile=dst, memory=book, config_loader=lambda: (cfg, env))
        scene = {"clock": {"day": 1, "season": "spring"}, "companion": {"wetness": 23, "supplies": {"log": 1}}}
        silent = {"reply": "", "directive": None, "used_model": False}

        def ask(mode="plan"):
            return brain.respond_chat(mode=mode, user_text="dawn", partner_name="小麦", world_snapshot=scene)

        with patch("hub.brain.call_llm", return_value='{"directive":"chop","reply":""}') as model:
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
            profile=dst, memory=SidekickMemoryStore(self.root / "unlimited.json"),
            config_loader=lambda: (cfg, {"OPENAI_BASE_URL": "http://127.0.0.1:1234"}),
        )

        def ask(mode: str, day: int = 1) -> bool:
            return brain.respond_chat(user_text="天亮了", mode=mode, partner_name="小麦",
                                      world_snapshot={"clock": {"day": day}})["used_model"]

        with patch("hub.brain.call_llm", return_value='{"reply":"早啊","directive":"none"}'):
            self.assertTrue(all(ask(mode) for _ in range(15) for mode in ("plan", "chat")))
            cfg["CoopMaxModelCallsPerDay"] = 30
            self.assertFalse(ask("chat"))  # Unlimited calls still count toward a newly applied limit.
            self.assertTrue(ask("chat", day=2))

    def test_auto_plan_sync_skips_silent_orders(self) -> None:
        cfg = {"CoopUseModel": False}
        bridge = PushAdapterBridge(profile=dst, version=dst.installed_version, data_dir=self.root,
                                   config_loader=lambda: (cfg, {"OPENAI_BASE_URL": "http://127.0.0.1:1234"}))
        sync = {"session_id": "dst", "peers": [{"actor_id": "partner", "name": "小麦"}]}
        bridge.handle_game_sync(sync)
        event = {"kind": "auto_plan", "peer_id": "partner", "reason": "dawn", "turn": 7}

        # Use the real reply worker and wait for each submitted task before the next heartbeat.
        def wait_for_reply(fn, item):
            future = submit(fn, item)
            future.result(timeout=5)
            return future

        submit = bridge._replies.submit
        self.addCleanup(bridge.close)
        with patch.object(bridge._replies, "submit", side_effect=wait_for_reply), patch(
            "hub.brain.call_llm", return_value='{"directive":"mine","reply":""}'
        ):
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
            cfg["CoopUseModel"] = False
            bridge.handle_game_sync({**sync, "events": [{"kind": "host_chat", "peer_id": "partner",
                                                        "text": "建火坑", "turn": 9}]})
            order, = bridge.handle_game_sync(sync)["orders"]
            self.assertEqual((order["mode"], order["directive"], order["fallback_text"]), ("chat", "", "建火坑"))


    def test_dst_chat_accepts_studio_request_without_session_id(self) -> None:
        bridge = PushAdapterBridge(profile=dst, version=dst.installed_version, data_dir=self.root,
                                   config_loader=lambda: ({}, {}))
        self.addCleanup(bridge.close)
        sync = {"session_id": "dst-session", "peers": [{"actor_id": "partner", "name": "小麦"}]}
        bridge.handle_game_sync(sync)
        request = {"command_id": "studio-chat", "peer_id": "partner", "text": "你好"}
        receipt = bridge.chat(request)
        self.assertEqual(receipt["command_status"], "accepted")
        self.assertEqual(receipt["session_id"], sync["session_id"])
        bridge.handle_game_sync({**sync, "acks": [{"order_id": receipt["order_id"], "accepted": True}]})
        self.assertEqual(bridge.chat(request), bridge.receipt(receipt["command_id"]))

    def test_rejected_order_ack_without_reason_has_rejection_code(self) -> None:
        bridge = PushAdapterBridge(profile=dst, version=dst.installed_version, data_dir=self.root,
                                   config_loader=lambda: ({}, {}))
        self.addCleanup(bridge.close)
        sync = {"session_id": "dst-session", "peers": [{"actor_id": "partner", "name": "小麦"}]}
        bridge.handle_game_sync(sync)
        receipt = bridge.chat({"command_id": "rejected-chat", "peer_id": "partner", "text": "你好"})
        bridge.handle_game_sync({**sync, "acks": [{"order_id": receipt["order_id"], "accepted": False}]})
        rejected = bridge.receipt(receipt["command_id"])
        self.assertEqual((rejected["command_status"], rejected["rejection_code"]), ("rejected", "order_rejected"))

    def test_dst_sync_webui_and_sdk_full_roundtrip(self) -> None:
        together_dir = self.root / "Together"
        together_dir.mkdir(parents=True, exist_ok=True)
        srv, state = webui_server.create_server(port=0, together_dir=together_dir)
        state.connection_files[dst.GAME_ID] = self.root / "dont-starve-together.json"
        token = "a" * 32
        port = srv.server_address[1]
        state.connection_files[dst.GAME_ID].write_text(json.dumps({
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
            check_conformance(f"http://127.0.0.1:{port}/adapters/dont-starve-together", token)

            # 2. Verify standard Python SDK SidekickClient talks to DST seamlessly!
            cli = SidekickClient.from_file(state.connection_files[dst.GAME_ID])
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
                "command_id": "permission-toggle",
                "peer_id": "dst_partner_1",
                "key": "combat",
                "enabled": True,
            })
            self.assertEqual(perm_res["command_status"], "accepted")

            chat_res = post_json("/api/live/chat", {
                "game": "dont-starve-together",
                "peer_id": "dst_partner_1",
                "mode": "chat",
                "command_id": "test-chat",
                "text": "去多采点草和浆果",
            })
            self.assertEqual(chat_res["command_status"], "accepted")

            # 4. Next DST sync picks up all 3 queued orders!
            sync2 = post_json("/api/adapter/dont-starve-together/sync", {
                "session_id": "dst-sess-1",
                "world_id": "world_abc",
                "clock": {"day": 3, "season": "autumn", "phase": "dusk", "date": "第 3 天 · 秋 · 黄昏"},
                "peers": obs["live_state"]["peers"],
            }, auth_token=token)
            ops = [o["op"] for o in sync2["orders"]]
            self.assertEqual(ops, ["summon", "set_perms", "player_chat"])
            self.assertEqual(sync2["orders"][2]["peer_id"], "dst_partner_1")

            heartbeat = {"session_id": "dst-sess-1", "world_id": "world_abc", "peers": obs["live_state"]["peers"]}
            path = "/api/adapter/dont-starve-together/sync"
            self.assertEqual(post_json(path, heartbeat, token)["orders"], sync2["orders"])
            after_ack = post_json(path, {**heartbeat, "acks": [
                {"order_id": perm_res["order_id"], "accepted": True, "detail": "combat=开"},
            ]}, token)
            self.assertEqual([o["op"] for o in after_ack["orders"]], ["summon", "player_chat"])
            rec = cli.receipt(perm_res["command_id"])
            self.assertEqual(rec["command_status"], "committed")
            self.assertEqual(rec["detail"], "combat=开")
            self.assertEqual(cli.set_perm("combat", True, peer_id="dst_partner_1",
                                          command_id=perm_res["command_id"]), rec)

            # 6. Auto-detect in WebUI /api/live switches to DST when DST is online
            with opener.open(f"http://127.0.0.1:{port}/api/live", timeout=5) as resp:
                live = json.loads(resp.read().decode("utf-8"))
            self.assertEqual(live["game_id"], "dont-starve-together")
            self.assertTrue(live["connected"])
            with patch("hub.push_bridge.time.monotonic", return_value=state.push_bridges[dst.GAME_ID]._last_sync_at + 121):
                self.assertEqual(post_json(path, heartbeat, token)["orders"], [])
            self.assertEqual(cli.receipt(chat_res["command_id"])["rejection_code"], "order_timeout")
            self.assertTrue(any(e["data"].get("command_id") == chat_res["command_id"] and e["kind"] == "alert"
                                for e in cli.events()["events"]))
        finally:
            srv.shutdown()
            srv.server_close()

    def test_dst_lua_mod_files_present(self) -> None:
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
            profile=dst,
            version=dst.installed_version,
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
        chat = bridge.chat({"peer_id": "dst_partner_1", "text": "过来", "mode": "chat",
                            "session_id": base_payload["session_id"], "command_id": "banter-interrupt"})
        sync2 = bridge.handle_game_sync(base_payload)
        ops = [(o["op"], o.get("mode"), o.get("peer_id"), o.get("turn")) for o in sync2["orders"]]
        self.assertEqual(ops[0][0], "player_chat")
        banter_orders = [o for o in sync2["orders"] if o.get("mode") == "banter"]
        self.assertEqual(len(banter_orders), 2)
        self.assertEqual([o["peer_id"] for o in banter_orders], ["dst_partner_1", "dst_partner_2"])
        self.assertEqual([o["turn"] for o in banter_orders], [2, 1])
        self.assertEqual(banter_orders[0]["directive"], "mine")

        # Cooldown + anti-loop: subsequent syncs within 60s never trigger a 3rd turn
        sync3 = bridge.handle_game_sync({**base_payload, "acks": [{"order_id": chat["order_id"], "accepted": True}]})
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

        def complete(url, api_mode, api_key, model, system_prompt, user_text):
            calls.append(json.loads(user_text))
            return json.dumps({"reply": "你先砍树，我去挖石头。", "directive": "mine"}, ensure_ascii=False)

        model = patch("hub.brain.call_llm", side_effect=complete)
        model.start()
        self.addCleanup(model.stop)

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
        brain_reserved = SidekickBrain(profile=dst, config_loader=lambda: (cfg, {"DEEPSEEK_API_KEY": "sk-test"}), memory=mem)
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
