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
import os
import re
import secrets
import sqlite3
import tempfile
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
GAME_LABELS = {
    "stardew-valley": ("星露谷物语", "另一个存档"),
    "dont-starve-together": ("饥荒联机版", "另一个世界"),
    "minecraft": ("我的世界", "另一个世界"),
}
PROMISE_LABELS = {"open": "还没兑现的约定", "done": "已兑现的约定", "expired": "过期的约定"}


def world_key(ns: str) -> tuple[str, str]:
    # Stardew's Farm and host uniqueIDForThisGame are the same save ID.
    game, _, rest = ns.partition(":")
    return game, rest.partition(":")[0]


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
                CREATE TABLE IF NOT EXISTS sidekick_namespaces (
                    ns TEXT PRIMARY KEY,
                    companion TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_sm_companion ON sidekick_namespaces(companion);
                """
            )
            self._conn.commit()

    def close(self) -> None:
        with self._lock:
            self._conn.close()

    def _set_companion(self, ns: str, companion: str | None) -> None:
        if companion:
            self._conn.execute(
                "INSERT INTO sidekick_namespaces(ns, companion) VALUES (?, ?) "
                "ON CONFLICT(ns) DO UPDATE SET companion=excluded.companion WHERE companion IS NOT excluded.companion",
                (ns, companion),
            )
        else:
            self._conn.execute("UPDATE sidekick_namespaces SET companion=NULL WHERE ns=? AND companion IS NOT NULL", (ns,))

    def note(self, ns: str, day: int, kind: str, text: str, entity: str | None = None, status: str | None = None,
             *, companion: str | None = None) -> bool:
        text = text.strip()[:400]
        norm_status = "open" if kind == "promise" and not status else status
        now = int(time.time() * 1000)
        with self._lock, self._conn:
            self._set_companion(ns, companion)
            if not ns or not text or kind not in VALID_KINDS:
                return False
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
            return True

    def resolve(self, ns: str, day: int | None = None, match: str | None = None, keywords: list[str] | None = None,
                status: str = "done", *, companion: str | None = None) -> bool:
        if status not in ("done", "expired"):
            status = "done"
        with self._lock, self._conn:
            self._set_companion(ns, companion)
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
                    return True
            return False

    def _shared_namespaces(self, ns: str, companion: str | None) -> list[str]:
        if not companion:
            return []
        world = world_key(ns)
        rows = self._conn.execute(
            "SELECT ns FROM sidekick_namespaces "
            "WHERE companion=(SELECT companion FROM sidekick_namespaces WHERE ns=? AND companion=?)",
            (ns, companion),
        )
        return [row["ns"] for row in rows if world_key(row["ns"]) != world]

    def forget(self, ns: str, keyword: str, *, companion: str | None = None) -> int:
        kw = keyword.strip()
        if not ns or len(kw) < 2:
            return 0
        like = "%" + kw.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_") + "%"
        with self._lock, self._conn:
            self._set_companion(ns, companion)
            # DST uses internal entities such as host_pref. Require a text
            # match whenever DST is the requester or the target.
            dst = "dont-starve-together"
            from_dst = world_key(ns)[0] == dst
            cur = self._conn.executemany(
                "DELETE FROM sidekick_memories WHERE ns=? AND "
                "(text LIKE ? ESCAPE '\\' OR (? AND COALESCE(entity,'') LIKE ? ESCAPE '\\'))",
                [(key, like, not from_dst and world_key(key)[0] != dst, like)
                 for key in (ns, *self._shared_namespaces(ns, companion))],
            )
            return cur.rowcount

    def recall(self, ns: str, query: str, day: int, planning: bool = False, limit: int = 5,
               *, companion: str | None = None) -> list[dict[str, Any]]:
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

        limit = max(1, min(limit, 20))
        with self._lock, self._conn:
            self._set_companion(ns, companion)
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
        entries = [item for _, _, item in scored[:limit]]
        if companion and len(entries) < limit:
            # Prefer local copies, even if local ranking didn't select the duplicate text.
            seen = {" ".join(r["text"].casefold().split()) for r in rows}
            entries.extend(self._recall_shared(ns, companion, terms, q_lower, day, planning,
                                               min(limit - len(entries), max(1, limit // 2)), seen))
        return entries

    def _recall_shared(self, ns: str, companion: str, terms: list[str], query: str, day: int, planning: bool,
                       slots: int, seen: set[str]) -> list[dict[str, Any]]:
        with self._lock:
            namespaces = self._shared_namespaces(ns, companion)
            if not namespaces:
                return []
            placeholders = ",".join("?" for _ in namespaces)
            rows = self._conn.execute(
                f"SELECT * FROM sidekick_memories WHERE ns IN ({placeholders}) AND (?=0 OR kind='preference')",
                (*namespaces, planning),
            ).fetchall()
        scored = []
        for row in rows:
            text, entity = row["text"].lower(), (row["entity"] or "").lower()
            score = sum((4 if len(term) >= 3 else 2) for term in terms if term in text or term in entity)
            if score and len(entity) >= 2 and entity in query:
                score += 12
            if score or row["kind"] == "preference":
                scored.append((score, row["created_at"], row["id"], row))
        scored.sort(reverse=True)

        now = int(time.time() * 1000)
        game = ns.split(":", 1)[0]
        entries = []
        for _, created_at, row_id, row in scored:
            normalized = " ".join(row["text"].casefold().split())
            if normalized in seen:
                continue
            seen.add(normalized)
            source_game = row["ns"].split(":", 1)[0]
            name, other_world = GAME_LABELS[source_game]
            hours = max(0, (now - created_at) // 3_600_000)
            age = ("刚才" if hours == 0 else f"{hours}小时前" if hours < 24
                   else "昨天" if hours < 48 else f"{hours // 24}天前")
            parts = [name]
            if source_game == game:
                parts.append(other_world)
            kind, status = row["kind"], row["status"]
            if kind == "promise":
                parts.append(PROMISE_LABELS.get(status, PROMISE_LABELS["open"]))
                kind, status = "find", None
            elif kind == "find":
                parts.append("那边的发现")
            label = "【" + "·".join([*parts, age]) + "】"
            # Adapters expect an integer. Use the caller's day as a placeholder;
            # source_game marks it as non-local and the label alone supplies its age.
            entries.append({"id": str(row_id), "day": day, "kind": kind, "status": status, "entity": None,
                            "text": label + row["text"][:400 - len(label)], "source_game": source_game})
            if len(entries) == slots:
                break
        return entries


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
            except (UnicodeDecodeError, json.JSONDecodeError):
                self._send(400, {"error": "invalid_json"})
                return
            if not isinstance(body, dict):
                self._send(400, {"error": "invalid_body"})
                return
            ns = str(body.get("ns", ""))
            companion = body.get("companion", "")
            if not isinstance(companion, str):
                self._send(400, {"error": "invalid_companion"})
                return
            companion = (companion.strip()[:80] or None) if ns.split(":", 1)[0] in GAME_LABELS else None

            if self.path == "/memory/v1/note":
                ok = store.note(
                    ns=ns,
                    day=int(body.get("day", 0)),
                    kind=str(body.get("kind", "")),
                    text=str(body.get("text", "")),
                    entity=body.get("entity"),
                    status=body.get("status"),
                    companion=companion,
                )
                self._send(200, {"protocol": PROTOCOL, "ok": ok})
            elif self.path == "/memory/v1/recall":
                entries = store.recall(
                    ns=ns,
                    query=str(body.get("query", "")),
                    day=int(body.get("day", 0)),
                    planning=bool(body.get("planning", False)),
                    limit=int(body.get("limit", 5)),
                    companion=companion,
                )
                self._send(200, {"protocol": PROTOCOL, "entries": entries})
            elif self.path == "/memory/v1/resolve":
                ok = store.resolve(
                    ns=ns,
                    day=body.get("day"),
                    match=body.get("match"),
                    keywords=body.get("keywords"),
                    status=str(body.get("status", "done")),
                    companion=companion,
                )
                self._send(200, {"protocol": PROTOCOL, "ok": ok})
            elif self.path == "/memory/v1/forget":
                removed = store.forget(ns=ns, keyword=str(body.get("keyword", "")), companion=companion)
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
    parser.add_argument("--db", help="SQLite file (default: ~/.game-sidekick/shared-memory/memory.db)")
    parser.add_argument("--token", help="Bearer token (default: ~/.game-sidekick/shared-memory/token.txt)")
    args = parser.parse_args()
    db, token = args.db, args.token
    if db is None or token is None:
        directory = Path.home() / ".game-sidekick" / "shared-memory"
        directory.mkdir(mode=0o700, parents=True, exist_ok=True)
        if db is None:
            db = directory / "memory.db"
        if token is None:
            token_file = directory / "token.txt"
            try:
                token = token_file.read_text(encoding="utf-8").strip()
                if not token:
                    parser.error(f"Empty token file: {token_file}")
            except FileNotFoundError:
                token = secrets.token_urlsafe(32)
                fd, tmp = tempfile.mkstemp(dir=directory)
                try:
                    with os.fdopen(fd, "w", encoding="utf-8") as stream:
                        stream.write(token + "\n")
                    os.replace(tmp, token_file)
                finally:
                    Path(tmp).unlink(missing_ok=True)
            print(f"Token file: {token_file}", flush=True)
    srv, store = create_server(args.host, args.port, db, token or None)
    print(f"memory-provider/v1 listening on http://{args.host}:{srv.server_address[1]} (db={db})", flush=True)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        srv.server_close()
        store.close()


if __name__ == "__main__":
    main()
