"""Check release references against each component's version source."""
from __future__ import annotations

import ast
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SEMVER = r"\d+\.\d+\.\d+"
CODE_VERSION = re.compile(rf"""(?<![\w.])(?:v(?={SEMVER})|(?<=[\"']))({SEMVER})(?![\w.])""")
DOC_VERSION = re.compile(rf"(?<![\w.])v({SEMVER})(?![\w.])")
SOURCES = {
    "stardew-valley": "adapters/stardew-valley/mod/Together/manifest.json",
    "dont-starve-together": "adapters/dont-starve-together/mod/game-sidekick-dst/modinfo.lua",
    "minecraft": "adapters/minecraft/package.json",
    "sdk": "sdk/python/game_sidekick.py",
}


def read(path: str | Path) -> str:
    return (ROOT / path).read_text(encoding="utf-8-sig")


def main() -> int:
    sdk = ast.parse(read(SOURCES["sdk"]))
    sdk_version = next(ast.literal_eval(node.value) for node in sdk.body if isinstance(node, ast.Assign)
                       and any(isinstance(t, ast.Name) and t.id == "__version__" for t in node.targets))
    versions = {
        "stardew-valley": json.loads(read(SOURCES["stardew-valley"]))["Version"],
        "dont-starve-together": re.search(r'^\s*version\s*=\s*"([^"]+)"', read(SOURCES["dont-starve-together"]), re.M)[1],
        "minecraft": json.loads(read(SOURCES["minecraft"]))["version"],
        "sdk": sdk_version,
    }
    errors = []
    for game, version in versions.items():
        if not re.fullmatch(SEMVER, version):
            errors.append(f"{SOURCES[game]}: invalid version {version!r}")

    for file in ("README.md", "README.en.md", "docs/developers.md", "llms.txt"):
        for n, line in enumerate(read(file).splitlines(), 1):
            # The cross-game docs label release versions with v; game/runtime versions have no v.
            names = list(re.finditer(r"stardew valley|星露谷|don't starve together|饥荒|game.?sidekick[- ]dst|\bminecraft\b|我的世界|\bsdk\b|\bmcp\b",
                                     line, re.I))
            for match in DOC_VERSION.finditer(line):
                preceding = [name for name in names if name.end() <= match.start()]
                if not preceding:
                    continue
                name = preceding[-1][0].lower()
                game = ("stardew-valley" if name in ("stardew valley", "星露谷") else
                        "minecraft" if name in ("minecraft", "我的世界") else
                        "sdk" if name in ("sdk", "mcp") else "dont-starve-together")
                if match[1] != versions[game]:
                    errors.append(f"{file}:{n}: expected {game} {versions[game]}, found {match[1]}")

    guides = {
        "docs/stardew-coop-guide.md": "stardew-valley",
        "docs/dst-coop-guide.md": "dont-starve-together",
        "docs/dst-development-plan.md": "dont-starve-together",
        "docs/minecraft-coop-guide.md": "minecraft",
        "adapters/minecraft/README.md": "minecraft",
    }
    for file, game in guides.items():
        for n, line in enumerate(read(file).splitlines(), 1):
            values = DOC_VERSION.findall(line)
            if line.startswith(("#", "当前版本")):
                values = re.findall(rf"(?<![\d.])({SEMVER})(?![\d.])", line)
            for value in values:
                if value != versions[game]:
                    errors.append(f"{file}:{n}: expected {game} {versions[game]}, found {value}")

    lock = json.loads(read("adapters/minecraft/package-lock.json"))
    if lock["version"] != versions["minecraft"] or lock["packages"][""]["version"] != versions["minecraft"]:
        errors.append("adapters/minecraft/package-lock.json: regenerate for the current package.json version")

    for directory in ("hub", "webui", "sdk", "scripts", "protocol", "examples", "adapters/dont-starve-together", "adapters/minecraft"):
        for file in (ROOT / directory).rglob("*"):
            relative = file.relative_to(ROOT).as_posix()
            if (file.suffix not in (".py", ".js", ".lua", ".ps1", ".sh", ".bat", ".html")
                    or relative in SOURCES.values() or file.resolve() == Path(__file__).resolve()
                    or "node_modules" in file.parts):
                continue
            for n, line in enumerate(read(file).splitlines(), 1):
                for match in CODE_VERSION.finditer(line):
                    errors.append(f"{relative}:{n}: read component version from its source instead of hardcoding {match[1]}")

    if errors:
        print("\n".join(errors))
        return 1
    for game, version in versions.items():
        print(f"PASS {game}: {version}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
