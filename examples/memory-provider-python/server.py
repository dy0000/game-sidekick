"""Zero-dependency reference implementation of the Game Sidekick memory-provider/v1 HTTP API.

Backed by SQLite (stdlib sqlite3) with namespace isolation (game:save:host:actor),
4-bucket retention (preference / promise / find / work_summary), CJK bigram recall,
promise auto-resolution, and forget support.

Usage:
    python server.py --host 127.0.0.1 --port 6191 --db sidekick_memory.db --token my-secret-token
"""
from __future__ import annotations

import argparse
import json
import re
import sqlite3
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

PROTOCOL = "memory-provider/v1"
VALID_KINDS = ("preference", "promise", "find", "work_summary")
BUCKET_LIMITS = {"preference": 64, "promise": 32, "work_summary": 56, "find": 192}
CJK_RUN = re.compile(r"[\u4e00-\u9fff]{2,20}")
WORD_RUN = re.compile(r"[A-Za-z0-9_]{2,32}")


def extract_terms(query: str) -> list[str]:
    terms: list[str] = []
    for run in CJK_RUN.findall(query):
        for i in range(len(run) - 1):
            terms.append(run[i : i + 2])
    for w in WORD_RUN.findall(query):
        terms.append(w.lower())
    seen: set[str] = set()
    out: list[str] = []
    for t in terms:
        if t not in seen:
            seen.add(t)
            out.append(t)
    return out[:36]


class SidekickMemoryStore:
    def __init__(self, db_path: str | Path):
        self.db_path = str(db_path)
        self._lock = threading.Lock()
        self._conn = sqlite3.connect(self.db_path, check_same_thread=False)
        self._conn.row_factory = sqlite3.Row
        with self._lock:
            self._conn.executescript(
                """
                CREATE TABLE IF NOT EXISTS sidekick_memories (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ns TEXT NOT NULL,
                    day INTEGER NOT NULL,
                    kind TEXT NOT NULL,
                    text TEXT NOT NULL,
                    entity TEXT,
                    status TEXT,
                    created_at INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_sm_ns_kind ON sidekick_memories(ns, kind, day);
                """
            )
            self._conn.commit()

    def close(self) -> None:
        with self._lock:
            self._conn.close()

    def note(self, ns: str, day: int, kind: str, text: str, entity: str | None = None, status: str | None = None) -> bool:
        text = text.strip()[:400]
        if not ns or not text or kind not in VALID_KINDS:
            return False
        norm_status = "open" if kind == "promise" and not status else status
        now = int(time.time() * 1000)
        with self._lock:
            if kind == "work_summary":
                self._conn.execute("DELETE FROM sidekick_memories WHERE ns=? AND kind='work_summary' AND day=?", (ns, day))
            else:
                dup = self._conn.execute(
                    "SELECT 1 FROM sidekick_memories WHERE ns=? AND kind=? AND text=? AND (kind='preference' OR day=?) LIMIT 1",
                    (ns, kind, text, day),
                ).fetchone()
                if dup:
                    return False
            self._conn.execute(
                "INSERT INTO sidekick_memories(ns, day, kind, text, entity, status, created_at) VALUES (?, ?, ?, ?, ?, ?, ?)",
                (ns, int(day), kind, text, entity, norm_status, now),
            )
            limit = BUCKET_LIMITS.get(kind, 96)
            self._conn.execute(
                """
                DELETE FROM sidekick_memories WHERE id IN (
                    SELECT id FROM sidekick_memories WHERE ns=? AND kind=?
                    ORDER BY id DESC LIMIT -1 OFFSET ?
                )
                """,
                (ns, kind, limit),
            )
            self._conn.commit()
            return True

    def resolve(self, ns: str, day: int | None = None, match: str | None = None, keywords: list[str] | None = None, status: str = "done") -> bool:
        if status not in ("done", "expired"):
            status = "done"
        with self._lock:
            rows = self._conn.execute(
                "SELECT id, day, text FROM sidekick_memories WHERE ns=? AND kind='promise' AND COALESCE(status,'open')='open' ORDER BY id DESC",
                (ns,),
            ).fetchall()
            if match:
                rows.sort(key=lambda r: (str(r["text"]).lower() != match.lower(), r["day"]))
            for r in rows:
                if day is not None and r["day"] + int("明天" in r["text"]) > day:
                    continue
                txt = str(r["text"])
                hit = False
                if match and match.lower() in txt.lower():
                    hit = True
                elif keywords and any(k and k.lower() in txt.lower() for k in keywords):
                    hit = True
                if hit:
                    self._conn.execute("UPDATE sidekick_memories SET status=? WHERE id=?", (status, r["id"]))
                    self._conn.commit()
                    return True
            return False

    def forget(self, ns: str, keyword: str) -> int:
        kw = keyword.strip()
        if not ns or not kw:
            return 0
        like = f"%{kw}%"
        with self._lock:
            cur = self._conn.execute(
                "DELETE FROM sidekick_memories WHERE ns=? AND (text LIKE ? OR COALESCE(entity,'') LIKE ?)",
                (ns, like, like),
            )
            self._conn.commit()
            return cur.rowcount

    def recall(self, ns: str, query: str, day: int, planning: bool = False, limit: int = 5) -> list[dict[str, Any]]:
        terms = extract_terms(query)
        broad = None
        if not planning:
            if any(k in query for k in ("昨天", "干了什么", "忙得怎么样", "做了什么")):
                broad = "work_summary"
            elif any(k in query for k in ("约定", "答应", "待办")):
                broad = "promise"
            elif any(k in query for k in ("偏好", "记得")):
                broad = "preference"
            elif any(k in query for k in ("发现", "见闻")):
                broad = "find"

        with self._lock:
            rows = self._conn.execute(
                "SELECT id, day, kind, text, entity, status FROM sidekick_memories WHERE ns=? ORDER BY day DESC, id DESC",
                (ns,),
            ).fetchall()

        scored: list[tuple[int, int, dict[str, Any]]] = []
        q_lower = query.lower()
        for r in rows:
            kind = r["kind"]
            r_day = int(r["day"])
            r_status = r["status"]
            if kind != "preference" and r_day > day:
                continue
            if planning and not (kind == "preference" or (kind == "promise" and (r_status or "open") == "open")):
                continue
            text = str(r["text"])
            entity = r["entity"]
            score = 0
            if planning and kind == "promise" and (r_status or "open") == "open":
                score += 4
            if entity and len(entity) >= 2 and entity.lower() in q_lower:
                score += 12
            t_lower = text.lower()
            for t in terms:
                if t in t_lower:
                    score += 4 if len(t) >= 3 else 2
            if score >= 2 or kind == broad:
                scored.append((score, r_day, {
                    "id": str(r["id"]),
                    "day": r_day,
                    "kind": kind,
                    "text": text,
                    "entity": entity,
                    "status": r_status,
                }))

        scored.sort(key=lambda x: (x[0], x[1]), reverse=True)
        return [item for _, _, item in scored[: max(1, min(limit, 20))]]


def make_handler(store: SidekickMemoryStore, token: str | None):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, fmt: str, *args: Any) -> None:
            return

        def _send(self, code: int, payload: dict[str, Any]) -> None:
            raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def _authorized(self) -> bool:
            if not token:
                return True
            return self.headers.get("Authorization") == f"Bearer {token}"

        def do_GET(self) -> None:
            if self.path == "/health":
                self._send(200, {"ok": True, "protocol": PROTOCOL})
                return
            self._send(404, {"error": "not_found"})

        def do_POST(self) -> None:
            if not self._authorized():
                self._send(401, {"error": "unauthorized"})
                return
            length = int(self.headers.get("Content-Length", "0"))
            if length <= 0 or length > 65536:
                self._send(400, {"error": "invalid_body_length"})
                return
            try:
                body = json.loads(self.rfile.read(length).decode("utf-8"))
            except Exception:
                self._send(400, {"error": "invalid_json"})
                return

            if self.path == "/memory/v1/note":
                ok = store.note(
                    ns=str(body.get("ns", "")),
                    day=int(body.get("day", 0)),
                    kind=str(body.get("kind", "")),
                    text=str(body.get("text", "")),
                    entity=body.get("entity"),
                    status=body.get("status"),
                )
                self._send(200, {"protocol": PROTOCOL, "ok": ok})
            elif self.path == "/memory/v1/recall":
                entries = store.recall(
                    ns=str(body.get("ns", "")),
                    query=str(body.get("query", "")),
                    day=int(body.get("day", 0)),
                    planning=bool(body.get("planning", False)),
                    limit=int(body.get("limit", 5)),
                )
                self._send(200, {"protocol": PROTOCOL, "entries": entries})
            elif self.path == "/memory/v1/resolve":
                ok = store.resolve(
                    ns=str(body.get("ns", "")),
                    day=body.get("day"),
                    match=body.get("match"),
                    keywords=body.get("keywords"),
                    status=str(body.get("status", "done")),
                )
                self._send(200, {"protocol": PROTOCOL, "ok": ok})
            elif self.path == "/memory/v1/forget":
                removed = store.forget(ns=str(body.get("ns", "")), keyword=str(body.get("keyword", "")))
                self._send(200, {"protocol": PROTOCOL, "ok": removed > 0, "removed": removed})
            else:
                self._send(404, {"error": "unknown_route"})

    return Handler


def create_server(host: str, port: int, db_path: str | Path, token: str | None = None) -> tuple[ThreadingHTTPServer, SidekickMemoryStore]:
    store = SidekickMemoryStore(db_path)
    srv = ThreadingHTTPServer((host, port), make_handler(store, token))
    return srv, store


def main() -> None:
    parser = argparse.ArgumentParser(description="Game Sidekick memory-provider/v1 reference server (SQLite).")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=6191)
    parser.add_argument("--db", default="sidekick_memory.db")
    parser.add_argument("--token", default="")
    args = parser.parse_args()
    srv, store = create_server(args.host, args.port, args.db, args.token or None)
    print(f"memory-provider/v1 listening on http://{args.host}:{args.port} (db={args.db})")
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        srv.server_close()
        store.close()


if __name__ == "__main__":
    main()
