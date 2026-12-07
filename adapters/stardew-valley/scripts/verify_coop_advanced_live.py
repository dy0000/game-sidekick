"""Automated real multi-client live acceptance suite for the 5 advanced co-op capabilities.

Tests on a brand-new isolated CoopLab save (zero impact on personal saves):
  A01: Multi-AI tile soft-lock coordination (1 Host + 2 AI Farmhands, 3 real clients on LAN)
  A02: Co-op fishing (IridiumRod + FishingInput native catch verification)
  A03: Co-op mining + low-health conservative retreat (enter MineShaft, mine/fight, retreat on HP<=40%)
  A04: Budget-capped shop procurement (CoopSpendPolicy over-budget block + real SeedShop purchase & ledger)
  A05: Co-op festival coordination (AllowFestival gate + NightMarket free coffee verification)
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


class BridgeClient:
    def __init__(self, name: str, port: int, token: str):
        self.name = name
        self.base = f"http://127.0.0.1:{port}"
        self.token = token
        self.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        self.last_err = ""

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
        except Exception as e:
            self.last_err = repr(e)
            return None

    def status(self) -> dict:
        return self._req("GET", "/coop-lab")

    def call(self, action: str, **kwargs) -> dict:
        return self._req("POST", "/coop-lab", {"action": action, **kwargs, "session_id": self._req("GET", "/health")["session_id"]}, timeout=10.0)


def stage_client(run_root: Path, role: str, port: int, token: str) -> Path:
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
        "CoopMode": "auto",
        "CoopFarmhand": False,
        "CoopUseModel": False,
        "CoopMaxModelCallsPerDay": 24,
        "CoopModelTokenBudgetPerDay": 40000,
        "CoopHarvest": True,
        "CoopGoal": "协助房主完成多场景联机验收。",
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


def ensure_guest_running(client: BridgeClient, defer_ms: int = 0, timeout: float = 20.0):
    return wait_until(
        f"{client.name} running",
        lambda: client.call("guest_start", defer_ms=defer_ms).get("running") is True,
        timeout=timeout,
        interval=0.4,
    )


def join_guest(guest: BridgeClient, name: str):
    wait_status(f"{name} title screen", guest, lambda s: (not s["world_ready"]) and s.get("menu") == "TitleMenu", timeout=90)
    guest.call("guest_join", address="127.0.0.1")

    def _drive_join():
        st = guest.status()
        if st.get("world_ready") and st.get("farmer") == name and st.get("menu") is None:
            return st
        res = guest.call("guest_pick_cabin", name=name, slot=0)
        if res.get("stage") == "world_ready":
            return guest.status()
        return None

    return wait_until(f"{name} world ready", _drive_join, timeout=90, interval=0.8)


def main() -> int:
    check_no_running_game()
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    run_root = ROOT / "work" / f"coop-advanced-verification-{stamp}"
    run_root.mkdir(parents=True, exist_ok=True)
    report: dict = {"started_at": datetime.now().isoformat(), "checks": {}, "snapshots": {}}

    existing_saves = {p.name for p in SAVES_DIR.iterdir()} if SAVES_DIR.is_dir() else set()
    procs: list[tuple[str, subprocess.Popen, BridgeClient]] = []

    def record(name: str, ok: bool, detail: dict):
        report["checks"][name] = {"ok": ok, "detail": detail}
        print(f"[{'PASS' if ok else 'FAIL'}] {name}: {json.dumps(detail, ensure_ascii=False)}")
        if not ok:
            raise AssertionError(f"Check failed: {name} -> {detail}")

    try:
        t_host, t_g1, t_g2 = secrets.token_hex(12), secrets.token_hex(12), secrets.token_hex(12)
        host_mods = stage_client(run_root, "host", 18811, t_host)
        g1_mods = stage_client(run_root, "guest1", 18812, t_g1)
        g2_mods = stage_client(run_root, "guest2", 18813, t_g2)

        host = BridgeClient("host", 18811, t_host)
        g1 = BridgeClient("guest1", 18812, t_g1)
        g2 = BridgeClient("guest2", 18813, t_g2)

        # 1. Start Host with 2 cabins
        p_host = launch_smapi(host_mods, run_root / "host-stdout.log")
        procs.append(("host", p_host, host))
        wait_until("host bridge health", host.health, timeout=90)
        wait_status("host title screen", host, lambda s: (not s["world_ready"]) and s.get("menu") == "TitleMenu", timeout=90)
        host.call("host_new", cabins=2)
        hs = wait_status("host world ready", host, lambda s: s["world_ready"] and s.get("role") == "CoopHost", timeout=90)

        # 2. Start Guest 1 & Guest 2 staggered
        p_g1 = launch_smapi(g1_mods, run_root / "guest1-stdout.log")
        procs.append(("guest1", p_g1, g1))
        wait_until("guest1 bridge health", g1.health, timeout=90)
        g1s = join_guest(g1, "CoopHelper1")

        p_g2 = launch_smapi(g2_mods, run_root / "guest2-stdout.log")
        procs.append(("guest2", p_g2, g2))
        wait_until("guest2 bridge health", g2.health, timeout=90)
        g2s = join_guest(g2, "CoopHelper2")

        hs = wait_status("3 players online", host, lambda s: s["online_count"] == 3, timeout=30)
        record("A01_three_clients_auto_routed", hs["online_count"] == 3 and g1s["role"] == "CoopFarmhand" and g2s["role"] == "CoopFarmhand", {
            "online_count": hs["online_count"], "host_role": hs["role"], "g1_role": g1s["role"], "g2_role": g2s["role"],
        })

        # === A01: Multi-AI Tile Soft-Lock Coordination ===
        host.call("host_setup_multi_ai_farm")
        g1.call("guest_warp", location="Farm", x=49, y=17)
        g2.call("guest_warp", location="Farm", x=58, y=18)
        wait_status("g1 on Farm", g1, lambda s: s["map"] == "Farm", timeout=20)
        wait_status("g2 on Farm", g2, lambda s: s["map"] == "Farm", timeout=20)
        g1.call("guest_start")
        g2.call("guest_start")

        hs = wait_status("host sees 2 AI peers", host, lambda s: len(s.get("host_peers") or []) == 2, timeout=30)
        hs = wait_status("all 16 dry crops watered cooperatively", host, lambda s: s["farm_stats"]["dry"] == 0 and s["farm_stats"]["watered"] >= 16, timeout=90)
        g1s = g1.status()
        g2s = g2.status()
        g1_w = g1s["guest"]["day_watered"]
        g2_w = g2s["guest"]["day_watered"]
        total_claims = g1s["guest"]["peer_claims_received"] + g2s["guest"]["peer_claims_received"]
        record("A01_multi_ai_soft_lock_cooperation", g1_w > 0 and g2_w > 0 and total_claims > 0, {
            "farm_stats": hs["farm_stats"],
            "g1_day_watered": g1_w,
            "g2_day_watered": g2_w,
            "g1_peer_claims_received": g1s["guest"]["peer_claims_received"],
            "g2_peer_claims_received": g2s["guest"]["peer_claims_received"],
        })

        # Gracefully exit Guest 2 so Phases A02-A05 run cleanly with Host + Guest 1
        g2.call("guest_pause")
        try:
            g2.call("quit")
        except Exception:
            pass
        p_g2.wait(timeout=15)
        wait_status("host sees guest2 disconnected", host, lambda s: s["online_count"] == 2, timeout=20)

        # === A02: Co-op Fishing (IridiumRod + FishingInput) ===
        g1.call("guest_pause")
        g1.call("guest_setup_fishing", location="Forest", x=49, y=93)
        wait_status("g1 arrived at Forest", g1, lambda s: s["map"] == "Forest", timeout=20)
        g1.call("guest_start")
        host.call("host_chat", peer_name="CoopHelper1", mode="advice", text="去钓鱼")
        g1s = wait_status("g1 catches at least 1 real fish", g1, lambda s: s["fish_caught"] >= 1, timeout=120, interval=1.0)
        record("A02_coop_fishing_native_catch", g1s["fish_caught"] >= 1, {
            "map": g1s["map"],
            "fish_caught": g1s["fish_caught"],
            "day_fished": g1s["guest"]["day_fished"],
            "active_job": g1s["guest"]["active_job"],
        })

        # === A03: Co-op Mining + Low-Health Safe Retreat ===
        g1.call("guest_pause")
        time.sleep(1.0)
        host.call("host_set_perm", peer_name="CoopHelper1", key="mining", on=True)
        wait_status("g1 mining perm synced", g1, lambda s: "下矿" in s["guest"]["perms"], timeout=15)
        g1.call("guest_setup_mining")
        wait_status("g1 arrived at Mine entrance", g1, lambda s: s["map"] == "Mine", timeout=20)
        host.call("host_chat", peer_name="CoopHelper1", mode="advice", text="去挖矿")
        g1.call("guest_start")
        g1_mine = wait_status("g1 enters UndergroundMine1", g1, lambda s: s["mine_level"] >= 1, timeout=45, interval=0.8)
        g1_work = wait_status("g1 actually mines stone/ore inside mine", g1, lambda s: s["stone_and_ore"] > 0 or s["guest"]["day_cleared"] > 0, timeout=60, interval=0.8)
        # Trigger low health (25/120 = 20.8% < 40%) and verify autonomous conservative retreat to Mine entrance!
        g1.call("guest_set_health", health=25)
        g1_retreat = wait_status("g1 retreats safely out of MineShaft on low health", g1, lambda s: s["map"] == "Mine" and s["mine_level"] == 0, timeout=45, interval=0.6)
        record("A03_coop_mining_and_low_hp_retreat", g1_mine["mine_level"] >= 1 and (g1_work["stone_and_ore"] > 0 or g1_work["guest"]["day_cleared"] > 0) and g1_retreat["map"] == "Mine" and g1_retreat["mine_level"] == 0, {
            "entered_mine_level": g1_mine["mine_level"],
            "stone_and_ore_before_retreat": g1_work["stone_and_ore"],
            "day_cleared_before_retreat": g1_work["guest"]["day_cleared"],
            "retreat_map": g1_retreat["map"],
            "retreat_hp": g1_retreat["health"],
        })

        # === A04: Budget-Capped Shop Procurement ===
        g1.call("guest_pause")
        time.sleep(0.8)
        host.call("host_set_perm", peer_name="CoopHelper1", key="mining", on=False)
        host.call("host_set_perm", peer_name="CoopHelper1", key="spending", on=True, gold_limit=100)
        host.call("host_set_world", season="spring", day=1, time=930, money=500, place_pierre=True)
        wait_status("g1 spending perm synced", g1, lambda s: "预算采购" in s["guest"]["perms"], timeout=15)
        g1.call("guest_warp", location="SeedShop", x=5, y=22)
        wait_status("g1 inside SeedShop", g1, lambda s: s["map"] == "SeedShop", timeout=20)
        time.sleep(1.8)
        # Start with defer_ms (waiting for warp fade-in to finish so IsPlayerFree==true).
        ensure_guest_running(g1, defer_ms=10000)
        # 1) Over-budget purchase (10 * 25 = 250g > DailyGoldLimit 100g) MUST be rejected by CoopSpendPolicy!
        over = g1.call("guest_trigger_procure", shop="SeedShop", item="(O)472", count=10, max_unit_price=25)
        record("A04_over_budget_blocked", (not over["ok"]) and ("limit" in over["reason"] or "budget" in over["reason"]), over)
        # 2) In-budget purchase (2 Parsnip Seeds @ 20g = 40g <= 100g) MUST execute real native SeedShop buy!
        money_before = g1.status()["money"]
        seeds_before = g1.status()["parsnip_seeds"]
        ok_buy = wait_until(
            "guest_trigger_procure dispatched",
            lambda: (r := g1.call("guest_trigger_procure", shop="SeedShop", item="(O)472", count=2, max_unit_price=25)) and (r if r.get("ok") else None),
            timeout=12,
            interval=0.5,
        )
        g1_bought = wait_status("g1 completes native SeedShop purchase", g1, lambda s: s["parsnip_seeds"] >= seeds_before + 2 and s["guest"]["day_gold_spent"] >= 40, timeout=45, interval=0.6)
        record("A04_coop_budget_procure_native", g1_bought["parsnip_seeds"] >= seeds_before + 2 and g1_bought["money"] == money_before - 40 and g1_bought["guest"]["day_gold_spent"] == 40, {
            "dispatch": ok_buy,
            "money_before": money_before,
            "money_after": g1_bought["money"],
            "seeds_before": seeds_before,
            "seeds_after": g1_bought["parsnip_seeds"],
            "day_gold_spent": g1_bought["guest"]["day_gold_spent"],
        })

        # === A05: Co-op Festival Coordination (Night Market) ===
        g1.call("guest_pause")
        time.sleep(0.8)
        host.call("host_set_perm", peer_name="CoopHelper1", key="festival", on=False)
        host.call("host_set_world", season="winter", day=15, time=1730, passive_festival="NightMarket")
        wait_status("g1 festival perm off", g1, lambda s: "节日" not in s["guest"]["perms"], timeout=15)
        g1.call("guest_warp", location="Farm", x=53, y=16)
        wait_status("g1 on Farm before festival", g1, lambda s: s["map"] == "Farm", timeout=20)
        ensure_guest_running(g1)
        time.sleep(2.5)
        g1_blocked = g1.status()
        record("A05_festival_blocked_when_perm_off", g1_blocked["map"] != "BeachNightMarket" and g1_blocked["guest"]["active_job"] != "festival_visit", {
            "map": g1_blocked["map"], "active_job": g1_blocked["guest"]["active_job"], "perms": g1_blocked["guest"]["perms"],
        })

        # Now Host hot-enables AllowFestival, warp Guest 1 to BeachNightMarket, verify autonomous free coffee pickup!
        g1.call("guest_pause")
        time.sleep(0.6)
        host.call("host_set_perm", peer_name="CoopHelper1", key="festival", on=True)
        wait_status("g1 festival perm on", g1, lambda s: "节日" in s["guest"]["perms"], timeout=15)
        g1.call("guest_warp", location="BeachNightMarket", x=20, y=20)
        wait_status("g1 inside BeachNightMarket", g1, lambda s: s["map"] == "BeachNightMarket", timeout=20)
        ensure_guest_running(g1)
        g1_fest = wait_status("g1 receives free NightMarket coffee", g1, lambda s: s["coffee_count"] >= 1, timeout=60, interval=0.8)
        record("A05_coop_festival_night_market_native", g1_fest["coffee_count"] >= 1, {
            "map": g1_fest["map"],
            "coffee_count": g1_fest["coffee_count"],
            "active_job": g1_fest["guest"]["active_job"],
        })

        report["snapshots"]["final_host"] = host.status()
        report["snapshots"]["final_guest1"] = g1.status()
        report["overall"] = "PASSED"
        print("=== ALL 5 ADVANCED MULTI-CLIENT CO-OP ACCEPTANCE CHECKS PASSED! ===")
        return 0

    except Exception as e:
        report["overall"] = "FAILED"
        report["error"] = repr(e)
        print(f"!!! ADVANCED LIVE VERIFICATION FAILED: {e!r}", file=sys.stderr)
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
        # Archive & remove ONLY newly created CoopLab_* save folders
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
