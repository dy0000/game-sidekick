"""Run a DST scenario or serve a copy of a real cluster on a private LAN shard."""
import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import os
import re
import json
import sys
import threading
from pathlib import Path
from urllib.request import Request, urlopen
import shutil
import subprocess
import tempfile
import time
import uuid
import zipfile

parser = argparse.ArgumentParser()
parser.add_argument("game", type=Path, help="DST installation directory")
parser.add_argument("scenario", nargs="?", type=Path, help="Lua scenario appended to the private mod copy")
parser.add_argument("--save", type=Path, help="Serve a disposable copy of this cluster until Ctrl+C")
parser.add_argument("--export", type=Path, help="Save the passing scenario's cluster to a new directory")
parser.add_argument("--port", type=int, choices=range(10998, 11019), default=11008, metavar="LAN_PORT")
parser.add_argument("--package", type=Path, help="Use the Windows installer from this release archive")
parser.add_argument("--hub", action="store_true", help="Connect the isolated shard to a private local Hub for live co-play")
parser.add_argument("--default-settings", action="store_true", help="Load the released mod's normal first-run settings, including automatic companions")
parser.add_argument("--client-room", action="store_true", help="Name the private room for a Steam client and allow time to join")
parser.add_argument("--model-profile", type=Path, help="Opt in to using this game profile's real provider for model-dialogue.lua (synthetic characters only)")
args = parser.parse_args()
if bool(args.save) == bool(args.scenario) or (args.save and args.export):
    parser.error("provide either a Lua scenario (optionally with --export) or --save")
scenario = args.scenario.read_text(encoding="utf-8-sig") if args.scenario else ""
fixture_name = "none"
if args.scenario:
    header = re.fullmatch(r"-- @scenario hub=(true|false) fixture=(none|caves-scene|dialogue|workflow|banter|caves-relay) : .+",
                          scenario.partition("\n")[0])
    if not header:
        parser.error("scenario must start with a valid -- @scenario header")
    args.hub = args.hub or header[1] == "true"
    fixture_name = header[2]
cross_shard = fixture_name in {"caves-scene", "caves-relay"}
if args.model_profile and (not args.hub or fixture_name != "dialogue" or args.client_room):
    parser.error("--model-profile requires the isolated dialogue scenario")
repo = Path(__file__).resolve().parents[1]
server = args.game.resolve() / "bin64" / "dontstarve_dedicated_server_nullrenderer_x64.exe"
if not server.is_file():
    parser.error("DST dedicated server executable not found")
if args.export and args.export.exists():
    parser.error(f"Export target already exists: {args.export}")


def check_cluster(cluster):
    for rel in ("cluster.ini", "Master/server.ini"):
        if not (cluster / rel).is_file():
            raise SystemExit(f"Cluster is missing {rel}: {cluster}")
    sessions = cluster / "Master/save/session"
    if not any(p.is_file() and p.name.isdecimal() and p.stat().st_size for p in sessions.glob("*/*")):
        raise SystemExit(f"Cluster has no world snapshot: {sessions}")


class SceneModelFixture(BaseHTTPRequestHandler):
    """Local OpenAI-compatible fixture; answers only from the engine's scene."""

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        message = json.loads(request["messages"][-1]["content"])
        try:
            reply, directive = self.choose(message)
        except ValueError as exc:
            self.send_error(422, str(exc))
            return
        content = json.dumps({"reply": reply, "directive": directive}, ensure_ascii=False)
        response = json.dumps({"choices": [{"message": {"content": content}}]}).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(response)))
        self.end_headers()
        self.wfile.write(response)

    def choose(self, message):
        text = message.get("host_message", "")
        peer = message["world"]["companion"]
        if message["mode"] == "plan" and message["reason"] == "dawn":
            if (message["world"]["clock"]["phase"] != "day" or peer.get("supplies", {}).get("rocks") != 3
                    or peer.get("gear", {}).get("hands") != "spear" or peer.get("wetness") is None):
                raise ValueError("Unexpected planning scene")
            reply, directive = "", "mine"
        elif text == "你看我手里正拿着什么？":
            if (peer.get("supplies", {}).get("rocks") != 3 or peer.get("holding") != "spear"
                    or peer.get("nearby_teammate", {}).get("holding") != "torch"
                    or peer.get("landmark", {}).get("kind") != "firepit"
                    or peer.get("threat", {}).get("kind") != "hound"
                    or peer.get("threat", {}).get("target") != "teammate"
                    or peer.get("activity") != "autonomous"):
                print("Model fixture received an unexpected engine scene:", peer, flush=True)
                raise ValueError("Unexpected companion scene")
            # Even a provider that suggests following cannot opt in for the player.
            reply, directive = "你拿着火把。我有三块石头，手持长矛，火坑边有猎狗盯着你。", "follow"
        elif text == "那就一起行动，跟着我走。":
            reply, directive = "好，我跟上你。", "follow"
        elif text == "各自行动":
            reply, directive = "好，我去独立搜集物资。", "free"
        elif text == "洞穴里看得清吗？":
            if peer.get("location") != "洞穴" or peer.get("supplies", {}).get("rocks") != 3:
                raise ValueError("Missing live Caves scene")
            reply, directive = "这里是洞穴，我包里有三块石头。", "none"
        elif text == "查背包" and peer.get("location") == "洞穴" and peer.get("supplies", {}).get("rocks") == 3:
            reply, directive = "背包里就三块石头，先留着铺路吧。", "bag"
        else:
            raise ValueError("Unexpected scenario message")
        return reply, directive


class WorkflowModelFixture(SceneModelFixture):
    def choose(self, message):
        world = message["world"]
        peer = world["companion"]
        supplies = peer.get("supplies", {})
        structures = peer.get("camp_structures", [])
        if message["mode"] == "plan":
            if message["reason"] != "dawn":
                return "", "none"
            if (world["clock"]["phase"] == "day" and "treasurechest" in structures and "firepit" not in structures
                    and supplies.get("log", 0) >= 2 and supplies.get("rocks", 0) >= 12):
                return "木箱有了，咱们再搭个石火坑，今晚就有个亮堂地方。", "build:firepit"
        elif message.get("host_message") == "今天去哪儿？":
            landmarks = peer.get("nearby_landmarks", [])
            kinds = [e["kind"] for e in landmarks]
            if (kinds == ["pond", "rock2"] and landmarks[0]["distance"] < landmarks[1]["distance"]
                    and all(e["label"] for e in landmarks) and isinstance(peer.get("temperature"), int)
                    and "木头" in peer.get("bag_summary", "")):
                return "池塘先留给青蛙吧，那边的金矿更值得跑一趟。", "outing:propose:rock2"
        elif message.get("host_message") == "好呀，就去金矿那边" and peer.get("pending_proposal", {}).get("kind") == "rock2":
            return "说定了，我去金矿边等你。", "outing:accept"
        elif message.get("host_message") == "帮我弄 4 根木头" and "firepit" in structures:
            return "我给你凑齐四根，攒好了拿来。", "order:log:4"
        elif message["mode"] == "notice":
            return "", "none"
        print("Workflow model fixture received an unexpected scene:", message, flush=True)
        raise ValueError("Unexpected workflow scene")


class BanterModelFixture(SceneModelFixture):
    def choose(self, message):
        if message.get("mode") != "banter":
            return "", "none"
        speaker = message.get("speaker") or {}
        partner = message.get("partner") or {}
        if not speaker.get("name") or not partner.get("name"):
            raise ValueError("Missing speaker/partner snapshot in banter request")
        if not message.get("incoming_line"):
            return "你在砍树，我去附近看看石头。", "mine"
        if message.get("incoming_speaker") != partner.get("name"):
            raise ValueError("Unexpected incoming_speaker in banter reply")
        return "收到，我先把这边木头砍完。", "gather"


class CavesRelayCheck:
    """Drive the running Master Hub just as a WebUI client would."""

    def __init__(self, port, token):
        self.url = f"http://127.0.0.1:{port}"
        self.token = token
        self.chat = None

    def request(self, path, body=None):
        headers = {"Authorization": f"Bearer {self.token}", "Content-Type": "application/json"}
        data = json.dumps(body).encode("utf-8") if body is not None else None
        with urlopen(Request(self.url + path, data, headers), timeout=4) as response:
            return json.load(response)

    def poll(self):
        game, peer_id = "dont-starve-together", "round3-cave-partner"
        live = self.request(f"/api/live?game={game}")
        if not live["connected"]:
            return False
        state = live["observe"]["live_state"]
        cave_peers = [peer for peer in state["peers"] if peer["actor_id"] == peer_id]
        if [peer["location"] for peer in cave_peers] != ["洞穴"]:
            return False
        assert state["host"]["location"] == "洞穴", "Host snapshot stayed on the surface"
        events = live["events"]["events"]
        lines = {event["text"] for event in events if event["kind"] == "peer_chat" and event["actor_id"] == peer_id}
        if self.chat is None:
            # Wait for both earlier turns so the bag request does not supersede an in-flight reply.
            if "记下来啦：洞穴营地有三块石头" not in lines:
                return False
            self.chat = self.request("/api/live/chat", {
                "game": game, "peer_id": peer_id, "text": "查背包", "mode": "advice",
                "command_id": uuid.uuid4().hex, "session_id": live["observe"]["session_id"],
            })
            assert self.chat["command_status"] == "accepted", self.chat
            return False
        prefix = f"/adapters/{game}/coop/v1/"
        receipt = self.request(prefix + "receipts/" + self.chat["command_id"])
        if receipt["command_status"] == "accepted":
            return False
        assert receipt["command_status"] == "committed", receipt
        acks = [event for event in events if event["kind"] == "order_ack"
                and event["data"]["order_id"] == self.chat["order_id"]]
        if not acks:
            return False
        assert len(acks) == 1 and acks[0]["actor_id"] == peer_id, acks
        return {"这里是洞穴，我包里有三块石头。", "记下来啦：洞穴营地有三块石头",
                "背包里就三块石头，先留着铺路吧。"} <= lines


run = Path(tempfile.mkdtemp(prefix="sidekick-dst-check-"))
mod = args.game.resolve() / "mods" / ("sidekick-check-" + uuid.uuid4().hex[:12])
master = run / "Checks" / "Private" / "Master"
if args.save:
    check_cluster(args.save)
    shutil.copytree(args.save, master.parent)
else:
    master.mkdir(parents=True)
room_password = uuid.uuid4().hex[:12]
room_name = (args.save.name if args.save else "Sidekick Playtest " + run.name[-5:])
lan_port = args.port  # DST restricts LAN rooms to ports 10998..11018.
shards = f"shard_enabled = {str(cross_shard).lower()}\n"
if cross_shard:
    shards += (f"bind_ip = 127.0.0.1\nmaster_ip = 127.0.0.1\n"
               f"master_port = {11500 + lan_port - 11008}\ncluster_key = {room_password}\n")
(master.parent / "cluster.ini").write_text(
    f"[GAMEPLAY]\nmax_players = {4 if args.save else 1}\npause_when_empty = {'true' if args.save else 'false'}\n"
    "[NETWORK]\noffline_cluster = true\nlan_only_cluster = true\ncluster_name = " + room_name + "\ncluster_password = " + room_password +
    "\n[SHARD]\n" + shards, encoding="utf-8")
(master / "server.ini").write_text(
    f"[NETWORK]\nserver_port = {lan_port}\n[SHARD]\nis_master = true\n"
    f"[STEAM]\nmaster_server_port = {27016 + (lan_port - 11008) * 10}\n"
    f"authentication_port = {8766 + (lan_port - 11008) * 10}\n", encoding="utf-8")
(master / "worldgenoverride.lua").write_text(
    'return {override_enabled=true,preset="SURVIVAL_TOGETHER",overrides={world_size="small"}}', encoding="utf-8")
(master / "modoverrides.lua").write_text(
    'return {["' + mod.name + '"]={enabled=true' + ('' if args.default_settings else ',configuration_options={auto_summon=false}') + '}}', encoding="utf-8")
print("Server log:", master / "server_log.txt", flush=True)
if cross_shard:
    caves = master.parent / "Caves"
    caves.mkdir()
    (caves / "server.ini").write_text(
        f"[NETWORK]\nserver_port = {lan_port + 1 if lan_port < 11018 else lan_port - 1}\n"
        "[SHARD]\nis_master = false\nname = Caves\nid = 2\n"
        f"[STEAM]\nmaster_server_port = {27017 + (lan_port - 11008) * 10}\n"
        f"authentication_port = {8767 + (lan_port - 11008) * 10}\n", encoding="utf-8")
    (caves / "worldgenoverride.lua").write_text(
        'return {override_enabled=true,preset="DST_CAVE",overrides={world_size="small"}}', encoding="utf-8")
    shutil.copyfile(master / "modoverrides.lua", caves / "modoverrides.lua")
    print("Caves log:", caves / "server_log.txt", flush=True)
if args.client_room or args.save:
    # Only local test credentials; never print player authentication or Hub tokens.
    (run / "join.txt").write_text(f'{room_name}\nc_connect("127.0.0.1", {lan_port}, "{room_password}")\n', encoding="utf-8")
    print("Local client join details:", run / "join.txt", flush=True)
if args.package:
    unpack = run / "package"
    with zipfile.ZipFile(args.package) as archive:
        archive.extractall(unpack)
    isolated_game = run / "game"
    isolated_game.mkdir()
    subprocess.run(["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                    str(unpack / "install.ps1"), "-NonInteractive", "-GameDir", str(isolated_game)],
                   check=True, env={**os.environ, "USERPROFILE": str(run / "profile")})
    source = isolated_game / "mods/game-sidekick-dst"
else:
    source = repo / "adapters/dont-starve-together/mod/game-sidekick-dst"
shutil.copytree(source, mod)
srv = model_fixture = caves_relay = None
try:
    bridge_cfg = "return {enabled=false}"
    if args.hub:
        sys.path.insert(0, str(unpack if args.package else repo))
        from webui.server import WebUIState, create_server, parse_env_file
        profile = run / "Together"
        profile.mkdir()
        if args.model_profile:
            from hub.llm import validate_model_base_url
            settings = WebUIState(together_dir=args.model_profile, game="dont-starve-together")
            cfg = settings.read_config()
            keyfile = settings.env_path(cfg)
            env = parse_env_file(keyfile)
            if not cfg.get("CoopUseModel") or not (env.get("DEEPSEEK_BASE_URL") or env.get("OPENAI_BASE_URL")
                                                 or env.get("OPENAI_API_KEY") or env.get("DEEPSEEK_API_KEY")):
                parser.error("此饥荒配置没有启用并设置模型服务；未发送请求。")
            _, local = validate_model_base_url(env.get("DEEPSEEK_BASE_URL") or env.get("OPENAI_BASE_URL") or "https://api.deepseek.com", cfg["ModelApiMode"])
            if not local and not (env.get("OPENAI_API_KEY") or env.get("DEEPSEEK_API_KEY")):
                parser.error("该远程模型未配置密钥；未发送请求。")
            # Keep real keys in place; test history, characters and budget are isolated.
            (profile / "config.json").write_text(json.dumps({"Model":cfg["Model"], "ModelApiMode":cfg["ModelApiMode"],
                "CoopMaxModelCallsPerDay":min(4, int(cfg.get("CoopMaxModelCallsPerDay", 4))),
                "ApiKeyFile":str(keyfile.resolve())}), encoding="utf-8")
            scenario = "local SIDEKICK_LIVE_MODEL = true\n" + scenario
        elif fixture_name != "none":
            fixture = {"caves-scene": SceneModelFixture, "dialogue": SceneModelFixture, "caves-relay": SceneModelFixture,
                       "workflow": WorkflowModelFixture, "banter": BanterModelFixture}[fixture_name]
            model_fixture = ThreadingHTTPServer(("127.0.0.1", 0), fixture)
            threading.Thread(target=model_fixture.serve_forever, daemon=True).start()
            (profile / ".env").write_text(f"DEEPSEEK_BASE_URL=http://127.0.0.1:{model_fixture.server_port}\n",
                                          encoding="utf-8")
        if not args.model_profile and not args.default_settings:
            hub_cfg = {"CoopAutoSummon": False, "CoopUseModel": model_fixture is not None}
            if fixture_name == "banter":
                hub_cfg["CoopPeerBanter"] = True
                hub_cfg["CoopPeerBanterIntervalSeconds"] = 2
            (profile / "config.json").write_text(json.dumps(hub_cfg), encoding="utf-8")
        srv, state = create_server(port=0, together_dir=profile, game="dont-starve-together")
        port, token = srv.server_port, uuid.uuid4().hex
        connection = run / "connection.json"
        connection.write_text(json.dumps({"game_id":"dont-starve-together", "protocol":"coop-bridge/v1",
                              "url":f"http://127.0.0.1:{port}/adapters/dont-starve-together","token":token}), encoding="utf-8")
        state.connection_files["dont-starve-together"] = connection
        threading.Thread(target=srv.serve_forever, daemon=True).start()
        if fixture_name == "caves-relay":
            caves_relay = CavesRelayCheck(port, token)
        bridge_cfg = f'return {{enabled=true,host="127.0.0.1",port={port},token="{token}"}}'
        print("Private connection:", connection, flush=True)
    (mod / "scripts/sidekick/bridge_config.lua").write_text(bridge_cfg, encoding="utf-8")
    if scenario:
        with (mod / "modmain.lua").open("a", encoding="utf-8") as f:
            f.write("\n" + scenario + "\n")
    def run_shard(attempt):
        running = []
        def start(shard, path):
            console = path.open("wb")
            proc = subprocess.Popen([str(server), "-persistent_storage_root", str(run), "-conf_dir", "Checks",
                                     "-cluster", "Private", "-shard", shard, "-console"], cwd=server.parent,
                                    stdin=subprocess.PIPE, stdout=console, stderr=subprocess.STDOUT,
                                    creationflags=subprocess.CREATE_NO_WINDOW)
            running.append((proc, console, path))

        save_world = False
        try:
            start("Master", run / f"console-{attempt}.log")
            if cross_shard:
                start("Caves", run / "console-caves.log")
            deadline = time.monotonic() + (float("inf") if args.save else 900 if args.client_room else 300 if args.hub else 150)
            while time.monotonic() < deadline:
                outputs = []
                for proc, _, path in running:
                    output = path.read_text(encoding="utf-8", errors="replace")
                    if "LUA ERROR" in output or "stack traceback" in output or proc.poll() is not None:
                        raise SystemExit(output[-3500:] or f"{path} exited before logging")
                    outputs.append(output)
                relay_passed = caves_relay is None or caves_relay.poll()
                if relay_passed and all("[SIDEKICK_SCENARIO_PASS]" in output for output in outputs):
                    if caves_relay:
                        print("Hub verified the Caves snapshot, committed WebUI receipt and relayed replies.")
                    for output in outputs:
                        print(next(line for line in output.splitlines() if "[SIDEKICK_SCENARIO_PASS]" in line))
                    save_world = bool(args.export)
                    return False
                if "[SIDEKICK_SCENARIO_RELOAD]" in outputs[0]:
                    if attempt > 1:
                        raise SystemExit("Scenario was not restored from save")
                    save_world = True
                    return True
                time.sleep(0.75)
            else:
                raise SystemExit("Timed out: " + "\n".join(output[-1500:] for output in outputs))
        finally:
            for proc, console, path in reversed(running):
                try:
                    if proc.poll() is None:
                        try:
                            proc.stdin.write(b"c_shutdown(true)\n" if save_world else b"c_shutdown(false)\n")
                            proc.stdin.flush()
                            proc.wait(timeout=25 if save_world else 8)
                        except (BrokenPipeError, subprocess.TimeoutExpired):
                            proc.kill()
                            proc.wait()
                    if save_world:
                        output = path.read_text(encoding="utf-8", errors="replace")
                        if proc.returncode or "LUA ERROR" in output or "stack traceback" in output:
                            raise SystemExit("Shard did not save cleanly: " + output[-3500:])
                finally:
                    proc.stdin.close()
                    console.close()
            if save_world:
                check_cluster(master.parent)
    if run_shard(1):
        run_shard(2)
    if args.export:
        shutil.copytree(master.parent, args.export, ignore=shutil.ignore_patterns("*.txt", "*.log"))
        for shard in ("Master", "Caves") if cross_shard else ("Master",):
            (args.export / shard / "modoverrides.lua").write_text(
                'return {["game-sidekick-dst"]={enabled=true,configuration_options={auto_summon=false}}}\n', encoding="utf-8")
        cfg = args.export / "cluster.ini"
        cfg.write_text(cfg.read_text(encoding="utf-8").replace("max_players = 1", "max_players = 4")
                       .replace("pause_when_empty = false", "pause_when_empty = true")
                       .replace(room_name, args.export.name).replace("cluster_password = " + room_password, "cluster_password ="),
                       encoding="utf-8")
        print("Exported cluster:", args.export, flush=True)
except KeyboardInterrupt:
    if not args.save:
        raise
finally:
    for http_server in (srv, model_fixture):
        if http_server:
            http_server.shutdown()
            http_server.server_close()
    shutil.rmtree(mod)
