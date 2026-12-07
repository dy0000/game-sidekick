"""Zero-dependency Python SDK & CLI for Game Sidekick (CoopBridge/v1).

Auto-discovers the local game bridge connection written by install.bat/install.ps1
at ~/.game-sidekick/<game>.json (Minecraft: minecraft-sidekick.json; or via SIDEKICK_CONNECTION env var), so AI agents
and scripts can observe and coordinate any supported game in 3 lines of code.

Example:
    from game_sidekick import SidekickClient
    client = SidekickClient.auto_discover()
    print(client.observe())
    client.advise("今天先浇完水，再去森林钓鱼")
"""
from __future__ import annotations

import argparse
import json
import os
import urllib.parse
import urllib.request
import uuid
from pathlib import Path
from typing import Any

__version__ = "0.1.0"
# Minecraft avoids minecraft.json, which Mindcraft/MindServer integrations use on the same machine.
CONNECTION_FILES = {"minecraft": "minecraft-sidekick.json"}


class SidekickClient:
    def __init__(self, url: str, token: str, timeout: float = 6.5):
        parsed = urllib.parse.urlparse(url)
        if parsed.scheme != "http" or parsed.hostname not in ("127.0.0.1", "localhost"):
            raise ValueError(f"Refusing non-loopback CoopBridge endpoint: {url}")
        if not token:
            raise ValueError("Bearer token is required")
        base_path = parsed.path.rstrip("/")
        self.base_url = f"{parsed.scheme}://{parsed.netloc}{base_path}".rstrip("/")
        self.token = token
        self.timeout = timeout
        self._opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        self._session_id: str | None = None

    @classmethod
    def from_file(cls, path: str | Path, timeout: float = 6.5) -> "SidekickClient":
        data = json.loads(Path(path).read_text(encoding="utf-8-sig"))
        return cls(str(data["url"]), str(data["token"]), timeout=timeout)

    @classmethod
    def connection_path(cls, game: str = "stardew-valley") -> Path:
        env_path = os.environ.get("SIDEKICK_CONNECTION")
        if env_path:
            return Path(env_path).expanduser().resolve()
        registered = Path.home() / ".game-sidekick" / CONNECTION_FILES.get(game, f"{game}.json")
        local = Path.cwd() / ".local.json"
        return local if not registered.is_file() and local.is_file() else registered

    @classmethod
    def auto_discover(cls, game: str = "stardew-valley", timeout: float = 6.5) -> "SidekickClient":
        path = cls.connection_path(game)
        if not path.is_file():
            raise FileNotFoundError(f"No Game Sidekick connection file found at {path}. Run install.bat, launch the project game, or set SIDEKICK_CONNECTION.")
        return cls.from_file(path, timeout=timeout)

    def _request(self, method: str, path: str, body: dict[str, Any] | None = None, *, timeout: float | None = None) -> dict[str, Any]:
        raw = json.dumps(body, ensure_ascii=False).encode("utf-8") if body is not None else None
        req = urllib.request.Request(self.base_url + path, data=raw, method=method)
        req.add_header("Authorization", f"Bearer {self.token}")
        if raw is not None:
            req.add_header("Content-Type", "application/json; charset=utf-8")
        with self._opener.open(req, timeout=self.timeout if timeout is None else timeout) as resp:
            return json.loads(resp.read().decode("utf-8"))

    def capabilities(self) -> dict[str, Any]:
        return self._request("GET", "/coop/v1/capabilities")

    def observe(self) -> dict[str, Any]:
        obs = self._request("GET", "/coop/v1/observe")
        if obs.get("session_id"):
            self._session_id = str(obs["session_id"])
        return obs

    def tools(self) -> dict[str, Any]:
        return self._request("GET", "/coop/v1/tools")

    def events(self, after: int = 0, limit: int = 50) -> dict[str, Any]:
        return self._request("GET", f"/coop/v1/events?after={max(0, int(after))}&limit={max(1, min(int(limit), 200))}")

    def receipt(self, command_id: str) -> dict[str, Any]:
        return self._request("GET", "/coop/v1/receipts/" + urllib.parse.quote(command_id, safe=""))

    def _ensure_session(self) -> str:
        if not self._session_id:
            self.observe()
        if not self._session_id:
            raise RuntimeError("Game bridge did not return a session_id")
        return self._session_id

    def control(
        self,
        op: str,
        *,
        peer_id: str | None = None,
        peer_name: str | None = None,
        text: str | None = None,
        key: str | None = None,
        enabled: bool | None = None,
        gold_limit: int | None = None,
        command_id: str | None = None,
    ) -> dict[str, Any]:
        payload: dict[str, Any] = {
            "session_id": self._ensure_session(),
            "command_id": command_id or f"sdk-{uuid.uuid4().hex[:12]}",
            "op": op,
        }
        if peer_id is not None:
            payload["peer_id"] = peer_id
        if peer_name is not None:
            payload["peer_name"] = peer_name
        if text is not None:
            payload["text"] = text
        if key is not None:
            payload["key"] = key
        if enabled is not None:
            payload["enabled"] = enabled
        if gold_limit is not None:
            payload["gold_limit"] = gold_limit
        return self._request("POST", "/coop/v1/control", payload)

    def pause(self, **kw: Any) -> dict[str, Any]:
        return self.control("pause", **kw)

    def resume(self, **kw: Any) -> dict[str, Any]:
        return self.control("resume", **kw)

    def set_goal(self, text: str, **kw: Any) -> dict[str, Any]:
        return self.control("set_goal", text=text, **kw)

    def advise(self, text: str, **kw: Any) -> dict[str, Any]:
        return self.control("advise", text=text, **kw)

    def set_perm(self, key: str, enabled: bool, gold_limit: int | None = None, **kw: Any) -> dict[str, Any]:
        return self.control("set_perms", key=key, enabled=enabled, gold_limit=gold_limit, **kw)

    def set_budget(self, gold_limit: int, **kw: Any) -> dict[str, Any]:
        return self.control("set_budget", gold_limit=gold_limit, **kw)

    def chat(
        self,
        text: str,
        mode: str = "chat",
        *,
        peer_id: str | None = None,
        peer_name: str | None = None,
        command_id: str | None = None,
    ) -> dict[str, Any]:
        payload: dict[str, Any] = {
            "session_id": self._ensure_session(),
            "command_id": command_id or f"chat-{uuid.uuid4().hex[:12]}",
            "mode": mode,
            "text": text,
        }
        if peer_id is not None:
            payload["peer_id"] = peer_id
        if peer_name is not None:
            payload["peer_name"] = peer_name
        return self._request("POST", "/coop/v1/chat", payload)

    def remember(self, text: str, **kw: Any) -> dict[str, Any]:
        return self.chat(text, mode="remember", **kw)

    def forget(self, keyword: str, **kw: Any) -> dict[str, Any]:
        return self.chat(keyword, mode="forget", **kw)


def _cli() -> int:
    parser = argparse.ArgumentParser(description="Read and control a local CoopBridge adapter")
    parser.add_argument("--game", choices=("stardew-valley", "dont-starve-together", "minecraft"),
                        default="stardew-valley")
    parser.add_argument("command", nargs="?", choices=("capabilities", "observe", "tools", "events", "pause",
                                                        "resume", "goal", "advise", "chat", "remember", "forget"))
    parser.add_argument("text", nargs="*")
    args = parser.parse_intermixed_args()
    if not args.command:
        parser.print_help()
        return 0
    client = SidekickClient.auto_discover(game=args.game)
    cmd = args.command
    rest = " ".join(args.text).strip()
    if cmd == "capabilities":
        out = client.capabilities()
    elif cmd == "observe":
        out = client.observe()
    elif cmd == "tools":
        out = client.tools()
    elif cmd == "events":
        out = client.events(after=int(args.text[0]) if args.text else 0)
    elif cmd == "pause":
        out = client.pause()
    elif cmd == "resume":
        out = client.resume()
    elif cmd == "goal":
        out = client.set_goal(rest)
    elif cmd == "advise":
        out = client.advise(rest)
    elif cmd == "chat":
        out = client.chat(rest, mode="chat")
    elif cmd == "remember":
        out = client.remember(rest)
    elif cmd == "forget":
        out = client.forget(rest)
    print(json.dumps(out, ensure_ascii=False, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(_cli())
