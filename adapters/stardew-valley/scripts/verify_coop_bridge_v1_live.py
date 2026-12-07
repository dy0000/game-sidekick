"""Real dual-client end-to-end live verification of CoopBridge/v1 (C# Together/AgentBridge <-> TypeScript studio).

Verifies on a fresh isolated CoopLab save (zero impact on personal saves or running studio PID):
  B01: GET /coop/v1/capabilities, /observe, /tools on real Stardew Host
  B02: POST /coop/v1/control (set_goal, set_budget, pause/resume) + idempotent /receipts/{id}
  B03: POST /coop/v1/chat + incremental GET /coop/v1/events?after=cursor
  B04: Live cross-repo wire test: actual studio StardewBridge + StardewRunner(coop=true) against live Stardew Host
  B05: Disconnect resilience: Guest continues autonomous farming cleanly after studio disconnects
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
STUDIO_DIR = Path(os.environ.get("STUDIO_ROOT", "../studio"))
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

    def req(self, method: str, path: str, body: dict | None = None, timeout: float = 8.0) -> dict:
        data = json.dumps(body).encode("utf-8") if body is not None else None
        r = urllib.request.Request(self.base + path, data=data, method=method)
        r.add_header("Authorization", f"Bearer {self.token}")
        if data is not None:
            r.add_header("Content-Type", "application/json")
        try:
            with self.opener.open(r, timeout=timeout) as resp:
                return json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as exc:
            if exc.code == 404 and path in ("/coop-lab", "/coop-lab/status", "/lab/together", "/lab/reset"):
                raise SystemExit("Stardew lab endpoint unavailable (HTTP 404). Build Together and AgentBridge with -p:SidekickLab=true.") from None
            raise

    def health(self) -> dict | None:
        try:
            return self.req("GET", "/health", timeout=2.0)
        except Exception:
            return None

    def lab_status(self) -> dict:
        return self.req("GET", "/coop-lab")

    def lab(self, action: str, **kwargs) -> dict:
        return self.req("POST", "/coop-lab", {"action": action, **kwargs, "session_id": self.req("GET", "/health")["session_id"]}, timeout=10.0)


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
        "CoopHarvest": True,
        "CoopGoal": "测试 CoopBridge/v1 协议联动。",
        "CoopPersona": "农场搭子",
        "CoopChat": True,
        "CoopRemember": True,
        "CoopCurfewTime": 2200,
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
            st = client.lab_status()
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


def run_studio_live_probe(conn_file: Path, temp_db: Path) -> dict:
    script = """
import { Store } from './src/store.ts';
import { MemoryStore } from './src/domains/memory/memory-store.ts';
import { StardewBridge } from './src/adapters/native/stardew/bridge.ts';
import { StardewRunner } from './src/application/game/stardew/runner.ts';
import { withGameControl } from './src/domains/game/common/game-control-fence.ts';

const connFile = process.env.TEST_CONN_FILE;
const dbPath = process.env.TEST_DB_PATH;
const store = new Store(dbPath);
const memory = new MemoryStore(store);
try {
  const bridge = new StardewBridge(connFile);
  const caps = await bridge.coopCapabilities();
  const obs = await bridge.coopObserve();
  const tools = await bridge.coopTools();
  const evs = await bridge.coopEvents(0, 50);

  const emitted = [];
  const commander = { snapshot: () => ({}), assess: async () => ({ action: 'continue', reason: '', adjustment: '' }), note: () => {} };
  const runner = new StardewRunner(store, memory, (t, d) => emitted.push({ t, d }), commander, () => new StardewBridge(connFile));
  runner.start('live', true, undefined, undefined, undefined, undefined, undefined, true);
  await new Promise(r => setTimeout(r, 1400));
  const phaseDuring = runner.phase;
  const runIdDuring = runner.runIdentity;
  const peersCount = runner.state?.stardew?.peers?.length ?? 0;
  const ctrl = await withGameControl(() => {}, () => runner.coopControl({ op: 'advise', text: '优先给干土浇水' }));
  await runner.stop();
  const phaseAfter = runner.phase;

  console.log(JSON.stringify({
    ok: true,
    caps_protocol: caps.protocol,
    obs_role: obs.role,
    obs_peers: obs.live_state.peers?.length ?? 0,
    tools_role: tools.role,
    events_count: evs.events.length,
    runner_phase_during: phaseDuring,
    runner_phase_after: phaseAfter,
    runner_run_identity: runIdDuring,
    runner_peers_count: peersCount,
    control_status: ctrl.command_status,
    emitted_count: emitted.length
  }));
} finally {
  store.db.close();
}
"""
    env = os.environ.copy()
    env["TEST_CONN_FILE"] = str(conn_file)
    env["TEST_DB_PATH"] = str(temp_db)
    res = subprocess.run(
        ["node", "--import", "tsx", "--input-type=module", "-e", script],
        cwd=str(STUDIO_DIR),
        env=env,
        capture_output=True,
        text=True,
        encoding="utf-8",
        timeout=30,
    )
    if res.returncode != 0:
        raise RuntimeError(f"studio live probe failed (rc={res.returncode}): stdout={res.stdout} stderr={res.stderr}")
    lines = [ln for ln in res.stdout.splitlines() if ln.strip().startswith("{")]
    return json.loads(lines[-1])


def main() -> int:
    check_no_running_game()
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    run_root = ROOT / "work" / f"coop-bridge-v1-verification-{stamp}"
    run_root.mkdir(parents=True, exist_ok=True)
    report: dict = {"started_at": datetime.now().isoformat(), "checks": {}}
    existing_saves = {p.name for p in SAVES_DIR.iterdir()} if SAVES_DIR.is_dir() else set()
    procs: list[tuple[str, subprocess.Popen, BridgeClient]] = []

    def record(name: str, ok: bool, detail: dict):
        report["checks"][name] = {"ok": ok, "detail": detail}
        print(f"[{'PASS' if ok else 'FAIL'}] {name}: {json.dumps(detail, ensure_ascii=False)}")
        if not ok:
            raise AssertionError(f"Check failed: {name} -> {detail}")

    try:
        # Token >= 24 chars to satisfy studio StardewBridge strict validator!
        t_host, t_guest = secrets.token_hex(16), secrets.token_hex(16)
        host_mods = stage_client(run_root, "host", 18831, t_host)
        guest_mods = stage_client(run_root, "guest", 18832, t_guest)
        host = BridgeClient("host", 18831, t_host)
        guest = BridgeClient("guest", 18832, t_guest)

        p_host = launch_smapi(host_mods, run_root / "host-stdout.log")
        procs.append(("host", p_host, host))
        wait_until("host health", host.health, timeout=90)
        wait_status("host title", host, lambda s: (not s["world_ready"]) and s.get("menu") == "TitleMenu", timeout=90)
        host.lab("host_new", cabins=1)
        wait_status("host world", host, lambda s: s["world_ready"] and s.get("role") == "CoopHost", timeout=90)

        p_guest = launch_smapi(guest_mods, run_root / "guest-stdout.log")
        procs.append(("guest", p_guest, guest))
        wait_until("guest health", guest.health, timeout=90)
        wait_status("guest title", guest, lambda s: (not s["world_ready"]) and s.get("menu") == "TitleMenu", timeout=90)
        guest.lab("guest_join", address="127.0.0.1")

        def _drive():
            st = guest.lab_status()
            if st.get("world_ready") and st.get("farmer") == "CoopHelper" and st.get("menu") is None:
                return st
            res = guest.lab("guest_pick_cabin", name="CoopHelper", slot=0)
            return guest.lab_status() if res.get("stage") == "world_ready" else None

        wait_until("guest world", _drive, timeout=90, interval=0.8)
        wait_status("2 players online", host, lambda s: s["online_count"] == 2, timeout=30)

        host.lab("host_setup_farm")
        guest.lab("guest_warp", location="Farm", x=53, y=16)
        wait_status("guest on Farm", guest, lambda s: s["map"] == "Farm", timeout=20)
        time.sleep(1.5)
        wait_until("guest running", lambda: guest.lab("guest_start").get("running") is True, timeout=20, interval=0.4)

        # Wait until Host sees CoopHelper in /coop/v1/observe
        obs = wait_until(
            "host /coop/v1/observe shows CoopHelper",
            lambda: (o := host.req("GET", "/coop/v1/observe")) and (o if len(o.get("live_state", {}).get("peers", [])) >= 1 else None),
            timeout=25,
            interval=0.5,
        )
        caps = host.req("GET", "/coop/v1/capabilities")
        tools = host.req("GET", "/coop/v1/tools")
        record("B01_coop_bridge_v1_caps_observe_tools",
               caps["protocol"] == "coop-bridge/v1" and caps["role"] == "coop_host"
               and obs["run_identity"]["kind"] == "activity"
               and len(obs["live_state"]["peers"]) == 1
               and len(tools["peers"]) == 1,
               {"caps": caps, "run_identity": obs["run_identity"], "peer": obs["live_state"]["peers"][0]["name"], "tool_peers": len(tools["peers"])})

        # B02: Control + Idempotency + Receipt query
        sess = obs["session_id"]
        c1 = host.req("POST", "/coop/v1/control", {"session_id": sess, "command_id": "cmd-budget-1", "op": "set_budget", "gold_limit": 300})
        c1_dup = host.req("POST", "/coop/v1/control", {"session_id": sess, "command_id": "cmd-budget-1", "op": "set_budget", "gold_limit": 9999})
        r1 = wait_until(
            "farmhand acknowledges the budget",
            lambda: (receipt if (receipt := host.req("GET", "/coop/v1/receipts/cmd-budget-1"))["command_status"] == "committed" else None),
            timeout=15,
        )
        r_unk = host.req("GET", "/coop/v1/receipts/nonexistent-cmd")
        record("B02_control_and_idempotent_receipts",
               c1["command_status"] == "accepted" and c1["detail"] == "budget=300"
               and c1_dup["command_id"] == c1["command_id"] and c1_dup["order_id"] == c1["order_id"]
               and r1["order_id"] == c1["order_id"] and "rejection_code" not in r1
               and r_unk == {"protocol": "coop-bridge/v1", "command_id": "nonexistent-cmd", "unknown": True},
               {"first": c1, "dup_replay": c1_dup, "queried": r1, "unknown": r_unk})

        bad = host.req("POST", "/coop/v1/control", {"session_id": sess, "command_id": "cmd-unsupported", "op": "not_a_coop_op"})
        record("B02_unsupported_op",
               bad["command_status"] == "rejected" and bad["rejection_code"] == "unsupported_op"
               and "peer_id" not in bad and "order_id" not in bad, bad)
        for endpoint, payload in (("control", {"op": "pause"}), ("chat", {"text": "test"})):
            status, response = 200, None
            try:
                response = host.req("POST", f"/coop/v1/{endpoint}", {"session_id": sess, **payload})
            except urllib.error.HTTPError as exc:
                status, response = exc.code, json.load(exc)
            record(f"B02_{endpoint}_missing_command_id",
                   status == 400 and response == {"error": "command_id_required"},
                   {"status": status, "response": response})

        # B03: Chat + Incremental Events cursor
        chat_rec = host.req("POST", "/coop/v1/chat", {"session_id": sess, "command_id": "cmd-chat-1", "mode": "chat", "text": "在忙啥呢？"})
        evs = wait_until(
            "peer_chat event appears in /coop/v1/events",
            lambda: (e := host.req("GET", "/coop/v1/events?after=0&limit=50")) and (e if any(x["kind"] == "peer_chat" for x in e["events"]) else None),
            timeout=25,
            interval=0.6,
        )
        evs_tail = host.req("GET", f"/coop/v1/events?after={evs['next_cursor']}&limit=50")
        # Chat is accepted on dispatch and committed once the farmhand acknowledges the order.
        chat_done = wait_until(
            "farmhand acknowledges the chat",
            lambda: (receipt if (receipt := host.req("GET", "/coop/v1/receipts/cmd-chat-1"))["command_status"] == "committed" else None),
            timeout=15,
        )
        record("B03_chat_and_incremental_events",
               chat_rec["command_status"] == "accepted" and chat_done["order_id"] == chat_rec["order_id"]
               and len(evs["events"]) >= 2 and len(evs_tail["events"]) == 0,
               {"chat_receipt": chat_rec, "event_kinds": [x["kind"] for x in evs["events"]], "next_cursor": evs["next_cursor"], "tail_count": len(evs_tail["events"])})

        # B04: Real cross-repo wire test: actual studio StardewBridge + StardewRunner(coop=true) against LIVE Stardew Host!
        conn_file = run_root / "temp-stardew-local.json"
        conn_file.write_text(json.dumps({"url": "http://127.0.0.1:18831/", "token": t_host}), encoding="utf-8")
        temp_db = run_root / "temp-studio.db"
        studio_res = run_studio_live_probe(conn_file, temp_db)
        record("B04_studio_live_wire_integration",
               studio_res["ok"] and studio_res["runner_phase_during"] == "running" and studio_res["runner_phase_after"] == "idle"
               and studio_res["control_status"] == "committed" and studio_res["runner_run_identity"]["kind"] == "activity",
               studio_res)

        # B05: Disconnect resilience — after studio stopped & disconnected, Guest still finishes watering all dry crops autonomously!
        hs_final = wait_status("guest finishes watering after studio disconnect", host, lambda s: s["farm_stats"]["dry"] == 0, timeout=60, interval=0.8)
        record("B05_standalone_resilience_after_studio_disconnect", hs_final["farm_stats"]["dry"] == 0, hs_final["farm_stats"])

        report["overall"] = "PASSED"
        print("=== ALL COOPBRIDGE/V1 LIVE CROSS-REPO CHECKS PASSED! ===")
        return 0
    except Exception as e:
        report["overall"] = "FAILED"
        report["error"] = repr(e)
        print(f"!!! COOPBRIDGE/V1 LIVE VERIFICATION FAILED: {e!r}", file=sys.stderr)
        return 1
    finally:
        for role, proc, cli in reversed(procs):
            if proc.poll() is None:
                try:
                    cli.lab("quit")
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
