# Reference Pluggable Memory Provider (Python + SQLite)

The shared memory service for Stardew Valley, Don't Starve Together, and Minecraft. It uses `memory-provider/v1` with SQLite and requires Python 3.10 or later, with no third-party packages.

## Run

```bash
python server.py
```

In a release package, run `start-memory.bat` or `bash start-memory.sh` from the package root. Run one service for all three games. By default it listens on `127.0.0.1:6191` and stores `memory.db` and a generated `token.txt` in `~/.game-sidekick/shared-memory`. It reuses the token on restart. Use `--host`, `--port`, `--db`, and `--token` to override the defaults.

## Connect each game

In the WebUI, select each game and enable **这个人格的游玩记忆在所有游戏共享** under **人格与记忆**. Use the same persona name in every game that should share. The WebUI checks connectivity without starting the service. The switch is off by default. Equivalent settings in each game's `config.json`:

```json
{
  "CoopRemember": true,
  "CoopPersona": "小鲸",
  "CoopSharedMemory": true,
  "CoopMemoryProvider": "hybrid",
  "CoopMemoryEndpoint": "http://127.0.0.1:6191",
  "CoopMemoryTokenFile": "~/.game-sidekick/shared-memory/token.txt"
}
```

`hybrid` keeps local copies and mirrors new writes; `http` stores everything in the service. Local-only and disabled modes do not share. Turning off the switch takes effect at the service on the namespace's next request, without deleting anything. Forgetting removes matches from every currently joined namespace in the service; other games' local copies in `hybrid` mode are stored separately.

## Test

```bash
python -m unittest test_memory_server.py -v
```
