"""Lightweight real-LLM dual-client live verification for CoopFarmhand.

Verifies with CoopUseModel=true against the workspace .env endpoint:
  L01: Real LLM Native Tool Call (FarmhandPlanner.ChooseTool -> plan_ok trace + native farm execution)
  L02: Real LLM natural-language chat reply (FarmhandPlanner.Chat -> reply delivered to Host over v2)
"""
from __future__ import annotations

import json
import os
import secrets
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request
from datetime import datetime
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
GAME = ROOT / "game"
TOGETHER_BIN = ROOT / "mod/Together/bin/Release/net6.0/Together.dll"
TOGETHER_MANIFEST = ROOT / "mod/Together/manifest.json"
TOGETHER_TP = ROOT / "mod/Together/third-party"
BRIDGE_BIN = ROOT / "mod/AgentBridge/bin/Release/net6.0/AgentBridge.dll"
BRIDGE_MANIFEST = ROOT / "mod/AgentBridge/manifest.json"
SAVES_DIR = ROOT / "user-data/StardewValley/Saves"
ENV_FILE = ROOT / ".env"


class BridgeClient:
    def __init__(self, name: str, port: int, token: str):
        self.name = name
        self.base = f"http://127.0.0.1:{port}"
        self.token = token
        self.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def _req(self, method: str, path: str, body: dict | None = None, timeout: float = 8.0) -> dict:
        data = json.dumps(body).encode("utf-8") if body is not None else None
        req = urllib.request.Request(self.base + path, data=data, method=method)
        req.add_header("Authorization", f"Bearer {self.token}")
        if data is not None:
            req.add_header("Content-Type", "application/json")
        try:
            with self.opener.open(req, timeout=timeout) as resp:
                return json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as exc:
            if exc.code == 404 and path in ("/coop-lab", "/coop-lab/status", "/lab/together", "/lab/reset"):
                raise SystemExit("Stardew lab endpoint unavailable (HTTP 404). Build Together and AgentBridge with -p:SidekickLab=true.") from None
            raise

    def health(self) -> dict | None:
        try:
            return self._req("GET", "/health", timeout=2.0)
        except Exception:
            return None

    def status(self) -> dict:
        return self._req("GET", "/coop-lab")

    def call(self, action: str, **kwargs) -> dict:
        return self._req("POST", "/coop-lab", {"action": action, **kwargs, "session_id": self._req("GET", "/health")["session_id"]}, timeout=10.0)


def read_model_from_config() -> str:
    cfg = ROOT / "work/CompanionMods/Together/config.json"
    if cfg.exists():
        data = json.loads(cfg.read_text(encoding="utf-8"))
        if data.get("Model"):
            return str(data["Model"])
    return "deepseek-chat"


def stage_client(run_root: Path, role: str, port: int, token: str, model: str) -> Path:
    mods = run_root / role / "Mods"
    t_dir = mods / "Together"
    b_dir = mods / "AgentBridge"
    t_dir.mkdir(parents=True, exist_ok=True)
    b_dir.mkdir(parents=True, exist_ok=True)
    shutil.copy2(TOGETHER_BIN, t_dir / "Together.dll")
    shutil.copy2(TOGETHER_MANIFEST, t_dir / "manifest.json")
    if TOGETHER_TP.is_dir():
        shutil.copytree(TOGETHER_TP, t_dir / "third-party", dirs_exist_ok=True)
    shutil.copy2(BRIDGE_BIN, b_dir / "AgentBridge.dll")
    shutil.copy2(BRIDGE_MANIFEST, b_dir / "manifest.json")

    (t_dir / "config.json").write_text(json.dumps({
        "ApiKeyFile": str(ENV_FILE),
        "Model": model,
        "CoopMode": "auto",
        "CoopFarmhand": False,
        "CoopUseModel": True,
        "CoopMaxModelCallsPerDay": 8,
        "CoopModelTokenBudgetPerDay": 40000,
        "CoopHarvest": True,
        "CoopGoal": "和房主一起照料农场，优先浇水并收获成熟作物。",
        "CoopPersona": "农场搭子",
        "CoopChat": True,
        "CoopRemember": True,
        "CoopCurfewTime": 2200,
        "CoopTrace": True,
        "AgentOverlay": True,
        "EnableLab": True,
    }, ensure_ascii=False, indent=2), encoding="utf-8")

    (b_dir / "config.json").write_text(json.dumps({
        "Port": port,
        "Token": token,
        "EnableLab": True,
        "Backend": "squad",
        "Windowed": True,
        "Muted": True,
        "WindowWidth": 960,
        "WindowHeight": 540,
    }, indent=2), encoding="utf-8")
    return mods


def wait_until(label: str, fn, timeout: float = 60.0, interval: float = 0.5):
    deadline = time.time() + timeout
    last = None
    while time.time() < deadline:
        try:
            val = fn()
            if val:
                return val
        except Exception as e:
            last = repr(e)
        time.sleep(interval)
    raise RuntimeError(f"Timeout waiting for {label} (last={last})")


def wait_status(label: str, client: BridgeClient, predicate, timeout: float = 60.0, interval: float = 0.6) -> dict:
    last = None
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            st = client.status()
            last = st
            if predicate(st):
                return st
        except Exception as e:
            last = repr(e)
        time.sleep(interval)
    raise RuntimeError(f"Timeout waiting for {label} (last={json.dumps(last, ensure_ascii=False) if isinstance(last, dict) else last})")


def check_no_running_game():
    out = subprocess.run(
        ["powershell", "-NoProfile", "-Command",
         "@(Get-Process -Name 'StardewModdingAPI','Stardew Valley' -ErrorAction SilentlyContinue) | Select-Object -ExpandProperty Id"],
        capture_output=True, text=True, check=False,
    ).stdout.strip()
    if out:
        raise RuntimeError(f"Refusing to run while Stardew Valley is already running (PIDs: {out})")


def launch_smapi(mods_path: Path, log_path: Path) -> subprocess.Popen:
    env = os.environ.copy()
    env["DOTNET_ROLL_FORWARD"] = "Major"
    log_f = open(log_path, "w", encoding="utf-8", errors="replace")
    return subprocess.Popen(
        [str(GAME / "StardewModdingAPI.exe"), "--mods-path", str(mods_path)],
        cwd=str(GAME),
        env=env,
        stdout=log_f,
        stderr=subprocess.STDOUT,
    )


def read_traces(guest_mods: Path) -> list[dict]:
    traces_dir = guest_mods / "Together/data/farmhand/traces"
    if not traces_dir.is_dir():
        return []
    entries = []
    for p in traces_dir.rglob("*.jsonl"):
        for line in p.read_text(encoding="utf-8", errors="replace").splitlines():
            line = line.strip()
            if line:
                try:
                    entries.append(json.loads(line))
                except Exception:
                    pass
    return entries


def main() -> int:
    check_no_running_game()
    if not ENV_FILE.exists():
        raise RuntimeError(f"Missing .env file: {ENV_FILE}")
    model = read_model_from_config()
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    run_root = ROOT / "work" / f"coop-llm-verification-{stamp}"
    run_root.mkdir(parents=True, exist_ok=True)
    report: dict = {"started_at": datetime.now().isoformat(), "model": model, "checks": {}}
    existing_saves = {p.name for p in SAVES_DIR.iterdir()} if SAVES_DIR.is_dir() else set()
    procs: list[tuple[str, subprocess.Popen, BridgeClient]] = []

    def record(name: str, ok: bool, detail: dict):
        report["checks"][name] = {"ok": ok, "detail": detail}
        print(f"[{'PASS' if ok else 'FAIL'}] {name}: {json.dumps(detail, ensure_ascii=False)}")
        if not ok:
            raise AssertionError(f"Check failed: {name} -> {detail}")

    try:
        t_host, t_guest = secrets.token_hex(12), secrets.token_hex(12)
        host_mods = stage_client(run_root, "host", 18821, t_host, model)
        guest_mods = stage_client(run_root, "guest", 18822, t_guest, model)
        host = BridgeClient("host", 18821, t_host)
        guest = BridgeClient("guest", 18822, t_guest)

        p_host = launch_smapi(host_mods, run_root / "host-stdout.log")
        procs.append(("host", p_host, host))
        wait_until("host health", host.health, timeout=90)
        wait_status("host title", host, lambda s: (not s["world_ready"]) and s.get("menu") == "TitleMenu", timeout=90)
        host.call("host_new", cabins=1)
        wait_status("host world", host, lambda s: s["world_ready"] and s.get("role") == "CoopHost", timeout=90)

        p_guest = launch_smapi(guest_mods, run_root / "guest-stdout.log")
        procs.append(("guest", p_guest, guest))
        wait_until("guest health", guest.health, timeout=90)
        wait_status("guest title", guest, lambda s: (not s["world_ready"]) and s.get("menu") == "TitleMenu", timeout=90)
        guest.call("guest_join", address="127.0.0.1")

        def _drive():
            st = guest.status()
            if st.get("world_ready") and st.get("farmer") == "CoopHelper" and st.get("menu") is None:
                return st
            res = guest.call("guest_pick_cabin", name="CoopHelper", slot=0)
            return guest.status() if res.get("stage") == "world_ready" else None

        wait_until("guest world", _drive, timeout=90, interval=0.8)
        wait_status("2 players online", host, lambda s: s["online_count"] == 2, timeout=30)

        # Prepare farm with dry + ripe crops so LLM ChooseTool has meaningful tool options
        host.call("host_setup_farm")
        guest.call("guest_warp", location="Farm", x=53, y=16)
        wait_status("guest on Farm", guest, lambda s: s["map"] == "Farm", timeout=20)
        time.sleep(1.5)
        wait_until("guest running", lambda: guest.call("guest_start").get("running") is True, timeout=20, interval=0.4)

        # L01: Wait for real LLM ChooseTool trace (plan_ok) + real farm execution
        plan_entry = wait_until(
            "real LLM plan_ok trace",
            lambda: next((e for e in read_traces(guest_mods) if e.get("kind") == "plan_ok"), None),
            timeout=45,
            interval=0.8,
        )
        hs = wait_status(
            "LLM-chosen farm work executes in-game",
            host,
            lambda s: s["farm_stats"]["watered"] > 0 or s["farm_stats"]["ripe"] < 4,
            timeout=45,
            interval=0.8,
        )
        record("L01_real_llm_native_tool_call_and_execution", True, {
            "trace": plan_entry,
            "farm_stats": hs["farm_stats"],
        })

        # L02: Send free-form /ai chat and wait for real LLM chat reply from CoopHelper on Host
        host.call("host_chat", mode="chat", text="今天天气真不错，咱们先忙点啥好呀？")
        hs_chat = wait_status(
            "host receives real LLM chat reply from CoopHelper",
            host,
            lambda s: bool(s.get("host_peers"))
            and str(s["host_peers"][0].get("last_chat") or "").startswith("CoopHelper：")
            and any(e.get("kind") == "chat_ok" for e in read_traces(guest_mods)),
            timeout=40,
            interval=0.8,
        )
        peer = hs_chat["host_peers"][0]
        all_traces = read_traces(guest_mods)
        chat_trace = next((e for e in all_traces if e.get("kind") == "chat_ok"), None)
        record("L02_real_llm_chat_reply", chat_trace is not None and str(peer.get("last_chat") or "").startswith("CoopHelper："), {
            "reply": peer.get("last_chat"),
            "chat_trace": chat_trace,
            "all_trace_kinds": [e.get("kind") for e in all_traces],
        })

        report["traces"] = all_traces
        report["overall"] = "PASSED"
        print("=== REAL LLM CO-OP LIVE VERIFICATION PASSED! ===")
        return 0
    except Exception as e:
        report["overall"] = "FAILED"
        report["error"] = repr(e)
        report["traces"] = read_traces(run_root / "guest/Mods")
        print(f"!!! LLM LIVE VERIFICATION FAILED: {e!r}", file=sys.stderr)
        return 1
    finally:
        for role, proc, cli in reversed(procs):
            if proc.poll() is None:
                try:
                    cli.call("quit")
                except Exception:
                    pass
                try:
                    proc.wait(timeout=12)
                except subprocess.TimeoutExpired:
                    proc.terminate()
                    try:
                        proc.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        proc.kill()
        time.sleep(1.5)
        if SAVES_DIR.is_dir():
            for p in list(SAVES_DIR.iterdir()):
                if p.name not in existing_saves and p.name.startswith("CoopLab_"):
                    dest = run_root / "cooplab-save-archive" / p.name
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    shutil.move(str(p), str(dest))
                    report["archived_temp_save"] = str(dest)
        report["finished_at"] = datetime.now().isoformat()
        out_path = run_root / "report.json"
        out_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"REPORT_WRITTEN: {out_path}")


if __name__ == "__main__":
    sys.exit(main())
