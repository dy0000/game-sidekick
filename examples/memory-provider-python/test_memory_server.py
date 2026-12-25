"""Unit & HTTP contract tests for the reference SQLite memory-provider/v1 server."""
from __future__ import annotations

import json
import sqlite3
import tempfile
import threading
import time
import unittest
import urllib.error
import urllib.request
from pathlib import Path

from server import create_server

SDV = "stardew-valley:farm:host:guest"
DST = "dont-starve-together:forest:peer"
MC = "minecraft:server:25565:local"
PERSONA = "小鲸"


class MemoryProviderServerTest(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.token = "test-memory-token-123456"
        self.srv, self.store = create_server("127.0.0.1", 0, Path(self.tmp.name) / "mem.db", self.token)
        self.port = self.srv.server_address[1]
        self.thread = threading.Thread(target=self.srv.serve_forever, daemon=True)
        self.thread.start()
        self.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def tearDown(self) -> None:
        self.srv.shutdown()
        self.srv.server_close()
        self.store.close()
        self.tmp.cleanup()

    def post(self, path: str, body: dict, token: str | None = None) -> dict:
        data = json.dumps(body).encode("utf-8")
        req = urllib.request.Request(f"http://127.0.0.1:{self.port}{path}", data=data, method="POST")
        req.add_header("Content-Type", "application/json")
        auth = self.token if token is None else token
        if auth:
            req.add_header("Authorization", f"Bearer {auth}")
        with self.opener.open(req, timeout=5) as resp:
            return json.loads(resp.read().decode("utf-8"))

    def shared_note(self, ns: str, kind: str, text: str, *, companion: str = PERSONA, day: int = 99, **fields) -> None:
        self.assertTrue(self.post("/memory/v1/note", dict(ns=ns, kind=kind, text=text, day=day,
                                                         companion=companion, **fields))["ok"])

    def shared_recall(self, ns: str, query: str, *, companion: str | None = PERSONA, day: int = 4, **fields) -> list[dict]:
        body = dict(ns=ns, query=query, day=day, **fields)
        if companion is not None:
            body["companion"] = companion
        return self.post("/memory/v1/recall", body)["entries"]

    def test_auth_rejects_missing_token(self) -> None:
        with self.assertRaises(urllib.error.HTTPError) as ctx:
            self.post("/memory/v1/note", {"ns": "g:1", "day": 1, "kind": "preference", "text": "test"}, token="")
        self.assertEqual(ctx.exception.code, 401)

    def test_shared_memory_provider_examples(self) -> None:
        fixture = Path(__file__).resolve().parents[2] / "protocol/fixtures/memory-provider-cases.json"
        for case in json.loads(fixture.read_text(encoding="utf-8")):
            result = self.post("/memory/v1/" + case["op"], case["request"])
            expected = case["response"]
            if "entries" in expected:
                self.assertEqual(len(result["entries"]), len(expected["entries"]))
                for actual_entry, example in zip(result["entries"], expected["entries"]):
                    self.assertEqual({key: actual_entry[key] for key in example}, example)
                result = {**result, "entries": expected["entries"]}
            self.assertEqual(result, expected)

    def test_note_recall_resolve_forget_and_namespace_isolation(self) -> None:
        ns_a = "stardew-valley:farm1:host:guest1"
        ns_b = "minecraft:world2:host:guest1"

        self.assertTrue(self.post("/memory/v1/note", {"ns": ns_a, "day": 1, "kind": "preference", "text": "不要卖掉草莓种子"})["ok"])
        self.assertTrue(self.post("/memory/v1/note", {"ns": ns_a, "day": 1, "kind": "promise", "text": "明天先浇温室作物"})["ok"])
        self.assertTrue(self.post("/memory/v1/note", {"ns": ns_a, "day": 1, "kind": "work_summary", "text": "第1天完成了：浇水12格、钓鱼2条。"})["ok"])
        self.assertTrue(self.post("/memory/v1/note", {"ns": ns_b, "day": 1, "kind": "preference", "text": "下矿记得多带火把"})["ok"])

        # Namespace isolation: Stardew recall never leaks Minecraft preference
        r_a = self.post("/memory/v1/recall", {"ns": ns_a, "query": "草莓 火把", "day": 2})["entries"]
        self.assertEqual(len(r_a), 1)
        self.assertIn("草莓", r_a[0]["text"])

        # Broad work_summary recall
        r_sum = self.post("/memory/v1/recall", {"ns": ns_a, "query": "昨天干了什么", "day": 2})["entries"]
        self.assertTrue(any(e["kind"] == "work_summary" and "浇水12格" in e["text"] for e in r_sum))

        # Planning recall surfaces open promise, then resolving removes it from planning
        r_plan1 = self.post("/memory/v1/recall", {"ns": ns_a, "query": "温室", "day": 2, "planning": True})["entries"]
        self.assertTrue(any(e["kind"] == "promise" for e in r_plan1))
        self.assertTrue(self.post("/memory/v1/resolve", {"ns": ns_a, "day": 2, "keywords": ["温室", "浇水"]})["ok"])
        r_plan2 = self.post("/memory/v1/recall", {"ns": ns_a, "query": "温室", "day": 2, "planning": True})["entries"]
        self.assertFalse(any(e["kind"] == "promise" for e in r_plan2))

        # Forget deletes matching preference cleanly
        f = self.post("/memory/v1/forget", {"ns": ns_a, "keyword": "草莓"})
        self.assertTrue(f["ok"])
        self.assertEqual(f["removed"], 1)
        self.assertEqual(len(self.post("/memory/v1/recall", {"ns": ns_a, "query": "草莓", "day": 2})["entries"]), 0)

    def test_recall_fills_local_first_and_only_related_shared_entries_within_quota(self) -> None:
        self.shared_note(SDV, "find", "oak nearby", day=1)
        self.shared_note(SDV, "find", "oak at camp", day=2)
        self.shared_note(MC, "find", "oak logs near camp", entity="oak logs")
        self.shared_note(MC, "work_summary", "built a camp with oak")
        self.shared_note(DST, "find", "oak deep in the forest")
        self.shared_note(DST, "work_summary", "cooked dinner")
        recalled = self.shared_recall(SDV, "oak logs 昨天干了什么", limit=5)
        self.assertEqual([e["text"] for e in recalled[:2]], ["oak at camp", "oak nearby"])
        self.assertEqual(len(recalled), 4)
        self.assertTrue(recalled[2]["text"].endswith("oak logs near camp"))
        self.assertEqual(self.shared_recall(SDV, "oak", limit=1)[0]["text"], "oak at camp")
        self.assertEqual(self.shared_recall(SDV, "昨天干了什么"), [])
        single = self.shared_recall("stardew-valley:empty:host:guest", "oak logs", limit=1)
        self.assertEqual(len(single), 1)
        self.assertEqual(single[0]["source_game"], "minecraft")

    def test_planning_gets_preferences_only_and_unmatched_preferences_use_real_recency(self) -> None:
        self.shared_note(DST, "preference", "Keep a spare torch")
        self.shared_note(MC, "preference", "Always ask before mining")
        self.shared_note(DST, "promise", "oak delivery")
        self.shared_note(DST, "find", "oak coordinates")
        self.shared_note(MC, "work_summary", "oak collected")
        self.shared_note(SDV, "promise", "oak today", day=1)
        entries = self.shared_recall(SDV, "oak", planning=True, limit=6)
        self.assertEqual([e["kind"] for e in entries], ["promise", "preference", "preference"])
        self.assertEqual([e.get("source_game") for e in entries], [None, "minecraft", "dont-starve-together"])

    def test_chat_labels_real_age_same_game_other_world_and_non_actionable_promises(self) -> None:
        other_dst = "dont-starve-together:other:peer"
        self.shared_note(SDV, "promise", "gold delivery", entity="gold chest")
        self.shared_note(other_dst, "find", "gold " + "x" * 395, entity="1, 2, 3")
        self.shared_note(MC, "work_summary", "gold stored")
        self.shared_note(MC, "promise", "gold task finished", status="done")
        self.shared_note(MC, "promise", "gold task expired", status="expired")
        now = int(time.time() * 1000)
        db = sqlite3.connect(self.store.db_path)
        try:
            with db:
                for ns, days in ((SDV, 3), (other_dst, 1)):
                    db.execute("UPDATE sidekick_memories SET created_at=? WHERE ns=?", (now - days * 86_400_000, ns))
        finally:
            db.close()
        entries = self.shared_recall(DST, "gold", day=2, limit=10)
        self.assertEqual([(e["day"], e["entity"]) for e in entries], [(2, None)] * 5)
        by_text = {e["text"].split("】", 1)[1]: e for e in entries}
        promise = by_text["gold delivery"]
        self.assertEqual((promise["kind"], promise["status"], promise["text"]),
                         ("find", None, "【星露谷物语·还没兑现的约定·3天前】gold delivery"))
        found = next(e for e in entries if "那边的发现" in e["text"])
        self.assertTrue(found["text"].startswith("【饥荒联机版·另一个世界·那边的发现·昨天】gold "))
        self.assertEqual(len(found["text"]), 400)
        self.assertEqual(by_text["gold stored"]["text"], "【我的世界·刚才】gold stored")
        for text, label in (("gold task finished", "已兑现的约定"), ("gold task expired", "过期的约定")):
            entry = by_text[text]
            self.assertEqual((entry["kind"], entry["status"], entry["text"]),
                             ("find", None, f"【我的世界·{label}·刚才】{text}"))

    def test_stardew_same_save_neither_shares_nor_forgets_peer_entries(self) -> None:
        host = "stardew-valley:farm:coop-host"
        other_save = "stardew-valley:other:host:guest"
        self.shared_note(SDV, "find", "oak on this farm", day=1)
        self.shared_note(host, "find", "oak found by same-save host", day=1)
        self.shared_note(other_save, "find", "oak on another farm")
        entries = self.shared_recall(SDV, "oak")
        self.assertEqual([e["text"] for e in entries], [
            "oak on this farm", "【星露谷物语·另一个存档·那边的发现·刚才】oak on another farm",
        ])
        result = self.post("/memory/v1/forget", {"ns": SDV, "companion": PERSONA, "keyword": "oak"})
        self.assertEqual(result["removed"], 2)
        self.assertEqual([e["text"] for e in self.shared_recall(host, "oak")], ["oak found by same-save host"])

    def test_forget_ignores_internal_entities_in_local_and_shared_rows(self) -> None:
        other = "dont-starve-together:caves:peer"
        self.shared_note(DST, "preference", "oak from forest", entity="host_pref")
        self.shared_note(other, "work_summary", "oak from caves", entity="dst_day")
        self.shared_note(other, "preference", "host_pref in the text")
        for keyword, count in (("_", 0), ("dst_", 0), ("host_pref", 1), ("pref", 0), ("oak", 2)):
            result = self.post("/memory/v1/forget", {"ns": DST, "companion": PERSONA, "keyword": keyword})
            self.assertEqual(result["removed"], count)
            self.assertEqual(result["ok"], bool(count))

    def test_forget_matches_entities_only_between_non_dst_namespaces(self) -> None:
        self.post("/memory/v1/note", {"ns": SDV, "kind": "find", "day": 1,
                                      "text": "garden", "entity": "oak_tree"})
        self.assertEqual(self.post("/memory/v1/forget", {"ns": SDV, "keyword": "oak_tree"})["removed"], 1)

        for ns in (SDV, MC, DST):
            self.shared_note(ns, "find", "forest path", entity="oak_tree")
        for requester, keyword, count in ((DST, "oak_tree", 0), (SDV, "oak_tree", 2), (MC, "forest", 1)):
            result = self.post("/memory/v1/forget", {"ns": requester, "companion": PERSONA, "keyword": keyword})
            self.assertEqual(result["removed"], count)

    def test_forget_treats_like_metacharacters_as_literal_and_rejects_short_keywords(self) -> None:
        for text in (r"oak a\%_b", "oak aXb", "oak elsewhere"):
            self.shared_note(SDV, "find", text, day=1)
        for keyword in ("%", " _ ", "  "):
            response = self.post("/memory/v1/forget", {"ns": SDV, "companion": PERSONA, "keyword": keyword})
            self.assertEqual(response["removed"], 0)
        for keyword in (r"\%", "%_", "_b"):
            self.shared_note(MC, "find", r"oak a\%_b")
            response = self.post("/memory/v1/forget", {"ns": SDV, "companion": PERSONA, "keyword": keyword})
            self.assertEqual(response["removed"], 2 if keyword == r"\%" else 1)
        self.assertCountEqual([e["text"] for e in self.shared_recall(SDV, "oak")], ["oak aXb", "oak elsewhere"])

    def test_dedupe_preserves_local_copy_and_does_not_consume_shared_quota(self) -> None:
        self.shared_note(SDV, "find", "Oak  Camp", day=3)
        self.shared_note(DST, "find", "oak camp")
        self.shared_note(MC, "preference", "OAK CAMP")
        self.shared_note(DST, "find", "oak hill")
        self.shared_note(MC, "find", "oak HILL")
        self.shared_note(MC, "find", "oak grove")
        entries = self.shared_recall(SDV, "oak", limit=5)
        self.assertEqual(entries[0]["text"], "Oak  Camp")
        self.assertEqual({e["text"].split("】", 1)[1].lower() for e in entries[1:]}, {"oak hill", "oak grove"})
        self.assertEqual(len(entries), 3)

    def test_latest_request_changes_membership_and_personas_are_isolated(self) -> None:
        self.shared_note(SDV, "find", "oak from farm", day=1)
        self.shared_note(DST, "find", "oak from forest", day=1, companion="  小鲸  ")
        self.shared_note(MC, "preference", "oak from server", companion="另一人格")
        self.shared_note("outside-game:world", "find", "oak from outside")
        self.assertEqual(len(self.shared_recall(SDV, "oak")), 2)
        self.assertEqual(len(self.shared_recall(DST, "oak", companion=None)), 1)
        self.assertEqual(len(self.shared_recall(SDV, "oak")), 1)
        # Even a no-op resolve updates membership; detached notes were never deleted.
        self.assertFalse(self.post("/memory/v1/resolve", {"ns": DST, "companion": PERSONA, "match": "missing"})["ok"])
        self.assertEqual(len(self.shared_recall(SDV, "oak")), 2)

    def test_resolve_local_and_forget_shared_across_all_joined_namespaces(self) -> None:
        detached = "minecraft:other:25565:local"
        other_persona = "dont-starve-together:other:peer"
        for ns in (SDV, DST, MC, detached):
            self.shared_note(ns, "promise", "oak task", day=1)
        self.shared_note(other_persona, "find", "oak task", day=1, companion="另一人格")
        self.shared_recall(detached, "oak", companion=None)
        self.assertTrue(self.post("/memory/v1/resolve", {"ns": SDV, "companion": PERSONA, "match": "oak"})["ok"])
        self.assertEqual(self.shared_recall(SDV, "oak")[0]["status"], "done")
        self.assertEqual(self.shared_recall(DST, "oak")[0]["status"], "open")
        self.assertEqual(self.shared_recall(MC, "oak")[0]["status"], "open")
        result = self.post("/memory/v1/forget", {"ns": SDV, "companion": PERSONA, "keyword": "oak"})
        self.assertEqual(result, {"protocol": "memory-provider/v1", "ok": True, "removed": 3})
        for ns in (SDV, DST, MC):
            self.assertEqual(self.shared_recall(ns, "oak"), [])
        self.assertEqual(len(self.shared_recall(detached, "oak", companion=None)), 1)
        self.assertEqual(len(self.shared_recall(other_persona, "oak", companion="另一人格")), 1)

    def test_existing_database_can_join_without_losing_entries(self) -> None:
        legacy_file = Path(self.tmp.name) / "legacy.db"
        db = sqlite3.connect(legacy_file)
        try:
            with db:
                db.execute("CREATE TABLE sidekick_memories (id INTEGER PRIMARY KEY AUTOINCREMENT, ns TEXT NOT NULL, "
                           "day INTEGER NOT NULL, kind TEXT NOT NULL, text TEXT NOT NULL, entity TEXT, status TEXT, "
                           "created_at INTEGER NOT NULL)")
                db.execute("INSERT INTO sidekick_memories VALUES (1, ?, 1, 'find', 'old oak', NULL, NULL, ?)",
                           (SDV, int(time.time() * 1000)))
        finally:
            db.close()
        legacy_server, legacy_store = create_server("127.0.0.1", 0, legacy_file)
        try:
            self.assertEqual(legacy_store.recall(SDV, "oak", 1, companion=PERSONA)[0]["text"], "old oak")
            self.assertEqual(legacy_store.recall(MC, "oak", 1, companion=PERSONA)[0]["source_game"], "stardew-valley")
        finally:
            legacy_server.server_close()
            legacy_store.close()


if __name__ == "__main__":
    unittest.main()
