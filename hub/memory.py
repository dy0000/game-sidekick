"""4-bucket durable cross-day memory store shared across Game Sidekick adapters.

Buckets:
  - preference: long-term player preferences (never evicted by finds)
  - promise: open commitments/reminders (resolved when done, never evicted by finds)
  - work_summary: verified daily summaries (capped at 30)
  - find: routine discoveries/events (capped at 80)
"""
from __future__ import annotations

import hashlib
import json
import logging
import re
import tempfile
import threading
import time
from concurrent.futures import ThreadPoolExecutor, TimeoutError
from dataclasses import dataclass
from http.client import HTTPException
from pathlib import Path
from typing import Any
from urllib import parse, request
from urllib.error import HTTPError


VALID_KINDS = ("preference", "promise", "work_summary", "find")
LOG = logging.getLogger(__name__)
MIRROR = ThreadPoolExecutor(max_workers=1, thread_name_prefix="memory-mirror")
# A world change can leave a reply worker holding an older instance of a
# book. Serialize local read/modify/replace and mirror submission across books.
_BOOK_LOCK = threading.Lock()
_DST = "dont-starve-together"


@dataclass(frozen=True)
class ForgetResult:
    local: int = 0
    remote: int | None = None
    error: str = ""

    @property
    def removed(self) -> int:
        # Preserve the integer API without double counting mirrored notes.
        return max(self.local, self.remote or 0)


def _replace_json(path: Path, data: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = tempfile.NamedTemporaryFile(dir=path.parent, mode="w", encoding="utf-8", delete=False)
    try:
        with tmp:
            json.dump(data, tmp, ensure_ascii=False, indent=2)
            tmp.write("\n")
        Path(tmp.name).replace(path)
    finally:
        Path(tmp.name).unlink(missing_ok=True)


def _read_entries(path: Path) -> list[dict[str, Any]]:
    raw = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(raw, list) or any(not isinstance(e, dict) or not isinstance(e.get("Text"), str)
                                        or not e["Text"] for e in raw):
        raise ValueError("invalid memory entries")
    return raw


def _dst_book_name(world: str, name: str) -> bool:
    return (isinstance(world, str) and world != "default" and bool(re.fullmatch(r"[\w-]{1,64}", world))
            and bool(re.fullmatch(rf"{_DST}-{re.escape(world)}(?:-[0-9a-f]{{24}})?\.json", name)))


class _NoRedirect(request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def _clean_text(text: str, limit: int = 240) -> str:
    cleaned = re.sub(r"[\x00-\x1f\x7f\[\]]+", " ", str(text or "")).strip()
    cleaned = re.sub(r"\s+", " ", cleaned)
    return cleaned[:limit]


class SidekickMemoryStore:
    def __init__(self, path: Path, *, provider: str = "local_json", endpoint: str = "",
                 token: str = "", token_path: Path | None = None, namespace: str = "", companion: str = ""):
        self.path = Path(path)
        self.provider = provider
        self.endpoint = ""
        self.token = token
        self.token_path = token_path
        self.namespace = namespace
        self.companion = companion.strip()[:80]
        self._retry_at = 0.0
        if endpoint and provider in ("http", "hybrid"):
            url = parse.urlsplit(endpoint)
            loopback = url.hostname in ("localhost", "127.0.0.1", "::1")
            if (not url.hostname or url.username is not None or url.query or url.fragment or
                    (url.scheme != "https" and not (url.scheme == "http" and loopback))):
                raise ValueError("Invalid memory provider URL")
            self.endpoint = endpoint.rstrip("/")
            self._opener = request.build_opener(_NoRedirect(), *([request.ProxyHandler({})] if loopback else []))
        self._lock = _BOOK_LOCK
        self.durable = provider in ("local_json", "hybrid")
        self._entries: list[dict[str, Any]] = []
        game, _, rest = namespace.partition(":")
        world, _, actor = rest.partition(":")
        self._world = world if game == _DST and actor and _dst_book_name(world, self.path.name) else ""
        self._index = self.path.parent / ".dst-shared-books"
        self._scope = (self._book_scope(self._world, self.path.name)
                       if self._world and self.companion and self.endpoint else "")
        with self._lock:
            self._load()
            if self._world and self._index.exists():
                self._register_locked()

    def _book_scope(self, world: str, name: str) -> str:
        # Never persist the endpoint, credentials or companion name in the index.
        return hashlib.sha256(json.dumps([self.endpoint, self.companion, world, name]).encode()).hexdigest()

    def _registered_locked(self) -> dict[str, Any]:
        if self._index.is_symlink():
            raise ValueError("invalid shared book index path")
        try:
            books = json.loads(self._index.read_text(encoding="utf-8"))
        except FileNotFoundError:
            return {}
        if not isinstance(books, dict):
            raise ValueError("invalid shared book index")
        return books

    def _register_locked(self, *, writing: bool = False) -> bool:
        # Only a new shared write enrolls a book. Rebinding without sharing or
        # with a different persona detaches it, without retagging old entries.
        try:
            books = self._registered_locked()
            name = self.path.name
            if books.get(name) != [self._world, self._scope]:
                if writing and self._scope:
                    books[name] = [self._world, self._scope]
                elif name in books:
                    del books[name]
                else:
                    return True
                _replace_json(self._index, books)
            return True
        except (OSError, ValueError) as exc:
            LOG.warning("Cannot update shared book index: %s", exc)
            return False

    def _load(self) -> None:
        if not self.durable:
            return
        try:
            self._entries = _read_entries(self.path)
        except FileNotFoundError:
            self._entries = []
        except (OSError, ValueError) as exc:
            LOG.warning("Cannot load memory file %s: %s", self.path, exc)
            self.durable = False

    def _save_locked(self) -> bool:
        if not self.durable:
            return False
        try:
            _replace_json(self.path, self._entries)
            return True
        except (OSError, ValueError) as exc:
            LOG.warning("Cannot save memory file %s: %s", self.path, exc)
            return False

    def _post(self, operation: str, **fields: Any) -> dict[str, Any]:
        if not self.endpoint or time.monotonic() < self._retry_at:
            return {}
        try:
            token = self.token
            if self.token_path:
                token = self.token_path.read_text(encoding="utf-8-sig").strip()
                if token.startswith("{"):
                    data = json.loads(token)
                    token = data.get("token") if isinstance(data, dict) else None
                if not isinstance(token, str) or not token.strip():
                    raise ValueError("empty memory provider token")
                token = token.strip()
            headers = {"Content-Type": "application/json"}
            if token:
                headers["Authorization"] = f"Bearer {token}"
            body = {"ns": self.namespace, **fields}
            if self.companion:
                body["companion"] = self.companion
            req = request.Request(f"{self.endpoint}/memory/v1/{operation}", json.dumps(body).encode(), headers)
            with self._opener.open(req, timeout=1.5) as response:
                result = json.load(response)
            if not isinstance(result, dict) or result.get("protocol") != "memory-provider/v1":
                raise ValueError("invalid memory provider response")
            if operation == "recall":
                entries = result.get("entries")
                if not isinstance(entries, list) or any(
                    not isinstance(e, dict) or e.get("kind") not in VALID_KINDS
                    or type(e.get("day")) is not int or not isinstance(e.get("text"), str)
                    for e in entries
                ):
                    raise ValueError("invalid memory provider entries")
            elif type(result.get("ok")) is not bool:
                raise ValueError("invalid memory provider result")
            if operation == "forget":
                removed = result.get("removed")
                if type(removed) is not int or removed < 0 or result["ok"] != (removed > 0):
                    raise ValueError("invalid memory provider removal count")
            return result
        except (OSError, HTTPException, ValueError) as exc:
            if isinstance(exc, HTTPError):
                exc.close()
            self._retry_at = time.monotonic() + 15
            LOG.warning("Memory provider %s failed for %s: %s", operation, self.namespace, exc)
            return {}

    def _write_remote(self, operation: str, *, background: bool = False, **fields: Any) -> dict[str, Any]:
        if self.endpoint and (self.provider == "hybrid" or background):
            MIRROR.submit(self._post, operation, **fields)
            return {}
        return self._post(operation, **fields)

    def _trim_locked(self) -> None:
        prefs = [e for e in self._entries if e.get("Kind") == "preference"][-60:]
        promises = [e for e in self._entries if e.get("Kind") == "promise"][-40:]
        summaries = [e for e in self._entries if e.get("Kind") == "work_summary"][-30:]
        finds = [e for e in self._entries if e.get("Kind") == "find"][-80:]
        self._entries = prefs + promises + summaries + finds

    def note(self, day: int, kind: str, text: str, tag: str = "", *,
             background: bool = False) -> dict[str, Any] | None:
        clean = _clean_text(text, 240)
        if not clean or self.provider == "none":
            return None
        k = kind if kind in VALID_KINDS else "find"
        entry = {
            "Day": max(1, int(day or 1)),
            "Kind": k,
            "Text": clean,
            "Tag": _clean_text(tag, 40),
            "Resolved": False,
            "At": int(time.time() * 1000),
        }
        fields = {}
        if entry["Tag"]:
            fields["entity"] = entry["Tag"]
        if k == "promise":
            fields["status"] = "open"
        with self._lock:
            if self.provider != "http":
                self._load()
                if self.durable and self._scope and self._register_locked(writing=True):
                    entry["SharedScope"] = self._scope
                self._entries = [
                    e for e in self._entries
                    if not (e.get("Kind") == k and e.get("Text") == clean)
                ]
                self._entries.append(entry)
                self._trim_locked()
                self._save_locked()
            pending = (MIRROR.submit(self._post, "note", day=entry["Day"], kind=k, text=clean, **fields)
                       if self.endpoint else None)
        if self.provider == "http" and not background and (not pending or not pending.result().get("ok")):
            return None
        return entry

    def note_promise(self, day: int, text: str, tag: str = "") -> dict[str, Any] | None:
        return self.note(day, "promise", text, tag=tag)

    def open_promises(self, limit: int = 8) -> list[dict[str, Any]]:
        remote = self._remote_recall("", 2**31 - 1, 50, True)
        with self._lock:
            self._load()
            res = [dict(e) for e in self._entries if e.get("Kind") == "promise" and not e.get("Resolved")]
        seen = {entry["Text"] for entry in res}
        return (res[-limit:] + [entry for entry in remote if entry["Kind"] == "promise"
                                and not entry["Resolved"] and entry["Text"] not in seen])[:limit]

    def resolve_promise(self, keyword: str) -> bool:
        kw = _clean_text(keyword, 80).lower()
        if not kw:
            return False
        changed = False
        with self._lock:
            self._load()
            for e in self._entries:
                if e.get("Kind") == "promise" and not e.get("Resolved"):
                    hay = f"{e.get('Text', '')} {e.get('Tag', '')}".lower()
                    if kw in hay:
                        e["Resolved"] = True
                        changed = True
            if changed:
                self._save_locked()
        return bool(self._write_remote("resolve", match=kw, status="done").get("ok")) or changed

    def forget(self, keyword: str) -> int:
        return self.forget_result(keyword).removed

    def _forget_copies_locked(self, kw: str) -> tuple[int, bool]:
        removed, complete = 0, True
        try:
            books = self._registered_locked()
        except (OSError, ValueError) as exc:
            LOG.warning("Cannot read shared book index: %s", exc)
            return 0, False
        for name, registration in books.items():
            if not isinstance(registration, list) or len(registration) != 2:
                complete = False
                continue
            world, scope = registration
            if not _dst_book_name(world, name):
                complete = False
                continue
            if world == self._world or scope != self._book_scope(world, name):
                continue
            path = self.path.parent / name
            try:
                if path.is_symlink() or path == self.path:
                    complete = False
                    continue
                try:
                    entries = _read_entries(path)
                except FileNotFoundError:
                    continue
                kept = [e for e in entries if e.get("SharedScope") != scope or kw not in e["Text"].lower()]
                if len(kept) != len(entries):
                    _replace_json(path, kept)
                    removed += len(entries) - len(kept)
            except (OSError, ValueError) as exc:
                LOG.warning("Cannot forget in shared book %s: %s", path, exc)
                complete = False
        return removed, complete

    def forget_result(self, keyword: str) -> ForgetResult:
        clean = _clean_text(keyword, 121)
        if not 2 <= len(clean) <= 120:
            return ForgetResult(error="forget_length")
        if self.provider == "none":
            return ForgetResult(error="forget_disabled")
        kw = clean.lower()
        removed = 0
        complete = True
        with self._lock:
            if self.provider != "http":
                self._load()
                complete = self.durable
                before = len(self._entries)
                self._entries = [e for e in self._entries if kw not in e["Text"].lower()]
                if len(self._entries) != before:
                    if self._save_locked():
                        removed = before - len(self._entries)
                    else:
                        complete = False
            if self._scope:
                copies, synced = self._forget_copies_locked(kw)
                removed += copies
                complete = complete and synced
            # Keep the same FIFO as earlier notes, but never wait under the
            # lock used by game heartbeat writes.
            pending = MIRROR.submit(self._post, "forget", keyword=clean) if self.endpoint else None
        remote = None
        if self.provider in ("hybrid", "http"):
            try:
                result = pending.result(timeout=4) if pending else {}
            except TimeoutError:
                pending.cancel()
                result = {}
            if not result:
                return ForgetResult(removed, error="forget_remote_failed" if complete else "forget_failed")
            remote = result["removed"]
        return ForgetResult(removed, remote, "" if complete else "forget_local_failed")

    def _remote_recall(self, query: str, day: int, limit: int, planning: bool) -> list[dict[str, Any]]:
        response = self._post("recall", query=query, day=day, planning=planning, limit=min(50, max(1, limit)))
        return [
            {"Kind": e["kind"], "Day": e["day"], "Text": e["text"], "Tag": e.get("entity") or "",
             "Resolved": e.get("status") in ("done", "expired"),
             **({"SourceGame": e["source_game"]} if e.get("source_game") else {})}
            for e in response.get("entries", [])
        ]

    def recall(self, query: str = "", current_day: int = 1, limit: int = 6, *,
               planning: bool = False) -> list[dict[str, Any]]:
        limit = max(1, limit)
        q = _clean_text(query, 160).lower()
        hybrid = self.provider == "hybrid"
        tokens = [t for t in re.split(r"[\s,，。！？、;；:：]+", q) if len(t) >= (2 if hybrid else 1)]
        with self._lock:
            self._load()
            snapshot = list(self._entries)

        merged = {(e["Kind"], e["Text"]): e for e in snapshot}
        shared = []
        for item in self._remote_recall(q, current_day, limit, planning):
            if item.get("SourceGame"):
                shared.append(item)
            else:
                merged.setdefault((item["Kind"], item["Text"]), item)
        scored: list[tuple[float, dict[str, Any]]] = []
        for idx, e in enumerate(merged.values()):
            kind = str(e.get("Kind") or "find")
            if kind == "promise" and e.get("Resolved"):
                continue
            score = 0.0
            if kind == "preference":
                score += 4.0
            elif kind == "promise":
                score += 5.0
            elif kind == "work_summary":
                score += 2.5
            else:
                score += 1.0
            age = max(0, int(current_day or 1) - int(e.get("Day") or 1))
            score += max(0.0, 2.0 - age * 0.25)
            hay = f"{e.get('Text', '')} {e.get('Tag', '')}".lower()
            relevance = 0.0
            if q:
                if q in hay:
                    relevance += 8.0
                for tok in tokens:
                    if tok in hay:
                        relevance += 3.0 if hybrid else 2.5
                if any(w in q for w in ("昨天", "上次", "干了", "做了")) and kind == "work_summary":
                    relevance += 5.0
                if any(w in q for w in ("偏好", "习惯", "记得", "记住")) and kind == "preference":
                    relevance += 4.0
            if hybrid and relevance < 3:
                continue
            score += relevance + idx * 0.001
            scored.append((score, dict(e)))

        scored.sort(key=lambda pair: pair[0], reverse=True)
        local = [item for _, item in scored[:limit]]
        return local + shared[:min(limit - len(local), max(1, limit // 2))]

    def all_entries(self) -> list[dict[str, Any]]:
        with self._lock:
            self._load()
            return [dict(e) for e in self._entries]
