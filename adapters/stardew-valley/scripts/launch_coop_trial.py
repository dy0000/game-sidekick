"""Prepare and optionally launch an isolated local Host + Farmhand co-op trial.

Uses a Together.dll built with -p:SidekickLab=true and prepares separate Mods directories under
`work/coop-trial/{host,guest}/Mods/Together`, writes explicit Host/Guest
configs (preserving .env credentials without committing them), and can launch
both SMAPI clients for LAN (127.0.0.1) verification.
"""
from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
TOGETHER_BIN = ROOT / "mod/Together/bin/Release/net6.0/Together.dll"
MANIFEST = ROOT / "mod/Together/manifest.json"
THIRD_PARTY = ROOT / "mod/Together/third-party"
DEFAULT_GAME = ROOT / "game"


def find_game_dir(override: str | None) -> Path:
    candidates = [
        Path(override) if override else None,
        Path(os.environ["STARDEW_GAME_PATH"]) if os.environ.get("STARDEW_GAME_PATH") else None,
        DEFAULT_GAME,
    ]
    for path in candidates:
        if path and (path / "StardewModdingAPI.dll").is_file():
            return path.resolve()
    raise SystemExit("未找到包含 StardewModdingAPI.dll 的游戏目录，请传入 --game 或设置 STARDEW_GAME_PATH。")


def stage_role(base: Path, role: str, persona: str, model: str, use_model: bool, trace: bool) -> Path:
    mods_dir = base / role / "Mods"
    mod_dir = mods_dir / "Together"
    mod_dir.mkdir(parents=True, exist_ok=True)
    for src, dst in [(TOGETHER_BIN, mod_dir / "Together.dll"), (MANIFEST, mod_dir / "manifest.json")]:
        if not src.is_file():
            raise SystemExit(f"缺少构建产物：{src}，请先构建 mod/Together/Together.csproj。")
        shutil.copy2(src, dst)
    if THIRD_PARTY.is_dir():
        shutil.copytree(THIRD_PARTY, mod_dir / "third-party", dirs_exist_ok=True)
    env_file = ROOT / ".env"
    if env_file.is_file():
        shutil.copy2(env_file, mod_dir / ".env")
    cfg = {
        "CoopMode": "host_only" if role == "host" else "farmhand",
        "CoopFarmhand": role == "guest",
        "CoopUseModel": use_model,
        "CoopMaxModelCallsPerDay": 0,
        "CoopModelTokenBudgetPerDay": 0,
        "CoopHarvest": True,
        "CoopGoal": "和房主分工照料农场，农活结束后按人格钓鱼或采集并存入共享箱。",
        "CoopPersona": persona,
        "CoopChat": True,
        "CoopRemember": True,
        "CoopCurfewTime": 2200,
        "CoopTrace": trace,
        "CoopProfessions": {},
        "AgentOverlay": True,
        "Model": model,
        "ApiKeyFile": ".env",
        "EnableLab": False,
    }
    (mod_dir / "config.json").write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")
    return mods_dir


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", help="Stardew Valley directory containing StardewModdingAPI")
    parser.add_argument("--output", type=Path, default=ROOT / "work/coop-trial", help="Isolated trial root")
    parser.add_argument("--persona", default="农场搭子", help="Farmhand persona preset")
    parser.add_argument("--model", default="deepseek-flash", help="Model name")
    parser.add_argument("--no-model", action="store_true", help="Disable LLM calls for deterministic local rule trial")
    parser.add_argument("--trace", action="store_true", help="Enable JSONL model trace on guest")
    parser.add_argument("--shared-appdata", action="store_true", help="Use default system APPDATA instead of isolated new-save APPDATA")
    parser.add_argument("--launch", action="store_true", help="Actually spawn Host and Guest SMAPI processes")
    parser.add_argument("--keep-alive", action="store_true", help="Wait for spawned processes to exit")
    parser.add_argument("--allow-running-game", action="store_true", help="Allow launching even if another StardewModdingAPI instance is already running")
    args = parser.parse_args()

    # This launcher stages Together directly; it has no HTTP client to detect a lab 404.
    if not TOGETHER_BIN.is_file() or b"RunCoopLab\x00" not in TOGETHER_BIN.read_bytes():
        parser.error("Stardew lab build unavailable. Build Together with -p:SidekickLab=true.")
    game_dir = find_game_dir(args.game)
    output_root = args.output.resolve()
    host_mods = stage_role(output_root, "host", args.persona, args.model, not args.no_model, args.trace)
    guest_mods = stage_role(output_root, "guest", args.persona, args.model, not args.no_model, args.trace)

    host_appdata = None if args.shared_appdata else (output_root / "host" / "appdata")
    guest_appdata = None if args.shared_appdata else (output_root / "guest" / "appdata")
    for ad in (host_appdata, guest_appdata):
        if ad is not None:
            (ad / "StardewValley" / "Saves").mkdir(parents=True, exist_ok=True)

    exe = game_dir / ("StardewModdingAPI.exe" if os.name == "nt" else "StardewModdingAPI")
    host_cmd = [str(exe), "--mods-path", str(host_mods)]
    guest_cmd = [str(exe), "--mods-path", str(guest_mods)]

    summary = {
        "game_dir": str(game_dir),
        "host_mods": str(host_mods),
        "guest_mods": str(guest_mods),
        "host_appdata": str(host_appdata) if host_appdata else None,
        "guest_appdata": str(guest_appdata) if guest_appdata else None,
        "host_cmd": host_cmd,
        "guest_cmd": guest_cmd,
        "lan_hint": "已为房主和帮手分配完全独立的新存档与日志目录！房主在「合作 -> 主持」新建带 1 间起始小屋的联机存档；帮手在「合作 -> 加入局域网游戏」输入 127.0.0.1 加入，选好帮手关菜单后按 F8 启动；房主按 F8 打开联机管理面板。",
    }
    print(json.dumps(summary, ensure_ascii=False, indent=2))

    if args.launch:
        if os.name == "nt" and not args.allow_running_game:
            res = subprocess.run(
                ["powershell", "-NoProfile", "-Command", "@(Get-Process -Name StardewModdingAPI,StardewValley -ErrorAction SilentlyContinue) | ForEach-Object { $_.Id }"],
                capture_output=True,
                text=True,
                check=False,
            )
            pids = [line.strip() for line in res.stdout.splitlines() if line.strip().isdigit()]
            if pids:
                raise SystemExit(f"检测到已有游戏进程正在运行（PID: {','.join(pids)}），为避免干扰直播/游玩已中止启动。请下播后再运行，或显式传入 --allow-running-game。")
        if not exe.is_file():
            raise SystemExit(f"找不到 SMAPI 启动程序：{exe}")
        flags = subprocess.CREATE_NEW_CONSOLE if os.name == "nt" else 0
        procs = []
        for role_name, cmd, ad in [("host", host_cmd, host_appdata), ("guest", guest_cmd, guest_appdata)]:
            env = os.environ.copy()
            if ad is not None:
                env["APPDATA"] = str(ad)
                env["XDG_CONFIG_HOME"] = str(ad)
            procs.append((role_name, subprocess.Popen(cmd, cwd=str(game_dir), env=env, creationflags=flags)))
        print("已启动房主与帮手两个独立 SMAPI 客户端（各自隔离新存档与 SMAPI 日志目录）。", flush=True)
        if args.keep_alive:
            for _, p in procs:
                p.wait()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
