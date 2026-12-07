"""4-bucket durable cross-day memory store shared across Game Sidekick adapters.

Buckets:
  - preference: long-term player preferences (never evicted by finds)
  - promise: open commitments/reminders (resolved when done, never evicted by finds)
  - work_summary: verified daily summaries (capped at 30)
  - find: routine discoveries/events (capped at 80)
"""
from __future__ import annotations

import json
import logging
import re
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPException
from pathlib import Path
from typing import Any
from urllib import parse, request
from urllib.error import HTTPError


VALID_KINDS = ("preference", "promise", "work_summary", "find")
LOG = logging.getLogger(__name__)
MIRROR = ThreadPoolExecutor(max_workers=1, thread_name_prefix="memory-mirror")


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
        self._lock = threading.Lock()
        self.durable = provider in ("local_json", "hybrid")
        self._entries: list[dict[str, Any]] = []
        if self.durable:
            self._load()

    def _load(self) -> None:
        try:
            raw = json.loads(self.path.read_text(encoding="utf-8-sig"))
            if not isinstance(raw, list):
                raise ValueError("expected a list")
            self._entries = [e for e in raw if isinstance(e, dict) and e.get("Text")]
        except FileNotFoundError:
            pass
        except (OSError, ValueError) as exc:
            LOG.warning("Cannot load memory file %s: %s", self.path, exc)
            self.durable = False

    def _save_locked(self) -> None:
        if not self.durable:
            return
        try:
            self.path.parent.mkdir(parents=True, exist_ok=True)
            tmp = self.path.with_suffix(".tmp")
            tmp.write_text(json.dumps(self._entries, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
            tmp.replace(self.path)
        except OSError as exc:
            LOG.warning("Cannot save memory file %s: %s", self.path, exc)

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
            if operation == "forget" and type(result.get("removed")) is not int:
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
        if self.provider != "http":
            with self._lock:
                self._entries = [
                    e for e in self._entries
                    if not (e.get("Kind") == k and e.get("Text") == clean)
                ]
                self._entries.append(entry)
                self._trim_locked()
                self._save_locked()
        fields = {}
        if entry["Tag"]:
            fields["entity"] = entry["Tag"]
        if k == "promise":
            fields["status"] = "open"
        result = self._write_remote("note", background=background, day=entry["Day"], kind=k, text=clean, **fields)
        if self.provider == "http" and not background and not result.get("ok"):
            return None
        return entry

    def note_promise(self, day: int, text: str, tag: str = "") -> dict[str, Any] | None:
        return self.note(day, "promise", text, tag=tag)

    def open_promises(self, limit: int = 8) -> list[dict[str, Any]]:
        remote = self._remote_recall("", 2**31 - 1, 50, True)
        with self._lock:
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
        kw = _clean_text(keyword, 80).lower()
        if not kw:
            return 0
        with self._lock:
            before = len(self._entries)
            self._entries = [
                e for e in self._entries
                if kw not in f"{e.get('Text', '')} {e.get('Tag', '')}".lower()
            ]
            removed = before - len(self._entries)
            if removed > 0:
                self._save_locked()
        return max(removed, int(self._write_remote("forget", keyword=kw).get("removed") or 0))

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
            return [dict(e) for e in self._entries]
