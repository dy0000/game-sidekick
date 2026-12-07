"""Run the push Hub without starting WebUI or a game."""
import argparse
from http.server import ThreadingHTTPServer
from pathlib import Path

from .games import dont_starve_together
from .http_server import ConfigFiles, standalone_handler
from .push_bridge import PushAdapterBridge

GAMES = {dont_starve_together.GAME_ID: dont_starve_together}


def main() -> None:
    parser = argparse.ArgumentParser(description="Game Sidekick standalone push Hub")
    parser.add_argument("--game", required=True, choices=GAMES)
    parser.add_argument("--port", type=int, default=6199)
    parser.add_argument("--config-dir", type=Path)
    args = parser.parse_args()
    profile = GAMES[args.game]
    connection = profile.connection_path()
    directory = (args.config_dir or connection.with_suffix("")).expanduser().resolve()
    files = ConfigFiles(profile.config_defaults())
    bridge = PushAdapterBridge(
        profile=profile, version=lambda: profile.installed_version(connection), data_dir=directory / "data",
        config_loader=lambda: files.load(directory),
        auto_summon_setter=lambda enabled: files.persist_auto_summon(directory, enabled),
    )
    with ThreadingHTTPServer(("127.0.0.1", args.port), standalone_handler(bridge, connection)) as server:
        print(f"Game Sidekick Hub ({args.game}): http://127.0.0.1:{server.server_port}", flush=True)
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            pass
        finally:
            bridge.close()


if __name__ == "__main__":
    main()
