"""Run the plain Lua tests locally with lupa's Lua 5.1 runtime."""

from pathlib import Path

from lupa.lua51 import LuaRuntime


path = Path(__file__).resolve().with_name("run.lua")
lua = LuaRuntime()
compile_lua = lua.eval("function(text, name) local chunk, err = loadstring(text, name); assert(chunk, err) end")
repo = path.parents[3]
mod = path.parents[1] / "mod" / "game-sidekick-dst"
for source in [*mod.rglob("*.lua"), *(repo / "scripts" / "dst-scenarios").rglob("*.lua")]:
    compile_lua(source.read_text(encoding="utf-8-sig"), f"@{source.as_posix()}")
lua.globals().arg = lua.table_from({0: path.as_posix()})
lua.execute(path.read_text(encoding="utf-8"), name=f"@{path.as_posix()}")
