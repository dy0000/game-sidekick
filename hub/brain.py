"""Shared chat, planning and memory orchestration for push adapters."""
from __future__ import annotations

import http.client
import json
import logging
import re
import threading
from types import ModuleType
from typing import Any, Callable

from .llm import call_llm, configured_provider
from .memory import SidekickMemoryStore

LOG = logging.getLogger(__name__)


class SidekickBrain:
    def __init__(
        self,
        *,
        profile: ModuleType,
        memory: SidekickMemoryStore,
        config_loader: Callable[[], tuple[dict[str, Any], dict[str, str]]],
    ):
        self.profile = profile
        self.memory = memory
        self._config_loader = config_loader
        self._calls_day = -1
        self._calls_used = 0
        self._budget_lock = threading.Lock()

    def is_model_configured(self) -> bool:
        return configured_provider(*self._config_loader()) is not None

    def _consume_budget(self, day: int, limit: int, *, proactive: bool) -> bool:
        with self._budget_lock:
            if day != self._calls_day:
                self._calls_day = day
                self._calls_used = 0
            cap = 4 * limit // 5 if proactive else limit
            if limit > 0 and self._calls_used >= cap:
                return False
            self._calls_used += 1
            return True

    def respond_chat(
        self,
        *,
        user_text: str,
        mode: str,
        partner_name: str,
        world_snapshot: dict[str, Any],
        memory: SidekickMemoryStore | None = None,
    ) -> dict[str, Any]:
        """Return {'reply': str, 'directive': str | None, 'used_model': bool}."""
        day = int((world_snapshot.get("clock") or {}).get("day") or 1)
        clean = str(user_text or "").strip()[:300]
        book = self.memory if memory is None else memory

        # Memory commands work deterministically even without an LLM!
        if mode == "remember":
            saved = book.note(day, "preference", clean, tag="host_pref")
            reply = self.profile.TEXT["remember"].format(text=clean) if saved else self.profile.TEXT["remember_failed"]
            return {"reply": reply, "directive": None, "used_model": False}
        if mode == "forget":
            result = book.forget_result(clean)
            message = result.error or ("forget" if result.removed else "forget_missing")
            if not result.error and result.removed and book.provider == "hybrid":
                message = "forget_hybrid"
            reply = self.profile.TEXT[message].format(text=clean, count=result.removed,
                                                      local=result.local, remote=result.remote)
            if book.companion and not result.error:
                reply += self.profile.TEXT["forget_shared_scope"]
            return {"reply": reply, "directive": None, "used_model": False}

        # The game receives the original text and handles offline chat itself.
        fallback = {"reply": clean if mode == "notice" else "", "directive": None, "used_model": False}
        cfg, env_vals = self._config_loader()
        provider = configured_provider(cfg, env_vals)
        if provider is None:
            return fallback
        url, api_mode, api_key = provider
        max_calls = int(cfg.get("CoopMaxModelCallsPerDay", 24))
        model = str(cfg.get("Model") or "deepseek-chat").strip() or "deepseek-chat"
        if not self._consume_budget(day, max_calls, proactive=mode in {"plan", "notice"}):
            return fallback

        system_prompt = self.profile.chat_prompt(cfg, partner_name, mode)
        recalled = book.recall(clean, current_day=day, limit=5, planning=mode == "plan")
        user_payload = json.dumps(
            {
                "mode": mode,
                ("reason" if mode == "plan" else "observation" if mode == "notice" else "host_message"): clean,
                "world": world_snapshot,
                "memories": [m.get("Text") for m in recalled],
            },
            ensure_ascii=False,
        )

        try:
            content = call_llm(url, api_mode, api_key, model, system_prompt, user_payload)
            if not content.strip():
                raise ValueError("empty model response")
            parsed = self._parse_json_reply(content)
            reply = str(parsed.get("reply") or "").strip()
            reply = (" ".join(reply.splitlines()) if mode == "plan" else reply)[:120]
            directive_raw = str(parsed.get("directive") or "").strip().lower()
            directive = self.profile.validate_directive(directive_raw, mode=mode, player_text=clean)
            return {"reply": reply, "directive": directive, "used_model": True}
        except (http.client.HTTPException, OSError, ValueError) as exc:
            LOG.warning("Model reply unavailable: %s", exc)
            return fallback

    def respond_peer_banter(
        self, *, speaker: dict[str, Any], partner: dict[str, Any], clock: dict[str, Any],
        memory: SidekickMemoryStore, incoming_line: str = "", incoming_speaker: str = "",
    ) -> tuple[str, str | None, bool]:
        day = int(clock.get("day") or 1)
        fallback, allowed = self.profile.offline_banter(speaker, partner, clock, incoming_line)

        cfg, env_vals = self._config_loader()
        provider = configured_provider(cfg, env_vals)
        if provider is None or not self._consume_budget(day, int(cfg.get("CoopMaxModelCallsPerDay", 24)), proactive=True):
            return fallback
        model = str(cfg.get("Model") or "deepseek-chat").strip() or "deepseek-chat"
        prompt = self.profile.banter_prompt(cfg, speaker)
        scene = self.profile.banter_scene
        recalled = memory.recall(incoming_line, current_day=day, limit=3)
        payload = json.dumps({"mode": "banter", "speaker": scene(speaker), "partner": scene(partner), "clock": clock,
                              "incoming_line": incoming_line, "incoming_speaker": incoming_speaker,
                              "allowed_directives": sorted(allowed), "memories": [m.get("Text") for m in recalled]},
                             ensure_ascii=False)
        try:
            parsed = self._parse_json_reply(call_llm(*provider, model, prompt, payload))
            reply = str(parsed.get("reply") or "").strip().splitlines()
            directive = self.profile.validate_directive(str(parsed.get("directive") or ""), mode="plan")
            if reply:
                return reply[0][:45], directive if directive in allowed else None, True
        except (http.client.HTTPException, OSError, ValueError) as exc:
            LOG.warning("Model reply unavailable: %s", exc)
            return fallback
        return fallback

    @staticmethod
    def _parse_json_reply(content: str) -> dict[str, Any]:
        text = content.strip()
        if text.startswith("```"):
            text = re.sub(r"^```[a-zA-Z0-9_-]*\s*", "", text)
            text = re.sub(r"\s*```$", "", text)
        start = text.find("{")
        end = text.rfind("}")
        if start >= 0 and end > start:
            try:
                obj = json.loads(text[start : end + 1])
                if isinstance(obj, dict):
                    return obj
            except json.JSONDecodeError:
                pass
        raise ValueError("invalid model JSON reply")
