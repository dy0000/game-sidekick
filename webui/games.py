"""Game profiles for settings, connection discovery and the live console."""
from __future__ import annotations

import json
import logging
import os
import shutil
from dataclasses import dataclass
from pathlib import Path
from types import ModuleType
from typing import Any, Callable

from hub.games import dont_starve_together as dst
from hub.http_server import ConfigFileError, read_json_object
from sdk.python.game_sidekick import CONNECTION_FILES, SidekickClient

LOG = logging.getLogger("webui.server")
REPO_ROOT = Path(__file__).resolve().parents[1]


def _default_stardew_dirs() -> list[Path]:
    dirs: list[Path] = []
    if os.name == "nt":
        try:
            import winreg  # type: ignore

            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r"Software\Valve\Steam") as k:
                steam_path, _ = winreg.QueryValueEx(k, "SteamPath")
                if steam_path:
                    dirs.append(Path(steam_path) / "steamapps" / "common" / "Stardew Valley")
        except FileNotFoundError:
            pass
        except OSError as exc:
            LOG.warning("Cannot read Steam registry path: %s", exc)
        dirs.extend([
            Path(r"C:\Program Files (x86)\Steam\steamapps\common\Stardew Valley"),
            Path(r"C:\Program Files\Steam\steamapps\common\Stardew Valley"),
            Path(r"D:\SteamLibrary\steamapps\common\Stardew Valley"),
            Path(r"E:\SteamLibrary\steamapps\common\Stardew Valley"),
            Path(r"D:\Games\Stardew Valley"),
            Path(r"C:\GOG Games\Stardew Valley"),
        ])
    else:
        home = Path.home()
        dirs.extend([
            home / "Library" / "Application Support" / "Steam" / "steamapps" / "common" / "Stardew Valley" / "Contents" / "MacOS",
            home / ".local" / "share" / "Steam" / "steamapps" / "common" / "Stardew Valley",
            home / ".steam" / "steam" / "steamapps" / "common" / "Stardew Valley",
            home / ".var" / "app" / "com.valvesoftware.Steam" / ".local" / "share" / "Steam" / "steamapps" / "common" / "Stardew Valley",
            home / "GOG Games" / "Stardew Valley" / "game",
            Path("/Applications/Stardew Valley.app/Contents/MacOS"),
        ])
    return dirs


def resolve_together_dir(explicit: str | Path | None = None, connection_file: Path | None = None) -> Path:
    if explicit:
        p = Path(str(explicit).strip().strip('"'))
        if p.name.lower() == "together":
            return p
        if (p / "Mods" / "Together").exists() or (p / "Stardew Valley.dll").is_file():
            return p / "Mods" / "Together"
        return p
    env_dir = os.environ.get("SIDEKICK_TOGETHER_DIR")
    if env_dir:
        return resolve_together_dir(env_dir)
    if connection_file and connection_file.is_file():
        try:
            data = read_json_object(connection_file)
            together_dir = data.get("together_dir")
            if together_dir and Path(together_dir).is_dir():
                return Path(together_dir)
            gdir = data.get("game_dir")
            if gdir and Path(gdir).is_dir():
                cand = Path(gdir) / "Mods" / "Together"
                if cand.is_dir():
                    return cand
        except (FileNotFoundError, ConfigFileError) as exc:
            LOG.warning("Cannot discover Stardew install: %s", exc)
    # Real Steam / GOG installs take precedence over extracted release staging folder
    for base in _default_stardew_dirs():
        cand = base / "Mods" / "Together"
        if cand.is_dir():
            return cand
    # Release package layout fallback: <release>/webui/server.py alongside <release>/Mods/Together
    sibling = REPO_ROOT / "Mods" / "Together"
    if sibling.is_dir():
        return sibling
    return Path.home() / ".game-sidekick" / "Together"


VOICE_PERM_KEYWORDS: list[tuple[str, str, tuple[str, ...]]] = [
    ("fishing", "钓鱼", ("钓鱼", "去钓", "摸鱼")),
    ("mining", "下矿战斗", ("下矿", "挖矿", "矿洞")),
    ("harvest", "收获作物", ("收获", "收菜", "摘菜")),
    ("planting", "翻土播种", ("播种", "种菜", "种地", "翻土")),
    ("spending", "预算采购", ("采购", "买种子", "花钱")),
    ("shipping", "出货箱", ("出货", "出货箱", "卖东西")),
    ("animal", "动物照料", ("动物", "喂鸡", "喂牛", "小动物")),
    ("greenhouse", "温室照料", ("温室",)),
    ("storage", "共享箱存取", ("共享箱", "存箱", "箱子")),
    ("clear_light", "轻度清障", ("清障", "除草", "清理杂草")),
    ("festival", "节日协同", ("节日",)),
    ("machine_load", "机器投料", ("投料", "机器")),
]


def _dst_dir(explicit: str | Path | None, connection: Path) -> Path:
    return Path(explicit or connection.with_suffix("")).expanduser().resolve()


def _migrate_dst_memory(directory: Path) -> None:
    old_books = directory.parent / "Together" / "data" / "memory"
    new_books = directory / "data" / "memory"
    if old_books.is_dir() and not new_books.exists():
        for book in old_books.glob("dont-starve-together-*.json"):
            new_books.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(book, new_books / book.name)


def _mc_dir(explicit: str | Path | None, connection: Path) -> Path:
    if explicit is not None:
        return Path(explicit).expanduser().resolve()
    try:
        configured = read_json_object(connection).get("config_dir")
    except FileNotFoundError:
        configured = None
    except ConfigFileError as exc:
        LOG.warning("Cannot discover Minecraft config directory: %s", exc)
        configured = None
    return Path(configured if isinstance(configured, str) and configured else connection.with_suffix("")).expanduser().resolve()


@dataclass(frozen=True)
class MemoryFiles:
    relative_dir: str
    array_key: str = ""

    def paths(self, directory: Path) -> list[Path]:
        if self.array_key:
            path = directory / "memory.json"
            return [path] if path.is_file() else []
        return sorted(directory.glob("*.json"))

    def entries(self, document: Any) -> list:
        entries = document.get(self.array_key) if self.array_key and isinstance(document, dict) else document
        if not isinstance(entries, list):
            raise ValueError("expected a memory list")
        return entries

    def display_entry(self, entry: dict, index: int) -> dict:
        if self.array_key:
            return {"index": index, "day": entry.get("day", 0), "kind": entry.get("kind", ""),
                    "text": entry.get("content", ""), "entity": "",
                    "status": "done" if entry.get("resolved") else "active"}
        return {"index": index, "day": entry.get("Day", entry.get("day", 0)),
                "kind": entry.get("Kind", entry.get("kind", "")),
                "text": str(entry.get("Text") or entry.get("text") or ""),
                "entity": str(entry.get("Entity") or entry.get("entity") or ""),
                "status": entry.get("Status", entry.get("status"))}

    def list(self, root: Path, query: str) -> dict:
        directory = root / self.relative_dir
        query = query.strip().lower()
        files = []
        for path in self.paths(directory):
            try:
                entries = self.entries(json.loads(path.read_text(encoding="utf-8-sig")))
            except (OSError, ValueError) as exc:
                LOG.warning("Cannot load local memory %s: %s", path, exc)
                continue
            items = [self.display_entry(entry, i) for i, entry in enumerate(entries) if isinstance(entry, dict)]
            items = [item for item in items if not query or query in item["text"].lower() or query in item["entity"].lower()]
            files.append({"file": path.name, "count": len(items), "entries": items})
        return {"dir": str(directory), "files": files}

    def delete(self, root: Path, filename: str, index: int) -> dict:
        directory = root / self.relative_dir
        if not filename or Path(filename).name != filename or not filename.endswith(".json"):
            return {"ok": False, "error": "file_not_found"}
        path = directory / filename
        if (self.array_key and filename != "memory.json") or not path.is_file():
            return {"ok": False, "error": "file_not_found"}
        document = json.loads(path.read_text(encoding="utf-8-sig"))
        entries = self.entries(document)
        if index < 0 or index >= len(entries):
            return {"ok": False, "error": "invalid_index"}
        removed = entries.pop(index)
        tmp = path.with_suffix(".json.tmp")
        tmp.write_text(json.dumps(document, ensure_ascii=False), encoding="utf-8")
        tmp.replace(path)
        return {"ok": True, "removed": removed}


def specs(rows):
    return [{"key": key, "label": label, "tier": tier, "default": enabled}
            for key, label, tier, enabled in rows]


MC_PERMISSIONS = specs((
    ("gather", "采集木头与掉落物", 1, True), ("follow", "跟随与护送房主", 1, True),
    ("sleep", "天黑找床睡觉", 1, True), ("mine", "挖矿采石", 2, True),
    ("craft", "合成工具与物资", 2, True), ("store", "箱子存取整理", 2, True),
    ("combat", "协助战斗防怪", 3, False), ("build", "放置火把与设施", 3, False),
))
MC_VOICE_PERMS = (
    ("gather", "采集", ("采集", "砍树")), ("follow", "跟随", ("跟随",)), ("sleep", "睡觉", ("睡觉",)),
    ("mine", "挖矿", ("挖矿",)), ("craft", "合成", ("合成",)), ("store", "存箱", ("存箱",)),
    ("combat", "战斗", ("战斗", "打怪")), ("build", "建造", ("建造", "放置")),
)
STARDEW_QUICK_KEYS = ("harvest", "fishing", "mining", "clear_light", "planting", "spending",
                      "festival", "shipping", "machine_load", "animal", "greenhouse", "storage")
STARDEW_PERM_LABELS = {key: label for key, label, _ in VOICE_PERM_KEYWORDS}
STARDEW_ADVICE = (
    "先去", "去浇", "浇水", "去钓", "去挖", "去下矿", "去采", "去收", "摘菜",
    "存箱", "存进箱", "放箱子", "出货", "帮我", "帮忙", "喂动物", "喂鸡", "照料",
    "回家", "回屋", "睡觉", "买点", "种点", "播种", "优先", "去海边", "去森林", "去温室",
)


@dataclass(frozen=True)
class GameProfile:
    id: str
    name: str
    title: str
    connection_file: Callable[[], Path]
    config_dir: Callable[[str | Path | None, Path], Path]
    persona: str
    goal: str
    memory: MemoryFiles
    permissions: list[dict]
    ui: dict[str, Any]
    push: ModuleType | None = None
    voice_perms: tuple = ()
    advice_words: tuple = ()
    voice_passthrough: bool = False
    require_ready: bool = True
    discover_port: bool = False
    migrate_memory: Callable[[Path], None] | None = None

    def metadata(self) -> dict:
        return {"id": self.id, "name": self.name, "title": self.title, "persona": self.persona,
                "permission_specs": self.permissions, "ui": self.ui}


def _mc_connection() -> Path:
    return Path.home() / ".game-sidekick" / CONNECTION_FILES["minecraft"]


DEFAULT_GAME = "stardew-valley"
GAMES = {
    game.id: game for game in (
        GameProfile(
            DEFAULT_GAME, "星露谷物语", "星露谷农场现场", SidekickClient.connection_path, resolve_together_dir,
            "农场伙伴", "和房主分工照料农场，农活结束后按人格钓鱼或采集，并存入共享箱。", MemoryFiles("data/farmhand"),
            [{"key": key, "label": STARDEW_PERM_LABELS[key]} for key in STARDEW_QUICK_KEYS],
            {"stats": "farm", "energy_label": "体力", "budget": True, "auto_summon": True, "play_along": True,
             "offline_summary": "未检测到运行中的星露谷 · 进房自动召唤：{auto}（可随时切换）",
             "empty_summary": "进联机档会自动在后台召唤 AI 伙伴，也可以直接点下方按钮立刻手动召唤"},
            voice_perms=tuple(VOICE_PERM_KEYWORDS), advice_words=STARDEW_ADVICE, require_ready=False,
        ),
        GameProfile(
            dst.GAME_ID, "饥荒联机版 (DST)", "饥荒营地现场 (DST)", dst.connection_path, _dst_dir,
            dst.DEFAULT_PERSONA, dst.DEFAULT_GOAL, MemoryFiles("data/memory"), specs(dst.PERMISSION_SPECS),
            {"stats": "camp", "energy_label": "饱食", "auto_summon": True, "play_along": True, "dismiss": True,
             "quick_actions": ["今天去哪", "一起行动", "各自行动", "回营地", "做饭", "存箱", "去钓鱼",
                               "建火坑", "建箱子", "建烹饪锅", "建冰箱", "把物资给我", "查背包"],
             "peer_permissions": True, "camp_console": True,
             "console_title": "Game Sidekick · 饥荒 AI 伙伴", "brand_sub": "饥荒联机版 · 自主求生伙伴",
             "chat_placeholder": "例：帮我砍 6 个木头 / 开启战斗 / 自由活动",
             "chat_hint": "伙伴默认自主采集与照看营地；想让 TA 跟在身边，可在上方伙伴卡片里或在游戏里用 /ai 一起行动。",
             "voice_status": "伙伴默认自主采集与照看营地，可随时聊天或分配任务。",
             "summon_label": "进房自动召唤伙伴", "summon_sub": "进入地表世界后，自动召唤 AI 伙伴一起求生",
             "directory_label": "饥荒伙伴的独立配置目录", "live_tab": "我的伙伴", "live_tab_sub": "自主求生 · 营地对话",
             "live_page": ["我的伙伴", "进房后伙伴会自动采集和照看营地，可用 /ai 或在这里随时沟通分工。"],
             "placeholder_calls": 24, "placeholder_tokens": 40000,
             "persona_options": [["生存伙伴", "自主采集、照看火堆并和你分工过夜"], ["采集伙伴", "优先搜集草、树枝、木头和石头"],
                                 ["战斗伙伴", "开启战斗后主动帮忙清猎狗与怪物"], ["慢热朋友", "话不多，专注默默干活和照应你"]],
             "permission_title": "饥荒权限与快捷指令", "permission_sub": "针对当前选中的伙伴实时生效",
             "online_badge": "饥荒已连接", "offline_badge": "饥荒未连接",
             "offline_summary": "未检测到运行中的饥荒联机版世界 · 请在模组里启用「Game Sidekick · 饥荒 AI 好伙伴」并进入房主世界",
             "empty_summary": "进入饥荒房主世界会自动召唤 AI 伙伴到身边，也可以直接点下方按钮手动再摇一位",
             "running_text": "求生中", "host_location": "永恒领域", "offline_stats": "未连接饥荒",
             "peer_permissions_label": "饥荒伙伴快捷权限",
             "permission_labels": dict(zip(("gather", "chop", "mine", "fuel_fire", "store", "follow", "cook", "combat"),
                                           ("采集", "砍树", "挖矿", "添柴", "存箱", "跟随", "烹饪", "战斗")))},
            push=dst, voice_passthrough=True, discover_port=True, migrate_memory=_migrate_dst_memory,
        ),
        GameProfile(
            "minecraft", "我的世界 (Minecraft)", "Minecraft 联机现场", _mc_connection, _mc_dir,
            "冒险伙伴", "一起探索和收集物资。", MemoryFiles(".", "notes"), MC_PERMISSIONS,
            {"stats": "world", "energy_label": "饥饿", "dismiss": True, "peer_permissions": True,
             "dismiss_label": "让机器人离开", "console_title": "Game Sidekick · Minecraft",
             "brand_sub": "Minecraft · 联机伙伴", "chat_placeholder": "例：bag / 砍树 / 挖矿",
             "chat_hint": "没有房主时伙伴会自主砍树、挖矿和整理物资；在游戏里喊伙伴名字或用 !ai 也能下指令。",
             "directory_label": "Minecraft 适配器配置目录",
             "persona_options": [["冒险伙伴", "探索世界、采集物资"], ["采集伙伴", "分工采集与整理物资"]],
             "permission_title": "Minecraft 能力授权", "permission_sub": "针对当前选中的伙伴实时生效",
             "offline_summary": "未检测到运行中的 Minecraft 适配器 · 请先启动适配器并连接服务器",
             "empty_summary": "可以手动召唤配置中的 Minecraft 机器人"},
            voice_perms=MC_VOICE_PERMS,
        ),
    )
}


def get_profile(game_id: str) -> GameProfile:
    if not isinstance(game_id, str):
        raise ValueError("unknown_game")
    try:
        return GAMES[game_id]
    except KeyError:
        raise ValueError(f"unknown_game: {game_id}") from None
