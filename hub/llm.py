"""Shared OpenAI-compatible model transport and URL validation."""
from __future__ import annotations

import json
import re
import urllib.parse
import urllib.request
from typing import Any


def normalize_api_mode(mode: str | None) -> str:
    return "responses" if (mode or "").strip().lower() in ("responses", "response") else "chat_completions"


def validate_model_base_url(base_url: str, api_mode: str = "chat_completions") -> tuple[str, bool]:
    addr = base_url.strip()
    authority = re.match(r"^(https?)://([^/?#\\]+)", addr, re.IGNORECASE)
    parsed = urllib.parse.urlsplit(addr)
    if not authority or not parsed.hostname or parsed.netloc != authority[2]:
        raise ValueError("invalid_base_url_scheme")
    _ = parsed.port  # Reject malformed and out-of-range ports.
    if re.search(r"[\\\s?#]", addr) or "@" in parsed.netloc:
        raise ValueError("invalid_base_url_components")
    loopback = re.fullmatch(r"(?:localhost|127\.0\.0\.1|\[::1\])(?::[0-9]+)?", parsed.netloc, re.IGNORECASE) is not None
    if parsed.scheme == "http" and not loopback:
        raise ValueError("non_loopback_http_rejected")
    path = re.sub(r"/(?:chat/completions|responses)$", "", parsed.path.rstrip("/"), flags=re.IGNORECASE)
    base = urllib.parse.urlunsplit((parsed.scheme.lower(), parsed.netloc.lower(), path, "", ""))
    return base + ("/responses" if normalize_api_mode(api_mode) == "responses" else "/chat/completions"), loopback


def configured_provider(cfg: dict[str, Any], env: dict[str, str]) -> tuple[str, str, str] | None:
    if not cfg.get("CoopUseModel", True):
        return None
    api_key = (env.get("DEEPSEEK_API_KEY") or env.get("OPENAI_API_KEY") or "").strip()
    base_url = env.get("DEEPSEEK_BASE_URL") or env.get("OPENAI_BASE_URL") or "https://api.deepseek.com"
    api_mode = str(cfg.get("ModelApiMode") or "chat_completions").strip()
    try:
        url, is_loopback = validate_model_base_url(base_url, api_mode)
    except ValueError:
        return None
    if api_key or is_loopback:
        return url, api_mode, api_key
    return None


def call_llm(
    url: str,
    api_mode: str,
    api_key: str,
    model: str,
    system_prompt: str,
    user_payload: str,
    *, max_tokens: int = 140,
) -> str:
    is_resp = str(api_mode).strip().lower() in ("responses", "response")
    if is_resp:
        body: dict[str, Any] = {
            "model": model,
            "instructions": system_prompt,
            "input": [{"role": "user", "content": user_payload}],
            "max_output_tokens": max_tokens,
        }
    else:
        body = {
            "model": model,
            "messages": [
                {"role": "system", "content": system_prompt},
                {"role": "user", "content": user_payload},
            ],
            "temperature": 0.6,
            "max_tokens": max_tokens,
        }
    raw = json.dumps(body, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(url, data=raw, method="POST")
    req.add_header("Content-Type", "application/json; charset=utf-8")
    if api_key:
        req.add_unredirected_header("Authorization", f"Bearer {api_key}")
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    with opener.open(req, timeout=10.0) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    if not isinstance(data, dict):
        raise ValueError("expected an object from the model provider")
    if is_resp:
        if isinstance(data.get("output_text"), str) and data["output_text"].strip():
            return data["output_text"].strip()
        for item in data["output"] if isinstance(data.get("output"), list) else ():
            parts = item.get("content") if isinstance(item, dict) else None
            for part in parts if isinstance(parts, list) else ():
                if not isinstance(part, dict):
                    continue
                if part.get("type") == "output_text" and part.get("text"):
                    return str(part["text"]).strip()
        return ""
    choices = data.get("choices") or []
    if isinstance(choices, list) and choices and isinstance(choices[0], dict):
        message = choices[0].get("message")
        if isinstance(message, dict):
            return str(message.get("content") or "").strip()
    return ""
