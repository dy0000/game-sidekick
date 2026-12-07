"""Automated real dual-client (Host + Farmhand) live acceptance suite on a brand-new CoopLab save.

Launches two isolated SMAPI clients (Host on port 18801, Guest on port 18802)
with Together + AgentBridge (EnableLab=true, Windowed, Muted), creates a fresh
CoopLab multiplayer save, connects Guest via native LAN 127.0.0.1, verifies
T01-T08 end-to-end against real Stardew Valley 1.6.15 native state, writes
machine-verified evidence JSON, exits ONLY the two lab clients, and archives/
removes the temporary CoopLab_* save folder without touching any personal saves.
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
        payload = {"action": action, **kwargs, "session_id": self._req("GET", "/health")["session_id"]}
        return self._req("POST", "/coop-lab", payload, timeout=10.0)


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
        "CoopMode": "host_only" if role == "host" else "farmhand",
        "CoopFarmhand": role == "guest",
        "CoopUseModel": False,
        "CoopMaxModelCallsPerDay": 24,
        "CoopModelTokenBudgetPerDay": 40000,
        "CoopHarvest": True,
        "CoopGoal": "和房主分工照料农场，存共享箱并安全过夜。",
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
        "WindowWidth": 1280,
        "WindowHeight": 720,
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


def wait_status(label: str, client: BridgeClient, predicate, timeout: float = 60.0, interval: float = 0.5) -> dict:
    def check():
        st = client.status()
        return st if predicate(st) else None
    return wait_until(label, check, timeout=timeout, interval=interval)


def running_game_pids() -> list[str]:
    if os.name != "nt":
        return []
    res = subprocess.run(
        ["powershell", "-NoProfile", "-Command", "@(Get-Process -Name StardewModdingAPI,StardewValley -ErrorAction SilentlyContinue) | ForEach-Object { $_.Id }"],
        capture_output=True,
        text=True,
        check=False,
    )
    return [line.strip() for line in res.stdout.splitlines() if line.strip().isdigit()]


def main() -> int:
    if "--allow-running-game" not in sys.argv:
        pids = running_game_pids()
        if pids:
            raise SystemExit(f"检测到已有游戏进程正在运行（PID: {','.join(pids)}），为避免干扰直播/游玩已中止启动。请下播退出游戏后再运行，或显式传入 --allow-running-game。")

    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    out_dir = ROOT / "work" / f"coop-live-verification-{stamp}"
    out_dir.mkdir(parents=True, exist_ok=True)

    host_token = secrets.token_urlsafe(24)
    guest_token = secrets.token_urlsafe(24)
    host_mods = stage_client(out_dir, "host", 18801, host_token)
    guest_mods = stage_client(out_dir, "guest", 18802, guest_token)

    exe = GAME / "StardewModdingAPI.exe"
    flags = subprocess.CREATE_NEW_CONSOLE if os.name == "nt" else 0
    existing_saves = {p.name for p in SAVES_DIR.iterdir()} if SAVES_DIR.is_dir() else set()

    host_proc = subprocess.Popen([str(exe), "--mods-path", str(host_mods)], cwd=str(GAME), creationflags=flags)
    host = BridgeClient("host", 18801, host_token)
    guest = BridgeClient("guest", 18802, guest_token)
    guest_proc = None
    report: dict = {"started_at": datetime.now().isoformat(), "checks": {}, "snapshots": {}}

    def record(name: str, ok: bool, detail):
        report["checks"][name] = {"ok": ok, "detail": detail}
        print(f"[{'PASS' if ok else 'FAIL'}] {name}: {json.dumps(detail, ensure_ascii=False)}", flush=True)
        if not ok:
            raise AssertionError(f"Check failed: {name} -> {detail}")

    try:
        # 0. Wait for Host first (avoid simultaneous SMAPI log/Galaxy init contention), then start Guest!
        wait_until("host bridge health", lambda: host.health() is not None, timeout=45)
        wait_until("host title menu", lambda: host.status().get("menu") == "TitleMenu", timeout=30)

        guest_proc = subprocess.Popen([str(exe), "--mods-path", str(guest_mods)], cwd=str(GAME), creationflags=flags)
        wait_until("guest bridge health", lambda: guest.health() is not None, timeout=45)
        wait_until("guest title menu", lambda: guest.status().get("menu") == "TitleMenu", timeout=30)

        # T01a: Create brand-new co-op save on Host & join via native LAN 127.0.0.1 on Guest
        host.call("host_new")
        hs = wait_status("host world ready", host, lambda s: bool(s.get("world_ready")), timeout=45)
        record("T01_host_new_coop_save", hs["role"] == "CoopHost" and hs["farmer"] == "CoopLab", hs)

        # Wait a moment for Lidgren server to bind port, then Guest joins
        time.sleep(2.0)
        guest.call("guest_join", address="127.0.0.1")

        def drive_guest_join():
            st = guest.status()
            if st.get("world_ready") and st.get("farmer") == "CoopHelper" and st.get("menu") is None:
                return st
            res = guest.call("guest_pick_cabin")
            if res.get("stage") == "world_ready":
                return guest.status()
            return None

        gs = wait_until("guest world ready via LAN 127.0.0.1", drive_guest_join, timeout=60, interval=1.0)
        record("T01_guest_lan_join", gs["role"] == "CoopFarmhand" and gs["farmer"] == "CoopHelper", gs)

        hs = wait_status("host sees 2 online players", host, lambda s: s.get("online_count", 0) >= 2, timeout=20)
        record("T01_two_players_online", hs["online_count"] == 2, {"online_count": hs["online_count"]})

        # T01b: Host F8 CoopHostMenu opens cleanly
        m_open = host.call("host_open_menu")
        record("T01_host_f8_menu", m_open.get("menu") == "CoopHostMenu", m_open)
        host.call("close_menu")

        # T02: Guest starts, Protocol v2 handshake + heartbeat + Guest F8 menu + live permission toggle ACK
        guest.call("guest_start")
        hs = wait_status("host receives v2 heartbeat from CoopHelper", host, lambda s: bool(s.get("host_peers") and s["host_peers"][0].get("Running")), timeout=20)
        record("T02_protocol_v2_handshake_and_heartbeat", True, hs["host_peers"][0])

        gm = guest.call("guest_open_menu")
        record("T02_guest_f8_menu", gm.get("menu") == "CoopGuestMenu", gm)
        guest.call("close_menu")

        # Toggle harvest OFF -> verify ACK & removal from guest perms -> toggle ON + enable clear_light + spending
        host.call("host_set_perm", key="harvest", on=False)
        gs_off = wait_status("guest harvest perm disabled", guest, lambda s: "收获作物" not in s["guest"]["perms"], timeout=15)
        hs_ack = host.status()["host_peers"][0]
        record("T02_perm_hot_toggle_off_ack", "已生效" in (hs_ack.get("LastAckText") or ""), {"ack": hs_ack.get("LastAckText"), "guest_perms": gs_off["guest"]["perms"]})

        host.call("host_set_perm", key="harvest", on=True)
        host.call("host_set_perm", key="clear_light", on=True)
        host.call("host_set_perm", key="storage", on=True)
        host.call("host_set_perm", key="spending", on=True, gold_limit=500)
        gs_on = wait_status("guest updated perms", guest, lambda s: "收获作物" in s["guest"]["perms"] and "轻度清障" in s["guest"]["perms"] and "预算采购" in s["guest"]["perms"], timeout=15)
        record("T02_perm_matrix_sync", True, {"perms": gs_on["guest"]["perms"]})

        # T03 + T04 + T05: Farm setup (6 dry crops, 2 hand-ripe, 2 scythe-ripe kale, shared chest, weed/twig/stone)
        # + Guest full bag (1 free slot), low stamina (20 + food), empty watering can, farming XP for overnight LevelUpMenu!
        guest.call("guest_pause")
        time.sleep(0.8)
        setup = host.call("host_setup_farm")
        prep = guest.call("guest_prepare_bag", low_stamina=True, empty_can=True, grant_levelup=True, warp_to_farm=True)
        record("T03_T05_fixture_prepared", prep["free_slots"] == 1 and prep["stamina"] <= 25, {"setup": setup, "prep": prep})

        guest.call("guest_start")
        # Wait for auto-eat stamina recovery AND Mutex shared-chest deposit!
        gs_ate = wait_status("guest auto-eat stamina recovery", guest, lambda s: s["stamina"] > 25, timeout=25)
        record("T04_auto_eat_stamina", gs_ate["stamina"] > 25, {"stamina_after": gs_ate["stamina"]})

        hs_dep = wait_status("guest Mutex shared-chest deposit", host, lambda s: s["farm_stats"]["shared_chest_items"] > 0, timeout=45)
        gs_dep = guest.status()
        record("T05_shared_chest_mutex_deposit", hs_dep["farm_stats"]["shared_chest_items"] > 0 and gs_dep["free_slots"] >= 3, {
            "shared_chest_items": hs_dep["farm_stats"]["shared_chest_items"],
            "guest_free_slots": gs_dep["free_slots"],
            "progress": gs_dep["guest"]["progress"],
        })

        # Host preemptively waters one dry tile (52, 17) while guest refills & batch-waters/harvests!
        host.call("host_water_tile", x=52, y=17)

        hs_farm = wait_status("batch watering + hand & scythe harvest complete", host, lambda s: s["farm_stats"]["dry"] == 0 and s["farm_stats"]["ripe"] == 0, timeout=110, interval=1.0)
        gs_farm = guest.status()
        record("T03_T04_batch_water_preempt_and_scythe_harvest", True, {
            "farm_stats": hs_farm["farm_stats"],
            "guest_progress": gs_farm["guest"]["progress"],
        })

        # T06: Host sleeps -> Guest returns to cabin, submits native Sleep_Yes -> BOTH clients pass overnight LevelUpMenu and wake up on Day 2!
        day_before = host.status()["day"]
        def trigger_host_sleep():
            res = host.call("host_sleep")
            if res.get("stage") == "warping_home":
                wait_status("host warped into farmhouse", host, lambda s: "FarmHouse" in (s.get("map") or ""), timeout=15)
                res = host.call("host_sleep")
            return res

        trigger_host_sleep()

        def both_day_two():
            h = host.status()
            g = guest.status()
            if h.get("world_ready") and g.get("world_ready") and h["day"] == day_before + 1 and g["day"] == day_before + 1 and h.get("menu") is None and g.get("menu") is None:
                return (h, g)
            return None

        h2, g2 = wait_until("both host and guest advance cleanly through overnight LevelUpMenu to Day 2", both_day_two, timeout=90, interval=0.8)
        record("T06_overnight_levelup_and_day2_sync", True, {
            "host_day": h2["day"], "host_date": h2["date"],
            "guest_day": g2["day"], "guest_date": g2["date"],
        })

        # T07: Day 2 autonomous wake-up (guest leaves cabin bed on its own, walks out to Farm, and waters Day 2 dry crops!)
        g2_out = wait_status("guest wakes up out of cabin bed and exits to Farm on Day 2", guest, lambda s: s["map"] == "Farm" and not s["is_in_bed"], timeout=45, interval=0.8)
        record("T07_day2_autonomous_wakeup_and_exit_cabin", True, {"map": g2_out["map"], "tile": g2_out["tile"], "is_in_bed": g2_out["is_in_bed"]})

        h2_water = wait_status("guest waters Day 2 crops autonomously", host, lambda s: s["farm_stats"]["watered"] > 0, timeout=45, interval=0.8)
        record("T07_day2_autonomous_farming", True, {"farm_stats_day2": h2_water["farm_stats"], "guest_progress": guest.status()["guest"]["progress"]})

        # T08: Host chat/remember/yesterday summary recall on Day 2
        host.call("host_chat", mode="remember", text="上午先照料作物")
        time.sleep(2.5)
        host.call("host_chat", mode="chat", text="昨天干了什么")
        h_chat = wait_status(
            "host receives grounded Day 1 work_summary reply from guest",
            host,
            lambda s: bool(s.get("host_peers") and s["host_peers"][0].get("chat_count", 0) >= 2 and any(k in (s["host_peers"][0].get("last_chat") or "") for k in ("第", "浇水", "收获", "存箱", "升级"))),
            timeout=25,
            interval=0.8,
        )
        record("T08_chat_memory_and_work_summary", True, h_chat["host_peers"][0])

        report["snapshots"]["final_host"] = host.status()
        report["snapshots"]["final_guest"] = guest.status()
        report["overall"] = "PASSED"
        print("=== ALL LIVE DUAL-CLIENT CO-OP ACCEPTANCE CHECKS PASSED! ===", flush=True)
        return 0
    except Exception as exc:
        report["overall"] = "FAILED"
        report["error"] = repr(exc)
        try:
            report["snapshots"]["failure_host"] = host.status()
        except Exception:
            pass
        try:
            report["snapshots"]["failure_guest"] = guest.status()
        except Exception:
            pass
        print(f"=== LIVE VERIFICATION FAILED: {exc} ===", flush=True)
        return 1
    finally:
        for client in (guest, host):
            try:
                client.call("quit")
            except Exception:
                pass
        time.sleep(2.0)
        for proc in (guest_proc, host_proc):
            if proc is not None and proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except Exception:
                    proc.kill()
        # Archive and remove ONLY newly created CoopLab_* save folders; never touch existing saves!
        if SAVES_DIR.is_dir():
            archive_dir = out_dir / "cooplab-save-archive"
            for entry in list(SAVES_DIR.iterdir()):
                if entry.name not in existing_saves and entry.name.startswith("CoopLab_"):
                    archive_dir.mkdir(parents=True, exist_ok=True)
                    shutil.move(str(entry), str(archive_dir / entry.name))
                    report["archived_temp_save"] = str(archive_dir / entry.name)
        report["finished_at"] = datetime.now().isoformat()
        (out_dir / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"REPORT_WRITTEN: {out_dir / 'report.json'}", flush=True)


if __name__ == "__main__":
    raise SystemExit(main())
