"""Zero-dependency local Web Configuration & Co-op Control UI for Game Sidekick.

Listens strictly on 127.0.0.1 (never exposed to LAN/Internet).
Lets users visually configure LLM provider/API key/budget, persona, pluggable memory,
browse/delete local memories, test model & memory connectivity, control live co-op
sessions via CoopBridge/v1, and copy ready-to-paste MCP configs for AI clients.

Usage:
    python webui/server.py --port 6199 --open
"""
from __future__ import annotations

import argparse
import base64
import json
import logging
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
import webbrowser
from http.client import HTTPException
from http.server import ThreadingHTTPServer
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[1]
WEBUI_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(REPO_ROOT))
from sdk.python.game_sidekick import SidekickClient
from hub import PushAdapterBridge
from hub.http_server import ConfigFileError, ConfigFiles, LocalHandler, mount_routes, parse_env_file, read_json_object
from hub.llm import normalize_api_mode, validate_model_base_url
from webui.games import DEFAULT_GAME, GAMES, GameProfile, get_profile
from webui.voice_daemon import BackgroundVoiceDaemon, HOTKEY_VK_MAP

LOG = logging.getLogger(__name__)
NETWORK_ERRORS = (OSError, HTTPException)


def _offline_error(exc: OSError) -> bool:
    reason = exc.reason if isinstance(exc, urllib.error.URLError) and not isinstance(exc, urllib.error.HTTPError) else exc
    return isinstance(reason, (FileNotFoundError, ConnectionRefusedError, TimeoutError))


PROVIDER_PRESETS = [
    {"id": "deepseek", "name": "DeepSeek 官方", "base_url": "https://api.deepseek.com", "model": "deepseek-chat", "api_mode": "chat_completions"},
    {"id": "siliconflow", "name": "硅基流动", "base_url": "https://api.siliconflow.cn/v1", "model": "deepseek-ai/DeepSeek-V3", "api_mode": "chat_completions"},
    {"id": "openai", "name": "OpenAI", "base_url": "https://api.openai.com/v1", "model": "gpt-4o-mini", "api_mode": "responses"},
    {"id": "ollama", "name": "本地 Ollama", "base_url": "http://127.0.0.1:11434/v1", "model": "qwen3:14b", "api_mode": "chat_completions"},
    {"id": "custom", "name": "自定义网关", "base_url": "", "model": "", "api_mode": "chat_completions"},
]

DEFAULT_TOGETHER_CONFIG: dict[str, Any] = {
    "CoopMode": "auto",
    "CoopAutoSummon": True,
    "CoopPlayAlong": False,
    "CoopFarmhand": False,
    "CoopUseModel": True,
    "CoopMaxModelCallsPerDay": 0,
    "CoopModelTokenBudgetPerDay": 0,
    "CoopHarvest": True,
    "CoopGoal": "和房主分工照料农场，农活结束后按人格钓鱼或采集，并存入共享箱。",
    "CoopPersona": "农场伙伴",
    "CoopPersonaRole": "",
    "CoopPersonaStyle": "",
    "CoopPersonaPrompt": "",
    "CoopPersonaBias": "",
    "CoopChat": True,
    "CoopRemember": True,
    "CoopMemoryProvider": "local_json",
    "CoopSharedMemory": False,
    "CoopMemoryEndpoint": "",
    "CoopMemoryTokenFile": "",
    "CoopCurfewTime": 2200,
    "CoopTrace": False,
    "AgentOverlay": True,
    "Model": "deepseek-chat",
    "ModelApiMode": "chat_completions",
    "ApiKeyFile": ".env",
}


ALLOWED_COOP_MODES = {"auto", "host_only", "farmhand", "off"}
ALLOWED_MEMORY_PROVIDERS = {"local_json", "hybrid", "http", "none"}
ALLOWED_API_MODES = {"chat_completions", "responses"}
ALLOWED_PERSONA_BIASES = {"", "farm", "fish", "mine", "forage"}
WRITABLE_CONFIG_KEYS = tuple(k for k in DEFAULT_TOGETHER_CONFIG if k != "ApiKeyFile")

VOICE_PRESETS = [
    {
        "id": "browser_free",
        "name": "浏览器免费语音",
        "desc": "零配置零费用，开箱即用",
        "tts_provider": "browser",
        "tts_base_url": "",
        "tts_model": "",
        "tts_voice": "",
        "stt_provider": "browser",
        "stt_base_url": "",
        "stt_model": "",
    },
    {
        "id": "siliconflow_voice",
        "name": "硅基流动语音",
        "desc": "CosyVoice2 + SenseVoice",
        "tts_provider": "openai",
        "tts_base_url": "https://api.siliconflow.cn/v1",
        "tts_model": "FunAudioLLM/CosyVoice2-0.5B",
        "tts_voice": "FunAudioLLM/CosyVoice2-0.5B:anna",
        "stt_provider": "openai",
        "stt_base_url": "https://api.siliconflow.cn/v1",
        "stt_model": "FunAudioLLM/SenseVoiceSmall",
    },
    {
        "id": "openai_voice",
        "name": "OpenAI 语音",
        "desc": "gpt-4o-mini-tts + Transcribe",
        "tts_provider": "openai",
        "tts_base_url": "https://api.openai.com/v1",
        "tts_model": "gpt-4o-mini-tts",
        "tts_voice": "alloy",
        "stt_provider": "openai",
        "stt_base_url": "https://api.openai.com/v1",
        "stt_model": "gpt-4o-mini-transcribe",
    },
    {
        "id": "gpt_sovits",
        "name": "本地 GPT-SoVITS",
        "desc": "克隆自定义伙伴音色",
        "tts_provider": "gpt_sovits",
        "tts_base_url": "http://127.0.0.1:9880",
        "tts_model": "",
        "tts_voice": "",
        "stt_provider": "browser",
        "stt_base_url": "",
        "stt_model": "",
    },
]

DEFAULT_VOICE_CONFIG: dict[str, Any] = {
    "tts_provider": "browser",
    "tts_auto_speak": True,
    "tts_speak_milestones": False,
    "tts_base_url": "",
    "tts_model": "gpt-4o-mini-tts",
    "tts_voice": "alloy",
    "tts_speed": 1.0,
    "tts_volume": 0.9,
    "tts_ref_audio": "",
    "tts_prompt_text": "",
    "tts_prompt_lang": "zh",
    "stt_provider": "browser",
    "stt_lang": "zh-CN",
    "stt_base_url": "",
    "stt_model": "FunAudioLLM/SenseVoiceSmall",
    "voice_command_mode": "smart",
    "voice_auto_send": True,
    "voice_background_enabled": True,
    "voice_global_hotkey": "F9",
    "voice_hotkey_mode": "hold",
    "voice_continuous_listen": False,
    "voice_wake_words": "",
}

ALLOWED_TTS_PROVIDERS = {"off", "browser", "system", "openai", "gpt_sovits"}
ALLOWED_STT_PROVIDERS = {"off", "browser", "openai"}
ALLOWED_VOICE_MODES = {"smart", "advice", "chat"}
ALLOWED_PROMPT_LANGS = {"zh", "en", "ja", "ko"}
ALLOWED_HOTKEYS = {"OFF", "F9", "F7", "F6", "V", "RALT", "SCROLL"}
ALLOWED_HOTKEY_MODES = {"hold", "toggle"}
LANG_TAG_RE = re.compile(r"^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})?$")


def sanitize_bcp47_lang(lang: str | None, default: str = "zh-CN") -> str:
    val = str(lang or "").strip()
    return val if LANG_TAG_RE.fullmatch(val) else default


PEER_DIRECT_CMD_RE = re.compile(
    r"^(?:暂停|停止|别动|先停|继续|恢复|开始|开启|打开|允许|关闭|关掉|禁止|不许|别再|把|预算|"
    r"记住|记一下|记着|别忘|忘掉|忘记|清空|去|帮|先|快|赶紧|今天|现在|陪|过来|回家|睡觉|"
    r"浇水|收菜|收获|钓鱼|下矿|挖矿|种菜|种地|喂|买|卖|你好|在吗|累不累|辛苦|干得好|"
    r"采集|砍树|添柴|存箱|跟随|做饭|烹饪|一起|各自|打怪|战斗|回营地|"
    r"给我|查背包|背包|看看你包里|你有什么|包里有什么|挖树桩|铲树桩|交出物资)"
)


def extract_target_peer_name(text: str, peer_names: list[str], game_id: str = DEFAULT_GAME) -> tuple[str | None, str]:
    """Match an online AI helper's name at the start of a spoken utterance (e.g. '小麦，开启钓鱼' or '让阿渔暂停')."""
    raw = text.strip()
    if not raw or not peer_names:
        return None, raw
    cleaned_names = sorted({n.strip() for n in peer_names if isinstance(n, str) and n.strip()}, key=len, reverse=True)
    seps = " \t，,。！？!?：:、"

    def direct_command(tail: str) -> bool:
        return bool(PEER_DIRECT_CMD_RE.match(tail))

    for name in cleaned_names:
        # Pattern 1a: "<name><separator><rest>" (explicit pause/punctuation, safe for any name length)
        if raw.startswith(name) and len(raw) > len(name):
            after = raw[len(name):]
            if after[0] in seps:
                rest = after.lstrip(seps)
                if rest:
                    return name, rest
            # Pattern 1b: "<name><direct command verb>" (2+ char names only; avoids stripping e.g. '小麦熟了...')
            elif len(name) >= 2 and (get_profile(game_id).voice_passthrough or direct_command(after)):
                return name, after.strip()
        # Pattern 2: "(让|叫|跟|对|给|请)<name>[sep]<rest>" (1-char names require explicit sep or command verb)
        m = re.match(rf"^(?:让|叫|跟|对|给|请){re.escape(name)}(.*)$", raw)
        if m:
            tail = m.group(1)
            if not tail:
                continue
            if len(name) >= 2 or tail[0] in seps or direct_command(tail):
                rest = tail.lstrip(seps)
                if rest:
                    return name, rest
    return None, raw

def validate_voice_endpoint(base_url: str, suffix: str) -> tuple[str, bool]:
    """Validate TTS/STT URL using the same SSRF guard as model endpoints (HTTPS or loopback HTTP)."""
    addr = base_url.strip()
    parsed = urllib.parse.urlparse(addr)
    host = (parsed.hostname or "").lower()
    is_loopback = host in ("127.0.0.1", "localhost", "::1")
    if parsed.scheme not in ("https", "http") or not host:
        raise ValueError("invalid_voice_url_scheme")
    if parsed.scheme == "http" and not is_loopback:
        raise ValueError("non_loopback_http_rejected")
    if parsed.username or parsed.password or parsed.query or parsed.fragment:
        raise ValueError("invalid_voice_url_components")
    trimmed = urllib.parse.urlunsplit((parsed.scheme, parsed.netloc.lower(), parsed.path.rstrip("/"), "", ""))
    if suffix and not trimmed.lower().endswith(suffix.lower()):
        trimmed = trimmed + suffix
    return trimmed, is_loopback


def voice_api_key(body: dict[str, Any], env: dict[str, str], url: str, suffix: str,
                  saved_base: str, key_name: str) -> str:
    explicit = str(body.get("api_key") or "").strip()
    if explicit:
        return explicit
    saved_key = env.get(key_name)
    if saved_key and saved_base and url == validate_voice_endpoint(saved_base, suffix)[0]:
        return saved_key
    model_key = env.get("DEEPSEEK_API_KEY") or env.get("OPENAI_API_KEY")
    if model_key:
        model_base = env.get("DEEPSEEK_BASE_URL") or env.get("OPENAI_BASE_URL") or "https://api.deepseek.com"
        model_url, _ = validate_model_base_url(model_base)
        if url == validate_voice_endpoint(model_url.removesuffix("/chat/completions"), suffix)[0]:
            return model_key
    return ""


def parse_voice_intent(
    raw_text: str, mode: str = "smart", game_id: str = "stardew-valley"
) -> dict[str, Any]:
    """Classify a spoken player utterance into a native co-op control command, work directive,
    memory note, or casual voice chat."""
    text = raw_text.strip()
    if not text:
        raise ValueError("empty_voice_text")
    m = mode if mode in ALLOWED_VOICE_MODES else "smart"
    if m == "chat":
        return {"kind": "chat", "mode": "chat", "text": text, "summary": "语音聊天"}
    if m == "advice":
        return {"kind": "chat", "mode": "advice", "text": text, "summary": "语音指挥（建议）"}

    profile = get_profile(game_id)
    if profile.voice_passthrough:
        return {"kind": "chat", "mode": "chat", "text": text, "summary": "语音聊天或指令"}
    clean = re.sub(r"[。！？!?，,\s]+$", "", text)

    # 1. Direct pause / resume
    if re.fullmatch(r"(?:请|先|帮我)?(?:暂停|暂停帮手|暂停一下|停一下|停下|先停下|停工|别干了|先歇会|休息一下)", clean):
        return {"kind": "control", "op": "pause", "summary": "语音指挥：暂停帮手"}
    if re.fullmatch(r"(?:请|现在)?(?:恢复|恢复运行|恢复帮手|继续|继续干活|开始干活|接着干|动起来|开工)", clean):
        return {"kind": "control", "op": "resume", "summary": "语音指挥：恢复运行"}

    # 2. Direct budget update (e.g. "预算设为1500", "今天最多花800金", "采购预算改成0")
    bm = re.search(r"(?:预算|采购预算|每日预算|最多花|花费上限)[^\d]{0,6}(\d{1,6})", clean)
    if bm and profile.ui.get("budget"):
        limit = max(0, min(50000, int(bm.group(1))))
        return {"kind": "control", "op": "set_budget", "gold_limit": limit, "summary": f"语音指挥：每日预算设为 {limit} 金"}

    # 3. Direct permission toggle (enable / disable)
    en_match = re.search(r"(?:开启|打开|允许|放开|可以去|恢复)", clean)
    dis_match = re.search(r"(?:关闭|关掉|禁止|不准|不要去|别去|停用|取消)", clean)
    if (en_match or dis_match) and not (en_match and dis_match):
        enabled = bool(en_match)
        for key, label, kws in profile.voice_perms:
            if any(kw in clean for kw in kws):
                return {
                    "kind": "control",
                    "op": "set_perms",
                    "key": key,
                    "enabled": enabled,
                    "summary": f"语音指挥：{'开启' if enabled else '关闭'}{label}",
                }

    # 4. Memory remember / forget
    rm = re.match(r"^(?:请你?|帮我)?(?:记住|记一下|别忘了)[：:，,\s]*(.+)$", clean)
    if rm and rm.group(1).strip():
        note = rm.group(1).strip()
        return {"kind": "chat", "mode": "remember", "text": note, "summary": f"语音记忆：{note[:24]}"}
    fm = re.match(r"^(?:请你?|帮我)?(?:忘掉|忘记|删除记忆|别记了?)[：:，,\s]*(.+)$", clean)
    if fm and fm.group(1).strip():
        kw = fm.group(1).strip()
        return {"kind": "chat", "mode": "forget", "text": kw, "summary": f"语音遗忘：{kw[:24]}"}

    if any(kw in clean for kw in profile.advice_words):
        return {"kind": "chat", "mode": "advice", "text": text, "summary": "语音指挥：已派发行动建议"}

    return {"kind": "chat", "mode": "chat", "text": clean if not profile.advice_words else text, "summary": "语音聊天"}


def validate_http_url(url: str) -> tuple[str, bool]:
    addr = url.strip().rstrip("/")
    parsed = urllib.parse.urlparse(addr)
    host = (parsed.hostname or "").lower()
    if parsed.scheme not in ("http", "https") or not host:
        raise ValueError("invalid_http_url")
    if parsed.username or parsed.password:
        raise ValueError("invalid_url_userinfo")
    return addr, host in ("127.0.0.1", "localhost", "::1")


def mask_secret(val: str) -> str:
    val = val.strip()
    if not val:
        return ""
    if len(val) <= 8:
        return "*" * len(val)
    return f"{val[:4]}****{val[-4:]}"


def write_env_file(path: Path, updates: dict[str, str]) -> None:
    existing_lines = path.read_text(encoding="utf-8-sig", errors="replace").splitlines() if path.is_file() else []
    remaining = dict(updates)
    new_lines: list[str] = []
    for raw in existing_lines:
        stripped = raw.strip()
        if stripped and not stripped.startswith("#") and "=" in stripped:
            key = stripped.split("=", 1)[0].strip()
            if key in remaining:
                val = remaining.pop(key)
                if val:
                    new_lines.append(f"{key}={val}")
                continue
        new_lines.append(raw)
    for k, v in remaining.items():
        if v:
            new_lines.append(f"{k}={v}")
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("\n".join(new_lines).rstrip() + "\n", encoding="utf-8")


class PushClient:
    """Give an in-process push bridge the same call shape as SidekickClient."""

    def __init__(self, bridge: PushAdapterBridge):
        self.bridge = bridge
        self.observe = bridge.observe
        self.events = bridge.events
        self.tools = bridge.tools

    def control(self, op: str, **body) -> dict:
        return self.bridge.control(self._request({"op": op, **body}))

    def chat(self, text: str, **body) -> dict:
        return self.bridge.chat(self._request({"text": text, **body}))

    def _request(self, body: dict) -> dict:
        return {"session_id": self.bridge.observe()["session_id"],
                **{key: value for key, value in body.items() if value is not None}}


class WebUIState:
    def __init__(self, together_dir: Path | None = None, connection_file: Path | None = None, game: str = "auto"):
        self.active_game = game
        self.settings_profile = get_profile(DEFAULT_GAME if game == "auto" else game)
        self.connection_files = {p.id: p.connection_file() for p in GAMES.values()}
        if connection_file:
            self.connection_files[self.settings_profile.id] = connection_file.resolve()
        self._directories = {self.settings_profile.id: self.settings_profile.config_dir(
            together_dir, self.connection_files[self.settings_profile.id])}
        if together_dir is None and self.settings_profile.migrate_memory:
            self.settings_profile.migrate_memory(self.together_dir)
        self._files = {
            p.id: ConfigFiles({**DEFAULT_TOGETHER_CONFIG, "CoopGoal": p.goal, "CoopPersona": p.persona})
            for p in GAMES.values()
        }
        self._voice_cache_key: tuple[Path, float | None] | None = None
        self._voice_cache_val: dict[str, Any] | None = None
        self.push_bridges = {p.id: self._make_push_bridge(p) for p in GAMES.values() if p.push}
        self.voice_daemon = BackgroundVoiceDaemon(self)

    def _make_push_bridge(self, profile: GameProfile) -> PushAdapterBridge:
        files = self._files[profile.id]
        return PushAdapterBridge(
            profile=profile.push, version=lambda: profile.push.installed_version(self.connection_files[profile.id]),
            data_dir=self._directory(profile) / "data",
            config_loader=lambda: files.load(self._directory(profile)),
            auto_summon_setter=lambda enabled: files.persist_auto_summon(self._directory(profile), enabled),
        )

    def _directory(self, profile: GameProfile) -> Path:
        if profile.id not in self._directories:
            self._directories[profile.id] = profile.config_dir(None, self.connection_files[profile.id])
        return self._directories[profile.id]

    @property
    def together_dir(self) -> Path:
        return self._directory(self.settings_profile)

    def resolve_game_id(self, requested: str = "") -> str:
        req = str(requested or "").strip().lower()
        if req:
            return get_profile(req).id
        if self.active_game != "auto":
            return self.settings_profile.id
        return next((game_id for game_id, bridge in self.push_bridges.items() if bridge.is_connected()), DEFAULT_GAME)

    def profile(self, game: str = "") -> GameProfile:
        return get_profile(self.resolve_game_id(game))

    def config_path(self, profile: GameProfile | None = None) -> Path:
        return self._directory(profile or self.settings_profile) / "config.json"

    def select_config_dir(self, directory: str, profile: GameProfile | None = None) -> None:
        profile = profile or self.settings_profile
        path = profile.config_dir(directory, self.connection_files[profile.id])
        self._directories[profile.id] = path
        if bridge := self.push_bridges.get(profile.id):
            bridge.rebind_data_dir(path / "data")

    def read_config(self, path: Path | None = None, profile: GameProfile | None = None) -> dict[str, Any]:
        profile = profile or self.settings_profile
        return self._files[profile.id].read_config(path or self.config_path(profile))

    def env_path(self, cfg: dict[str, Any] | None = None, *, for_write: bool = False, profile: GameProfile | None = None) -> Path:
        profile = profile or self.settings_profile
        directory = self._directory(profile)
        c = cfg or self.read_config(profile=profile)
        key_file = str(c.get("ApiKeyFile") or ".env").strip()
        p = Path(key_file)
        resolved = p if p.is_absolute() else (directory / p)
        if for_write:
            base = directory.resolve()
            target = resolved.resolve()
            if base != target.parent and base not in target.parents:
                raise ValueError("api_key_file_outside_together_dir")
        return resolved

    def get_settings_payload(self, profile: GameProfile | None = None) -> dict[str, Any]:
        profile = profile or self.settings_profile
        directory = self._directory(profile)
        cfg = self.read_config(profile=profile)
        ep = self.env_path(cfg, profile=profile)
        env_vals = self._files[profile.id].read_env(ep)
        raw_key = env_vals.get("DEEPSEEK_API_KEY") or env_vals.get("OPENAI_API_KEY") or ""
        base_url = env_vals.get("DEEPSEEK_BASE_URL") or env_vals.get("OPENAI_BASE_URL") or "https://api.deepseek.com"
        return {
            "together_dir": str(directory),
            "profile_game": profile.id,
            "fixed_profile": self.active_game != "auto",
            "together_dir_exists": directory.is_dir(),
            "config_exists": self.config_path(profile).is_file(),
            "env_path": str(ep),
            "api_key_set": bool(raw_key),
            "api_key_masked": mask_secret(raw_key),
            "base_url": base_url,
            "presets": PROVIDER_PRESETS,
            "config": {k: cfg.get(k, v) for k, v in DEFAULT_TOGETHER_CONFIG.items()},
        }

    def save_settings(self, body: dict[str, Any]) -> dict[str, Any]:
        profile = get_profile(body["game"]) if body.get("game") else self.settings_profile
        if isinstance(body.get("together_dir"), str) and body["together_dir"].strip():
            self.select_config_dir(body["together_dir"].strip(), profile)
        path = self.config_path(profile)
        cfg = self.read_config(path, profile)
        path.parent.mkdir(parents=True, exist_ok=True)
        incoming_cfg = body.get("config") or {}
        if isinstance(incoming_cfg, dict):
            if "ApiKeyFile" in incoming_cfg and str(incoming_cfg["ApiKeyFile"]) != str(cfg.get("ApiKeyFile", ".env")):
                raise ValueError("api_key_file_cannot_be_changed_via_webui")
            if ("CoopPersona" in incoming_cfg and "CoopSharedMemory" not in incoming_cfg
                    and str(incoming_cfg["CoopPersona"] or "").strip() != cfg["CoopPersona"]):
                cfg["CoopSharedMemory"] = False
            for k in WRITABLE_CONFIG_KEYS:
                if k in incoming_cfg:
                    cfg[k] = incoming_cfg[k]
        # Validate enum and numeric fields cleanly
        if str(cfg.get("CoopMode") or "auto") not in ALLOWED_COOP_MODES:
            cfg["CoopMode"] = "auto"
        if str(cfg.get("CoopMemoryProvider") or "") not in ALLOWED_MEMORY_PROVIDERS:
            cfg["CoopMemoryProvider"] = "local_json"
        if cfg["CoopMemoryProvider"] in ("http", "hybrid") and not str(cfg.get("CoopMemoryEndpoint") or "").strip():
            raise ValueError(f"CoopMemoryEndpoint is required for CoopMemoryProvider={cfg['CoopMemoryProvider']}")
        cfg["CoopSharedMemory"] = cfg.get("CoopSharedMemory") is True
        cfg["CoopAutoSummon"] = bool(cfg.get("CoopAutoSummon", True))
        cfg["CoopPlayAlong"] = bool(cfg.get("CoopPlayAlong", False))
        cfg["ModelApiMode"] = normalize_api_mode(str(cfg.get("ModelApiMode") or "chat_completions"))
        default_persona = profile.persona
        cfg["CoopPersona"] = (str(cfg.get("CoopPersona") or "").strip() or default_persona)[:32]
        cfg["CoopPersonaRole"] = str(cfg.get("CoopPersonaRole") or "").strip()[:70]
        cfg["CoopPersonaStyle"] = str(cfg.get("CoopPersonaStyle") or "").strip()[:100]
        cfg["CoopPersonaPrompt"] = str(cfg.get("CoopPersonaPrompt") or "").strip()[:400]
        bias_val = str(cfg.get("CoopPersonaBias") or "").strip().lower()
        cfg["CoopPersonaBias"] = bias_val if bias_val in ALLOWED_PERSONA_BIASES else ""
        cfg["CoopMaxModelCallsPerDay"] = max(0, min(2**31 - 1, int(cfg.get("CoopMaxModelCallsPerDay", 0))))
        cfg["CoopModelTokenBudgetPerDay"] = max(0, min(2**63 - 1, int(cfg.get("CoopModelTokenBudgetPerDay", 0))))
        cfg["CoopCurfewTime"] = max(1800, min(2500, int(cfg.get("CoopCurfewTime", 2200))))

        env_updates: dict[str, str] = {}
        if isinstance(body.get("base_url"), str) and body["base_url"].strip():
            # Validate before writing so config.json/.env always match C# LocalModelEndpoint rules
            validate_model_base_url(body["base_url"], cfg["ModelApiMode"])
            env_updates["DEEPSEEK_BASE_URL"] = body["base_url"].strip().rstrip("/")
        if bool(body.get("clear_api_key")):
            env_updates["DEEPSEEK_API_KEY"] = ""
            env_updates["OPENAI_API_KEY"] = ""
        elif isinstance(body.get("api_key"), str) and body["api_key"].strip():
            env_updates["DEEPSEEK_API_KEY"] = body["api_key"].strip()
        elif "DEEPSEEK_BASE_URL" in env_updates:
            env_vals = self._files[profile.id].read_env(self.env_path(cfg, profile=profile))
            saved_url = env_vals.get("DEEPSEEK_BASE_URL") or env_vals.get("OPENAI_BASE_URL") or "https://api.deepseek.com"
            if urllib.parse.urlsplit(saved_url).netloc.lower() != urllib.parse.urlsplit(env_updates["DEEPSEEK_BASE_URL"]).netloc.lower():
                env_updates["DEEPSEEK_API_KEY"] = ""
                env_updates["OPENAI_API_KEY"] = ""

        path.write_text(json.dumps(cfg, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        if env_updates:
            write_env_file(self.env_path(cfg, for_write=True, profile=profile), env_updates)
        return {"ok": True, **self.get_settings_payload(profile)}

    def test_model(self, body: dict[str, Any]) -> dict[str, Any]:
        profile = get_profile(body["game"]) if body.get("game") else self.settings_profile
        cfg = self.read_config(profile=profile)
        env_vals = self._files[profile.id].read_env(self.env_path(cfg, profile=profile))
        api_key = str(body.get("api_key") or "").strip()
        saved_url = env_vals.get("DEEPSEEK_BASE_URL") or env_vals.get("OPENAI_BASE_URL") or "https://api.deepseek.com"
        base_url = str(body.get("base_url") or "").strip() or saved_url
        model = (str(body.get("model") or "").strip()) or str(cfg.get("Model") or "deepseek-chat")
        api_mode = normalize_api_mode(str(body.get("api_mode") or cfg.get("ModelApiMode") or "chat_completions"))
        try:
            url, is_loopback = validate_model_base_url(base_url, api_mode)
            if not api_key:
                saved_endpoint, _ = validate_model_base_url(saved_url, api_mode)
                if url != saved_endpoint:
                    return {"ok": False, "error": "api_key_required_for_different_base_url"}
                api_key = env_vals.get("DEEPSEEK_API_KEY") or env_vals.get("OPENAI_API_KEY") or ""
        except ValueError as e:
            return {"ok": False, "error": str(e), "detail": "模型地址仅支持 https:// 或本机 http://127.0.0.1 / http://localhost（与游戏内安全策略一致）"}
        if not api_key and not is_loopback:
            return {"ok": False, "error": "missing_api_key", "detail": "请先填写 API Key（或使用本地 Ollama 地址）"}
        if api_mode == "responses":
            body_obj: dict[str, Any] = {
                "model": model,
                "input": "Reply with OK",
                "max_output_tokens": 16,
            }
        else:
            body_obj = {
                "model": model,
                "messages": [{"role": "user", "content": "Reply with OK"}],
                "max_tokens": 16,
            }
        payload = json.dumps(body_obj).encode("utf-8")
        req = urllib.request.Request(url, data=payload, method="POST")
        req.add_header("Content-Type", "application/json")
        if api_key:
            req.add_unredirected_header("Authorization", f"Bearer {api_key}")
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({})) if is_loopback else urllib.request.build_opener()
        t0 = time.time()
        try:
            with opener.open(req, timeout=10) as resp:
                raw = json.loads(resp.read().decode("utf-8"))
                ms = int((time.time() - t0) * 1000)
                reply = ""
                if api_mode == "responses":
                    if isinstance(raw.get("output_text"), str):
                        reply = raw["output_text"][:80]
                    else:
                        for item in raw.get("output") or []:
                            if not isinstance(item, dict):
                                continue
                            for part in item.get("content") or []:
                                if isinstance(part, dict) and isinstance(part.get("text"), str) and part["text"].strip():
                                    reply = part["text"][:80]
                                    break
                            if reply:
                                break
                else:
                    choices = raw.get("choices") or []
                    if choices:
                        reply = str((choices[0].get("message") or {}).get("content") or "")[:80]
                return {"ok": True, "latency_ms": ms, "model": model, "api_mode": api_mode, "url": url, "reply": reply}
        except urllib.error.HTTPError as e:
            detail = e.read().decode("utf-8", errors="replace")[:300]
            return {"ok": False, "error": f"http_{e.code}", "detail": detail, "api_mode": api_mode, "url": url}
        except (OSError, HTTPException, json.JSONDecodeError, UnicodeError) as e:
            return {"ok": False, "error": type(e).__name__, "detail": str(e)[:300], "api_mode": api_mode, "url": url}

    def test_memory_provider(self, endpoint: str) -> dict[str, Any]:
        ep = endpoint.strip().rstrip("/")
        if not ep:
            return {"ok": False, "error": "empty_endpoint"}
        try:
            ep, is_loopback = validate_http_url(ep)
        except ValueError as e:
            return {"ok": False, "error": str(e)}
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({})) if is_loopback else urllib.request.build_opener()
        try:
            with opener.open(ep + "/health", timeout=3) as resp:
                data = json.loads(resp.read().decode("utf-8"))
                return {"ok": True, "health": data}
        except (OSError, HTTPException, json.JSONDecodeError, UnicodeError) as e:
            return {"ok": False, "error": str(e)[:200]}

    def list_local_memories(self, query: str = "", game: str = "") -> dict[str, Any]:
        profile = self.profile(game)
        return profile.memory.list(self._directory(profile), query)

    def delete_local_memory(self, filename: str, index: int, game: str = "") -> dict[str, Any]:
        profile = self.profile(game)
        return profile.memory.delete(self._directory(profile), filename, index)

    def _bridge_client(self, game_id: str = DEFAULT_GAME, timeout: float = 6.5):
        if bridge := self.push_bridges.get(game_id):
            return PushClient(bridge)
        return SidekickClient.from_file(self.connection_files[game_id], timeout=timeout)

    def live_snapshot(self, after_event: int = 0, game: str = "") -> dict[str, Any]:
        profile = self.profile(game)
        result = {"connected": False, "game_id": profile.id, "permission_specs": profile.permissions}
        if profile.ui.get("auto_summon"):
            result["auto_summon"] = bool(self.read_config(profile=profile).get("CoopAutoSummon", True))
        try:
            client = self._bridge_client(profile.id)
            obs = client.observe()
            if obs.get("game_id", profile.id) != profile.id:
                raise ValueError("connection_game_mismatch")
            evs = client.events(after=after_event, limit=30)
            gd = obs.get("game_data") or {}
            result.update(connected=not profile.require_ready or bool(obs.get("ready")), observe=obs, events=evs)
            if type(gd.get("auto_summon")) is bool:
                result["auto_summon"] = gd["auto_summon"]
            if profile.ui.get("peer_permissions"):
                specs = gd.get("permission_specs")
                if specs is None and not profile.push:
                    try:
                        specs = client.tools().get("permission_specs")
                    except urllib.error.HTTPError as exc:
                        if exc.code not in (404, 405, 501):
                            raise
                if specs is not None:
                    result["permission_specs"] = specs
        except OSError as exc:
            if not _offline_error(exc):
                raise
            result["error"] = str(exc)
        return result

    def set_auto_summon(self, body: dict[str, Any]) -> dict[str, Any]:
        enabled = bool(body.get("enabled"))
        profile = self.profile(body.get("game", ""))
        if not profile.ui.get("auto_summon"):
            return {"ok": False, "game_id": profile.id, "error": "unsupported_op"}
        if not profile.push:
            self._files[profile.id].persist_auto_summon(self._directory(profile), enabled)
        live_synced = False
        try:
            receipt = self._bridge_client(profile.id).control("set_auto_summon", enabled=enabled, command_id=uuid.uuid4().hex)
            live_synced = receipt.get("command_status") in ("committed", "accepted")
        except NETWORK_ERRORS as exc:
            LOG.warning("Cannot sync auto-summon setting: %s", exc)
        return {
            "ok": True, "game_id": profile.id, "auto_summon": enabled, "live_synced": live_synced,
            "detail": "已开启：下次进房会自动召唤 AI 伙伴" if enabled else "已关闭自动召唤：之后可随时点「手动召唤 AI 伙伴」",
        }

    def summon_partner(self, body: dict[str, Any] | None = None) -> dict[str, Any]:
        b = body or {}
        profile = self.profile(b.get("game", ""))
        try:
            return self._bridge_client(profile.id).control("summon", peer_name=b.get("peer_name"), command_id=uuid.uuid4().hex)
        except NETWORK_ERRORS as exc:
            return {"command_status": "rejected", "rejection_code": "game_not_connected",
                    "detail": f"请先启动游戏并进入联机房主存档后再召唤 AI 伙伴（{exc}）"}

    def _live_command(self, body: dict[str, Any], fields: tuple[str, ...]):
        game_id = self.resolve_game_id(body.get("game", ""))
        command_id = body.get("command_id")
        if not isinstance(command_id, str) or not command_id.strip() or len(command_id) > 120:
            raise ValueError("command_id_required")
        if game_id in self.push_bridges:
            fields += ("session_id",)
        return self._bridge_client(game_id), {key: body[key] for key in fields if key in body}

    def live_control(self, body: dict[str, Any]) -> dict[str, Any]:
        op = body.get("op")
        if not isinstance(op, str) or not op.strip():
            raise ValueError("op_required")
        try:
            client, fields = self._live_command(body, ("peer_id", "peer_name", "text", "key", "enabled", "gold_limit", "command_id"))
            return client.control(op, **fields)
        except NETWORK_ERRORS as exc:
            raise ValueError("game_not_connected") from exc

    def live_chat(self, body: dict[str, Any]) -> dict[str, Any]:
        text = body.get("text")
        if not isinstance(text, str) or not text.strip():
            raise ValueError("text_required")
        try:
            client, fields = self._live_command(body, ("peer_id", "peer_name", "mode", "command_id"))
            return client.chat(text, **fields)
        except NETWORK_ERRORS as exc:
            raise ValueError("game_not_connected") from exc

    # ---------- Voice (TTS & STT & Smart Voice Command Dispatch) ----------
    def voice_config_path(self) -> Path:
        return self.together_dir / "voice.json"

    def read_voice_config(self) -> dict[str, Any]:
        p = self.voice_config_path()
        try:
            mtime: float | None = p.stat().st_mtime if p.is_file() else None
        except OSError:
            mtime = None
        key = (p, mtime)
        if self._voice_cache_key == key and self._voice_cache_val is not None:
            return dict(self._voice_cache_val)
        cfg = dict(DEFAULT_VOICE_CONFIG)
        if mtime is not None:
            try:
                loaded = json.loads(p.read_text(encoding="utf-8-sig"))
                if isinstance(loaded, dict):
                    for k in DEFAULT_VOICE_CONFIG:
                        if k in loaded:
                            cfg[k] = loaded[k]
            except (OSError, ValueError) as exc:
                LOG.warning("Cannot read voice settings %s: %s", p, exc)
        self._voice_cache_key = key
        self._voice_cache_val = dict(cfg)
        return cfg

    def get_voice_payload(self) -> dict[str, Any]:
        vcfg = self.read_voice_config()
        ep = self.env_path()
        env_vals = parse_env_file(ep)
        tts_key = env_vals.get("TTS_API_KEY") or ""
        stt_key = env_vals.get("STT_API_KEY") or ""
        shared_key = env_vals.get("DEEPSEEK_API_KEY") or env_vals.get("OPENAI_API_KEY") or ""
        return {
            "voice": vcfg,
            "presets": VOICE_PRESETS,
            "tts_key_set": bool(tts_key),
            "tts_key_masked": mask_secret(tts_key),
            "stt_key_set": bool(stt_key),
            "stt_key_masked": mask_secret(stt_key),
            "shared_key_set": bool(shared_key),
            "daemon": self.voice_daemon.status(),
        }

    def save_voice_settings(self, body: dict[str, Any]) -> dict[str, Any]:
        self.together_dir.mkdir(parents=True, exist_ok=True)
        vcfg = self.read_voice_config()
        incoming = body.get("voice") if isinstance(body.get("voice"), dict) else {}
        for k in DEFAULT_VOICE_CONFIG:
            if k in incoming:
                vcfg[k] = incoming[k]

        if str(vcfg.get("tts_provider") or "browser") not in ALLOWED_TTS_PROVIDERS:
            vcfg["tts_provider"] = "browser"
        if str(vcfg.get("stt_provider") or "browser") not in ALLOWED_STT_PROVIDERS:
            vcfg["stt_provider"] = "browser"
        if str(vcfg.get("voice_command_mode") or "smart") not in ALLOWED_VOICE_MODES:
            vcfg["voice_command_mode"] = "smart"
        if str(vcfg.get("tts_prompt_lang") or "zh") not in ALLOWED_PROMPT_LANGS:
            vcfg["tts_prompt_lang"] = "zh"
        hk = str(vcfg.get("voice_global_hotkey") or "F9").strip().upper()
        vcfg["voice_global_hotkey"] = hk if hk in ALLOWED_HOTKEYS else "F9"
        hkm = str(vcfg.get("voice_hotkey_mode") or "hold").strip().lower()
        vcfg["voice_hotkey_mode"] = hkm if hkm in ALLOWED_HOTKEY_MODES else "hold"

        vcfg["tts_auto_speak"] = bool(vcfg.get("tts_auto_speak", True))
        vcfg["tts_speak_milestones"] = bool(vcfg.get("tts_speak_milestones", False))
        vcfg["voice_auto_send"] = bool(vcfg.get("voice_auto_send", True))
        vcfg["voice_background_enabled"] = bool(vcfg.get("voice_background_enabled", True))
        vcfg["voice_continuous_listen"] = bool(vcfg.get("voice_continuous_listen", False))
        vcfg["voice_wake_words"] = str(vcfg.get("voice_wake_words") or "").strip()[:120]
        vcfg["tts_base_url"] = str(vcfg.get("tts_base_url") or "").strip().rstrip("/")[:240]
        vcfg["tts_model"] = str(vcfg.get("tts_model") or "").strip()[:120]
        vcfg["tts_voice"] = str(vcfg.get("tts_voice") or "").strip()[:120]
        vcfg["tts_ref_audio"] = str(vcfg.get("tts_ref_audio") or "").strip()[:300]
        vcfg["tts_prompt_text"] = str(vcfg.get("tts_prompt_text") or "").strip()[:300]
        vcfg["stt_lang"] = sanitize_bcp47_lang(vcfg.get("stt_lang"), "zh-CN")
        vcfg["stt_base_url"] = str(vcfg.get("stt_base_url") or "").strip().rstrip("/")[:240]
        vcfg["stt_model"] = str(vcfg.get("stt_model") or "").strip()[:120]
        try:
            vcfg["tts_speed"] = round(max(0.6, min(1.6, float(vcfg.get("tts_speed", 1.0)))), 2)
        except (TypeError, ValueError):
            vcfg["tts_speed"] = 1.0
        try:
            vcfg["tts_volume"] = round(max(0.0, min(1.0, float(vcfg.get("tts_volume", 0.9)))), 2)
        except (TypeError, ValueError):
            vcfg["tts_volume"] = 0.9

        if vcfg["tts_provider"] == "openai" and vcfg["tts_base_url"]:
            validate_voice_endpoint(vcfg["tts_base_url"], "/audio/speech")
        elif vcfg["tts_provider"] == "gpt_sovits" and vcfg["tts_base_url"]:
            validate_voice_endpoint(vcfg["tts_base_url"], "/tts")
        if vcfg["stt_provider"] == "openai" and vcfg["stt_base_url"]:
            validate_voice_endpoint(vcfg["stt_base_url"], "/audio/transcriptions")

        env_updates: dict[str, str] = {}
        if bool(body.get("clear_tts_key")):
            env_updates["TTS_API_KEY"] = ""
        elif isinstance(body.get("tts_api_key"), str) and body["tts_api_key"].strip():
            env_updates["TTS_API_KEY"] = body["tts_api_key"].strip()
        if bool(body.get("clear_stt_key")):
            env_updates["STT_API_KEY"] = ""
        elif isinstance(body.get("stt_api_key"), str) and body["stt_api_key"].strip():
            env_updates["STT_API_KEY"] = body["stt_api_key"].strip()

        self.voice_config_path().write_text(json.dumps(vcfg, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        self._voice_cache_key = None
        if env_updates:
            write_env_file(self.env_path(for_write=True), env_updates)
        return {"ok": True, **self.get_voice_payload()}

    def synthesize_tts(self, body: dict[str, Any]) -> tuple[bytes, str]:
        vcfg = self.read_voice_config()
        provider = str(body.get("provider") or vcfg.get("tts_provider") or "browser")
        text = str(body.get("text") or "").strip()[:400]
        if not text:
            raise ValueError("empty_tts_text")
        if provider not in ("openai", "gpt_sovits"):
            raise ValueError("tts_provider_not_server_side")

        env_vals = parse_env_file(self.env_path())
        saved_base = str(vcfg.get("tts_base_url") or "").strip()

        if provider == "openai":
            base_url = str(body.get("base_url") or vcfg.get("tts_base_url") or "").strip()
            if not base_url:
                raise ValueError("missing_tts_base_url")
            url, is_loopback = validate_voice_endpoint(base_url, "/audio/speech")
            api_key = voice_api_key(body, env_vals, url, "/audio/speech", saved_base, "TTS_API_KEY")
            if not api_key and not is_loopback:
                raise ValueError("missing_tts_api_key")
            model = str(body.get("model") or vcfg.get("tts_model") or "gpt-4o-mini-tts").strip()
            voice = str(body.get("voice") or vcfg.get("tts_voice") or "alloy").strip()
            speed = max(0.6, min(1.6, float(body.get("speed", vcfg.get("tts_speed", 1.0)))))
            payload = json.dumps({
                "model": model,
                "voice": voice,
                "input": text,
                "speed": speed,
                "response_format": "mp3",
            }, ensure_ascii=False).encode("utf-8")
            req = urllib.request.Request(url, data=payload, method="POST")
            req.add_header("Content-Type", "application/json")
            if api_key:
                req.add_unredirected_header("Authorization", f"Bearer {api_key}")
            opener = urllib.request.build_opener(urllib.request.ProxyHandler({})) if is_loopback else urllib.request.build_opener()
            with opener.open(req, timeout=20) as resp:
                data = resp.read(10 * 1024 * 1024 + 1)
                if len(data) > 10 * 1024 * 1024:
                    raise ValueError("tts_audio_too_large")
                ctype = (resp.headers.get("Content-Type") or "audio/mpeg").split(";")[0].strip()
                return data, ctype

        # Local GPT-SoVITS (/tts)
        base_url = str(body.get("base_url") or vcfg.get("tts_base_url") or "http://127.0.0.1:9880").strip()
        url, is_loopback = validate_voice_endpoint(base_url, "/tts")
        api_key = voice_api_key(body, env_vals, url, "/tts", saved_base, "TTS_API_KEY")
        ref_audio = str(body.get("ref_audio") or vcfg.get("tts_ref_audio") or "").strip()
        prompt_text = str(body.get("prompt_text") or vcfg.get("tts_prompt_text") or "").strip()
        prompt_lang = str(body.get("prompt_lang") or vcfg.get("tts_prompt_lang") or "zh").strip()
        speed = max(0.6, min(1.6, float(body.get("speed", vcfg.get("tts_speed", 1.0)))))
        req_obj: dict[str, Any] = {
            "text": text,
            "text_lang": prompt_lang if prompt_lang in ALLOWED_PROMPT_LANGS else "zh",
            "ref_audio_path": ref_audio,
            "prompt_text": prompt_text,
            "prompt_lang": prompt_lang if prompt_lang in ALLOWED_PROMPT_LANGS else "zh",
            "speed_factor": speed,
            "media_type": "wav",
            "streaming_mode": False,
        }
        req = urllib.request.Request(url, data=json.dumps(req_obj, ensure_ascii=False).encode("utf-8"), method="POST")
        req.add_header("Content-Type", "application/json")
        if api_key:
            req.add_unredirected_header("Authorization", f"Bearer {api_key}")
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({})) if is_loopback else urllib.request.build_opener()
        with opener.open(req, timeout=25) as resp:
            data = resp.read(10 * 1024 * 1024 + 1)
            if len(data) > 10 * 1024 * 1024:
                raise ValueError("tts_audio_too_large")
            ctype = (resp.headers.get("Content-Type") or "audio/wav").split(";")[0].strip()
            return data, ctype

    def transcribe_stt(self, body: dict[str, Any]) -> dict[str, Any]:
        vcfg = self.read_voice_config()
        base_url = str(body.get("base_url") or vcfg.get("stt_base_url") or "").strip()
        if not base_url:
            raise ValueError("missing_stt_base_url")
        url, is_loopback = validate_voice_endpoint(base_url, "/audio/transcriptions")
        env_vals = parse_env_file(self.env_path())
        api_key = voice_api_key(body, env_vals, url, "/audio/transcriptions",
                                str(vcfg.get("stt_base_url") or "").strip(), "STT_API_KEY")
        if not api_key and not is_loopback:
            raise ValueError("missing_stt_api_key")

        b64 = str(body.get("audio_base64") or "").strip()
        if not b64:
            raise ValueError("empty_audio")
        audio_bytes = base64.b64decode(b64, validate=True)
        if not audio_bytes or len(audio_bytes) > 8 * 1024 * 1024:
            raise ValueError("audio_size_invalid")

        mime = str(body.get("mime_type") or "audio/webm").split(";")[0].strip().lower()
        ext = "wav" if "wav" in mime else ("mp3" if "mpeg" in mime or "mp3" in mime else ("ogg" if "ogg" in mime else "webm"))
        model = str(body.get("model") or vcfg.get("stt_model") or "whisper-1").strip()
        lang_raw = str(body.get("lang") or vcfg.get("stt_lang") or "zh-CN").strip()
        lang_iso = lang_raw.split("-")[0].lower() or "zh"

        boundary = "----GameSidekickBoundary" + uuid.uuid4().hex
        parts: list[bytes] = []

        def add_field(name: str, val: str) -> None:
            parts.append(f"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\n\r\n{val}\r\n".encode("utf-8"))

        add_field("model", model)
        add_field("language", lang_iso)
        parts.append(
            f"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"speech.{ext}\"\r\nContent-Type: {mime}\r\n\r\n".encode("utf-8")
            + audio_bytes
            + b"\r\n"
        )
        parts.append(f"--{boundary}--\r\n".encode("utf-8"))
        payload = b"".join(parts)

        req = urllib.request.Request(url, data=payload, method="POST")
        req.add_header("Content-Type", f"multipart/form-data; boundary={boundary}")
        if api_key:
            req.add_unredirected_header("Authorization", f"Bearer {api_key}")
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({})) if is_loopback else urllib.request.build_opener()
        with opener.open(req, timeout=25) as resp:
            raw = resp.read(1024 * 1024).decode("utf-8", errors="replace")
            try:
                parsed = json.loads(raw)
                text = str(parsed.get("text") or "").strip() if isinstance(parsed, dict) else raw.strip()
            except json.JSONDecodeError:
                text = raw.strip()
            return {"ok": True, "text": text}

    def dispatch_voice_command(self, body: dict[str, Any]) -> dict[str, Any]:
        vcfg = self.read_voice_config()
        text = str(body.get("text") or "").strip()
        mode = str(body.get("mode") or vcfg.get("voice_command_mode") or "smart")
        peer_id = body.get("peer_id")
        peer_name = body.get("peer_name")
        game_id = self.resolve_game_id(str(body.get("game") or ""))

        # When multi-peer and caller did not explicitly target a peer (e.g. global F9 hotkey),
        # match an online helper's name at the start of the utterance ("小麦，开启钓鱼" / "让阿渔暂停").
        if not peer_id and not peer_name and text:
            try:
                obs = self._bridge_client(game_id).observe()
            except NETWORK_ERRORS as exc:
                LOG.warning("Cannot observe voice command target: %s", exc)
                obs = {}
            peers = ((obs.get("live_state") or {}).get("peers") or []) if isinstance(obs, dict) else []
            names = [str(p.get("name") or "").strip() for p in peers if isinstance(p, dict) and p.get("name")]
            matched_name, stripped = extract_target_peer_name(text, names, game_id)
            if matched_name:
                peer_name = matched_name
                text = stripped

        intent = parse_voice_intent(text, mode, game_id)
        if peer_name:
            intent["target_peer"] = peer_name
            intent["summary"] = f"{intent['summary']}（{peer_name}）"
        if intent["kind"] == "control":
            ctrl_body: dict[str, Any] = {"command_id": uuid.uuid4().hex, "game": game_id, "op": intent["op"]}
            for k in ("gold_limit", "key", "enabled"):
                if k in intent:
                    ctrl_body[k] = intent[k]
            if peer_id:
                ctrl_body["peer_id"] = peer_id
            if peer_name:
                ctrl_body["peer_name"] = peer_name
            receipt = self.live_control(ctrl_body)
        else:
            chat_body: dict[str, Any] = {"command_id": uuid.uuid4().hex, "game": game_id, "text": intent["text"], "mode": intent["mode"]}
            if peer_id:
                chat_body["peer_id"] = peer_id
            if peer_name:
                chat_body["peer_name"] = peer_name
            receipt = self.live_chat(chat_body)
        return {"ok": True, "intent": intent, "receipt": receipt}

    def ai_integration_info(self, game: str = "") -> dict[str, Any]:
        mcp_script = (REPO_ROOT / "sdk" / "mcp" / "server.py").resolve()
        conn_path = self.connection_files[self.resolve_game_id(game)]
        return {
            "python_executable": sys.executable,
            "mcp_server_path": str(mcp_script),
            "connection_file": str(conn_path),
            "connection_file_exists": conn_path.is_file(),
            "mcp_config": {
                "mcpServers": {
                    "game-sidekick": {
                        "command": sys.executable,
                        "args": [str(mcp_script)],
                        "env": {"SIDEKICK_CONNECTION": str(conn_path)},
                    }
                }
            },
        }


def make_handler(state: WebUIState, port: int):
    html_path = WEBUI_DIR / "index.html"

    class Handler(LocalHandler):
        def _mount_hub(self, path: str, **kwargs) -> bool:
            return any(mount_routes(self, bridge, state.connection_files[game_id], path, **kwargs)
                       for game_id, bridge in state.push_bridges.items())

        def _dispatch(self, action) -> None:
            try:
                action()
            except (BrokenPipeError, ConnectionResetError) as exc:
                LOG.debug("Client disconnected: %s", exc)
            except ConfigFileError as exc:
                LOG.error("%s", exc)
                self._send_json(500, {"error": str(exc)})
            except Exception:
                LOG.exception("Unhandled WebUI request error: %s %s", self.command, self.path.partition("?")[0])
                self._send_json(500, {"error": "internal_error"})

        def do_GET(self) -> None:
            self._dispatch(self._get)

        def do_POST(self) -> None:
            self._dispatch(self._post)

        def _send_file(self, path: Path, content_type: str) -> None:
            raw = path.read_bytes()
            self.send_response(200)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)

        def _get(self) -> None:
            if not self._check_host():
                self._send_json(403, {"error": "invalid_host"})
                return
            parsed = urllib.parse.urlparse(self.path)
            path = parsed.path
            qs = urllib.parse.parse_qs(parsed.query)
            if path in ("/", "/index.html"):
                self._send_file(html_path, "text/html; charset=utf-8")
                return
            if path.startswith("/static/"):
                root = (WEBUI_DIR / "static").resolve()
                name = urllib.parse.unquote(path.removeprefix("/static/"))
                if "\\" in name or "\x00" in name or ".." in name.split("/"):
                    self._send_json(404, {"error": "not_found"})
                    return
                asset = (root / name).resolve()
                mime = {".css": "text/css", ".js": "text/javascript"}.get(asset.suffix)
                if not asset.is_relative_to(root) or not mime or not asset.is_file():
                    self._send_json(404, {"error": "not_found"})
                else:
                    self._send_file(asset, mime + "; charset=utf-8")
                return
            game = qs.get("game", [""])[0]
            try:
                if path == "/api/games":
                    self._send_json(200, {"games": [p.metadata() for p in GAMES.values()]})
                elif path == "/api/settings":
                    self._send_json(200, state.get_settings_payload(get_profile(game) if game else None))
                elif path == "/api/voice":
                    self._send_json(200, state.get_voice_payload())
                elif path == "/api/voice/daemon":
                    self._send_json(200, state.voice_daemon.status())
                elif path == "/api/memories":
                    q = (qs.get("q") or [""])[0]
                    self._send_json(200, state.list_local_memories(q, game))
                elif path == "/api/live":
                    after = int((qs.get("after") or ["0"])[0])
                    self._send_json(200, state.live_snapshot(after, game=game))
                elif self._mount_hub(path, query=qs):
                    return
                elif path in ("/api/integration", "/api/ai-integration"):
                    self._send_json(200, state.ai_integration_info((qs.get("game") or [""])[0]))
                else:
                    self._send_json(404, {"error": "not_found"})
            except (ValueError, UnicodeError) as exc:
                self._send_json(400, {"error": str(exc)})

        def _post(self) -> None:
            if not self._check_host():
                self._send_json(403, {"error": "invalid_host"})
                return
            if not self._check_origin():
                self._send_json(403, {"error": "cross_origin_rejected"})
                return
            path = urllib.parse.urlparse(self.path).path
            try:
                body = self._read_json(12 * 1024 * 1024 if path == "/api/voice/stt" else 65536)
                if path == "/api/settings":
                    self._send_json(200, state.save_settings(body))
                elif path == "/api/settings/select-dir":
                    directory = body.get("dir")
                    if not isinstance(directory, str) or not directory.strip():
                        raise ValueError("config_dir_required")
                    profile = get_profile(body["game"]) if body.get("game") else state.settings_profile
                    state.select_config_dir(directory.strip(), profile)
                    self._send_json(200, state.get_settings_payload(profile))
                elif path == "/api/voice":
                    self._send_json(200, state.save_voice_settings(body))
                elif path == "/api/voice/tts":
                    audio_bytes, ctype = state.synthesize_tts(body)
                    self.send_response(200)
                    self.send_header("Content-Type", ctype)
                    self.send_header("Content-Length", str(len(audio_bytes)))
                    self.send_header("Cache-Control", "no-store")
                    self.end_headers()
                    self.wfile.write(audio_bytes)
                elif path == "/api/voice/stt":
                    self._send_json(200, state.transcribe_stt(body))
                elif path == "/api/voice/dispatch":
                    self._send_json(200, state.dispatch_voice_command(body))
                elif path == "/api/voice/daemon/stop-tts":
                    state.voice_daemon.stop_speaking()
                    self._send_json(200, {"ok": True, "daemon": state.voice_daemon.status()})
                elif path == "/api/voice/daemon/speak":
                    txt = str(body.get("text") or "").strip()
                    d = state.voice_daemon
                    if not txt:
                        ok_speak = False
                    elif d.status().get("running"):
                        ok_speak = bool(d.enqueue_tts(txt))
                    else:
                        ok_speak = bool(d.speak_text_once(txt))
                    self._send_json(200, {"ok": ok_speak, "daemon": d.status()})
                elif path == "/api/test-model":
                    result = state.test_model(body)
                    status = 400 if result.get("error") == "api_key_required_for_different_base_url" else 200
                    self._send_json(status, result)
                elif path == "/api/test-memory":
                    self._send_json(200, state.test_memory_provider(str(body.get("endpoint") or "")))
                elif path == "/api/memories/delete":
                    self._send_json(200, state.delete_local_memory(str(body.get("file") or ""), int(body.get("index", -1)), body.get("game", "")))
                elif path in ("/api/live/control", "/api/control"):
                    self._send_json(200, state.live_control(body))
                elif path == "/api/live/summon":
                    self._send_json(200, state.summon_partner(body))
                elif path == "/api/live/auto-summon":
                    self._send_json(200, state.set_auto_summon(body))
                elif path in ("/api/live/chat", "/api/chat"):
                    self._send_json(200, state.live_chat(body))
                elif self._mount_hub(path, body=body):
                    return
                else:
                    self._send_json(404, {"error": "not_found"})
            except (ValueError, urllib.error.HTTPError) as e:
                self._send_json(400, {"error": str(e)})

    return Handler


def create_server(
    port: int | None = None,
    together_dir: Path | None = None,
    connection_file: Path | None = None,
    start_voice_daemon: bool = False,
    game: str = "auto",
) -> tuple[ThreadingHTTPServer, WebUIState]:
    state = WebUIState(together_dir=together_dir, connection_file=connection_file, game=game)
    if port is None:
        port = 6199
        if state.settings_profile.discover_port:
            connection = state.connection_files[state.settings_profile.id]
            try:
                installed = read_json_object(connection)
                port = urllib.parse.urlsplit(installed.get("url") or "").port or port
            except FileNotFoundError:
                pass
            except (ConfigFileError, ValueError, TypeError) as exc:
                LOG.error("Cannot read installed port from %s: %s", connection, exc)
    srv = ThreadingHTTPServer(("127.0.0.1", port), make_handler(state, port))
    if start_voice_daemon:
        state.voice_daemon.start()
    return srv, state


def main() -> None:
    parser = argparse.ArgumentParser(description="Game Sidekick Local Web Configuration & Always-On Voice Hub")
    parser.add_argument("--game", choices=("auto", *GAMES),
                        default="dont-starve-together" if (REPO_ROOT / "mods/game-sidekick-dst/modinfo.lua").is_file() else "auto")
    parser.add_argument("--port", type=int, help="Override the installer's local port (default 6199)")
    parser.add_argument("--mods-dir", default="", help="Path to Mods/Together or Stardew Valley folder")
    parser.add_argument("--connection-file", type=Path, help="Override the bridge connection file")
    parser.add_argument("--open", action="store_true", help="Open WebUI in default browser")
    parser.add_argument("--voice-only", action="store_true", help="Run always-on background voice/TTS companion without opening a browser")
    parser.add_argument("--no-voice-daemon", action="store_true", help="Disable always-on background voice daemon")
    args = parser.parse_args()
    srv, state = create_server(
        args.port,
        Path(args.mods_dir) if args.mods_dir else None,
        connection_file=args.connection_file,
        start_voice_daemon=not args.no_voice_daemon,
        game=args.game,
    )
    actual_port = srv.server_address[1]
    url = f"http://127.0.0.1:{actual_port}/"
    vcfg = state.read_voice_config()
    print(f"Game Sidekick Console running at {url}")
    print(f"Config target directory: {state.together_dir}")
    if not args.no_voice_daemon:
        hk = vcfg.get("voice_global_hotkey", "F9")
        print(f"Always-On Voice Daemon: ACTIVE (TTS auto-speak={vcfg.get('tts_auto_speak', True)}, Global Hotkey={hk})")
        print("Tip: You can close the browser tab anytime — TTS & global hotkey voice commands keep running in this window!")
    if args.open and not args.voice_only:
        try:
            webbrowser.open(url)
        except (OSError, webbrowser.Error) as exc:
            LOG.warning("Cannot open browser: %s", exc)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        state.voice_daemon.stop()
        srv.server_close()
        for bridge in state.push_bridges.values():
            bridge.close()


if __name__ == "__main__":
    main()
