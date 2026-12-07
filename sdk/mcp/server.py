"""Zero-dependency MCP (Model Context Protocol) stdio server for Game Sidekick (CoopBridge/v1).

Drop into Claude Desktop, Cursor, Windsurf, AstrBot, or any MCP-compatible AI host
with zero `pip install` dependencies. Auto-discovers ~/.game-sidekick/stardew-valley.json
(or selects another game via SIDEKICK_GAME, or a file via SIDEKICK_CONNECTION).
"""
from __future__ import annotations

import json
import os
import sys
from pathlib import Path
from typing import Any

# Allow running directly as `python sdk/mcp/server.py`
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "python"))
from game_sidekick import SidekickClient, __version__  # noqa: E402

SERVER_INFO = {"name": "game-sidekick", "version": __version__}
SCHEMA_PATH = Path(__file__).resolve().parents[2] / "protocol" / "coop-bridge-v1.schema.json"
CONTROL_OPS = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))["$defs"]["ControlRequest"]["properties"]["op"]["enum"]

TOOLS: list[dict[str, Any]] = [
    {
        "name": "sidekick_capabilities",
        "description": "Check Game Sidekick connection, protocol version, current multiplayer role (coop_host / coop_partner), and supported control operations.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "sidekick_observe",
        "description": "Read the real native game state: in-game clock, host position, online AI sidekicks (location, stamina, HP, free bag slots, active job, permissions, verified daily ledger), and farm stats. Always call this before claiming any game progress.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "sidekick_tools",
        "description": "List the currently authorized capabilities and tools for connected AI sidekicks.",
        "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
    },
    {
        "name": "sidekick_events",
        "description": "Incrementally pull verified co-op events (milestone summaries, highlights, alerts, peer chat replies, model usage) after a cursor.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "after": {"type": "integer", "minimum": 0, "default": 0},
                "limit": {"type": "integer", "minimum": 1, "maximum": 200, "default": 50},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "sidekick_advise",
        "description": "Send a high-priority natural-language work suggestion to an online AI sidekick (e.g. '先浇水再去海边钓鱼').",
        "inputSchema": {
            "type": "object",
            "required": ["text"],
            "properties": {
                "text": {"type": "string", "minLength": 1, "maxLength": 400},
                "peer_name": {"type": "string"},
                "command_id": {"type": "string"},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "sidekick_chat",
        "description": "Talk to the AI sidekick in-game, save a preference/promise (mode='remember'), or delete memories by keyword (mode='forget').",
        "inputSchema": {
            "type": "object",
            "required": ["text"],
            "properties": {
                "text": {"type": "string", "minLength": 1, "maxLength": 400},
                "mode": {"type": "string", "enum": ["chat", "advice", "remember", "forget"], "default": "chat"},
                "peer_name": {"type": "string"},
                "command_id": {"type": "string"},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "sidekick_control",
        "description": "Send an idempotent control command. Use sidekick_capabilities to see which operations the adapter implements.",
        "inputSchema": {
            "type": "object",
            "required": ["op"],
            "properties": {
                "op": {"type": "string", "enum": CONTROL_OPS},
                "peer_name": {"type": "string"},
                "text": {"type": "string"},
                "key": {"type": "string", "description": "Permission key for set_perms (e.g. harvest, mining, fishing, spending, festival, planting, clear_light)."},
                "enabled": {"type": "boolean"},
                "gold_limit": {"type": "integer", "minimum": 0, "maximum": 50000},
                "command_id": {"type": "string"},
            },
            "additionalProperties": False,
        },
    },
    {
        "name": "sidekick_receipt",
        "description": "Query the idempotent execution receipt for a previously submitted command_id before retrying after a timeout.",
        "inputSchema": {
            "type": "object",
            "required": ["command_id"],
            "properties": {"command_id": {"type": "string", "minLength": 1}},
            "additionalProperties": False,
        },
    },
]


def get_client() -> SidekickClient:
    game = os.environ.get("SIDEKICK_GAME", "stardew-valley")
    return SidekickClient.auto_discover(game=game)


def call_tool(name: str, args: dict[str, Any]) -> dict[str, Any]:
    client = get_client()
    if name == "sidekick_capabilities":
        return client.capabilities()
    if name == "sidekick_observe":
        return client.observe()
    if name == "sidekick_tools":
        return client.tools()
    if name == "sidekick_events":
        return client.events(after=int(args.get("after", 0)), limit=int(args.get("limit", 50)))
    if name == "sidekick_advise":
        return client.advise(str(args["text"]), peer_name=args.get("peer_name"), command_id=args.get("command_id"))
    if name == "sidekick_chat":
        return client.chat(
            str(args["text"]),
            mode=str(args.get("mode", "chat")),
            peer_name=args.get("peer_name"),
            command_id=args.get("command_id"),
        )
    if name == "sidekick_control":
        return client.control(
            str(args["op"]),
            peer_name=args.get("peer_name"),
            text=args.get("text"),
            key=args.get("key"),
            enabled=args.get("enabled"),
            gold_limit=args.get("gold_limit"),
            command_id=args.get("command_id"),
        )
    if name == "sidekick_receipt":
        return client.receipt(str(args["command_id"]))
    raise ValueError(f"Unknown tool: {name}")


def handle_rpc(msg: dict[str, Any]) -> dict[str, Any] | None:
    method = msg.get("method")
    req_id = msg.get("id")
    if method == "notifications/initialized":
        return None
    if method == "initialize":
        proto = (msg.get("params") or {}).get("protocolVersion") or "2024-11-05"
        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "result": {
                "protocolVersion": proto,
                "capabilities": {"tools": {}},
                "serverInfo": SERVER_INFO,
            },
        }
    if method == "ping":
        return {"jsonrpc": "2.0", "id": req_id, "result": {}}
    if method == "tools/list":
        return {"jsonrpc": "2.0", "id": req_id, "result": {"tools": TOOLS}}
    if method == "tools/call":
        params = msg.get("params") or {}
        name = str(params.get("name", ""))
        args = params.get("arguments") or {}
        try:
            result = call_tool(name, args)
            return {
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "content": [{"type": "text", "text": json.dumps(result, ensure_ascii=False, indent=2)}],
                    "isError": False,
                },
            }
        except Exception as e:
            return {
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "content": [{"type": "text", "text": json.dumps({"error": str(e)}, ensure_ascii=False)}],
                    "isError": True,
                },
            }
    if req_id is None:
        return None
    return {"jsonrpc": "2.0", "id": req_id, "error": {"code": -32601, "message": f"Method not found: {method}"}}


def main() -> None:
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line)
        except json.JSONDecodeError:
            resp = {"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": "Parse error"}}
        else:
            if not isinstance(msg, dict):
                print(json.dumps({"jsonrpc": "2.0", "id": None,
                                  "error": {"code": -32600, "message": "Invalid Request"}}), flush=True)
                continue
            resp = handle_rpc(msg)
        if resp is not None:
            sys.stdout.write(json.dumps(resp, ensure_ascii=False) + "\n")
            sys.stdout.flush()


if __name__ == "__main__":
    sys.stdin.reconfigure(encoding="utf-8")
    sys.stdout.reconfigure(encoding="utf-8")
    main()
