# Reference Pluggable Memory Provider (Python + SQLite)

Zero third-party dependencies (`sqlite3` + `http.server` from Python stdlib). Implements [`memory-provider/v1`](../../protocol/memory-provider-v1.schema.json) so you can plug in SQLite or swap in Mem0 / Qdrant / Chroma / your own database in minutes.

## Run

```bash
python server.py --host 127.0.0.1 --port 6191 --db sidekick_memory.db --token your-local-token
```

## Connect Stardew Valley Adapter (`config.json`)

```json
{
  "CoopRemember": true,
  "CoopMemoryProvider": "hybrid",
  "CoopMemoryEndpoint": "http://127.0.0.1:6191",
  "CoopMemoryTokenFile": "memory-token.txt"
}
```

- **`local_json`** (default): Zero external services required.
- **`hybrid`** (recommended when plugging external memory): Writes locally first for 100% offline durability, mirrors asynchronously to your HTTP memory service, and merges external recall (gracefully falling back to local JSON if the server is offline).
- **`http`**: Pure external memory backend.
- **`none`**: Stateless mode.

## Test

```bash
python -m unittest test_memory_server.py -v
```
