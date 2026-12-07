"""Unit & HTTP contract tests for the reference SQLite memory-provider/v1 server."""
from __future__ import annotations

import json
import tempfile
import threading
import unittest
import urllib.error
import urllib.request
from pathlib import Path

from server import create_server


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


if __name__ == "__main__":
    unittest.main()
