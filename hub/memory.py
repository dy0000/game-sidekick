"""4-bucket durable cross-day memory store shared across Game Sidekick adapters.

Buckets:
  - preference: long-term player preferences (never evicted by finds)
  - promise: open commitments/reminders (resolved when done, never evicted by finds)
  - work_summary: verified daily summaries (capped at 30)
  - find: routine discoveries/events (capped at 80)
"""
from __future__ import annotations

import json
import re
import threading
import time
from pathlib import Path
from typing import Any


VALID_KINDS = ("preference", "promise", "work_summary", "find")


def _clean_text(text: str, limit: int = 240) -> str:
    cleaned = re.sub(r"[\x00-\x1f\x7f\[\]]+", " ", str(text or "")).strip()
    cleaned = re.sub(r"\s+", " ", cleaned)
    return cleaned[:limit]


class SidekickMemoryStore:
    def __init__(self, path: Path):
        self.path = Path(path)
        self._lock = threading.Lock()
        self.durable = True
        self._entries: list[dict[str, Any]] = []
        self._load()

    def _load(self) -> None:
        if not self.path.is_file():
            self._entries = []
            return
        try:
            raw = json.loads(self.path.read_text(encoding="utf-8-sig"))
            if isinstance(raw, list):
                self._entries = [e for e in raw if isinstance(e, dict) and e.get("Text")]
            else:
                self._entries = []
                self.durable = False
        except Exception:
            # Corrupted file degrades cleanly without crashing the game loop.
            self._entries = []
            self.durable = False

    def _save_locked(self) -> None:
        if not self.durable:
            return
        try:
            self.path.parent.mkdir(parents=True, exist_ok=True)
            tmp = self.path.with_suffix(".tmp")
            tmp.write_text(json.dumps(self._entries, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
            tmp.replace(self.path)
        except OSError:
            self.durable = False

    def _trim_locked(self) -> None:
        prefs = [e for e in self._entries if e.get("Kind") == "preference"][-60:]
        promises = [e for e in self._entries if e.get("Kind") == "promise"][-40:]
        summaries = [e for e in self._entries if e.get("Kind") == "work_summary"][-30:]
        finds = [e for e in self._entries if e.get("Kind") == "find"][-80:]
        self._entries = prefs + promises + summaries + finds

    def note(self, day: int, kind: str, text: str, tag: str = "") -> dict[str, Any] | None:
        clean = _clean_text(text, 240)
        if not clean:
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
        with self._lock:
            # Deduplicate exact same text within the same bucket
            self._entries = [
                e for e in self._entries
                if not (e.get("Kind") == k and e.get("Text") == clean)
            ]
            self._entries.append(entry)
            self._trim_locked()
            self._save_locked()
        return entry

    def note_promise(self, day: int, text: str, tag: str = "") -> dict[str, Any] | None:
        return self.note(day, "promise", text, tag=tag)

    def open_promises(self, limit: int = 8) -> list[dict[str, Any]]:
        with self._lock:
            res = [dict(e) for e in self._entries if e.get("Kind") == "promise" and not e.get("Resolved")]
        return res[-limit:]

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
        return changed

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
            return removed

    def recall(self, query: str = "", current_day: int = 1, limit: int = 6) -> list[dict[str, Any]]:
        q = _clean_text(query, 160).lower()
        tokens = [t for t in re.split(r"[\s,，。！？、;；:：]+", q) if len(t) >= 1]
        with self._lock:
            snapshot = list(self._entries)

        scored: list[tuple[float, dict[str, Any]]] = []
        for idx, e in enumerate(snapshot):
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
            if q:
                if q in hay:
                    score += 8.0
                for tok in tokens:
                    if tok in hay:
                        score += 2.5
                if any(w in q for w in ("昨天", "上次", "干了", "做了")) and kind == "work_summary":
                    score += 5.0
                if any(w in q for w in ("偏好", "习惯", "记得", "记住")) and kind == "preference":
                    score += 4.0
            score += idx * 0.001
            scored.append((score, dict(e)))

        scored.sort(key=lambda pair: pair[0], reverse=True)
        return [item for _, item in scored[: max(1, limit)]]

    def all_entries(self) -> list[dict[str, Any]]:
        with self._lock:
            return [dict(e) for e in self._entries]
