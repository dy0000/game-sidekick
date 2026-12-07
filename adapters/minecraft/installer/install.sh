#!/usr/bin/env bash
set -euo pipefail

case "$#:${1-}" in
  0: | 1:--non-interactive) ;;
  *) echo 'Usage: install.sh [--non-interactive]' >&2; exit 1 ;;
esac
if ! command -v node >/dev/null || ! node -e 'const [major, minor] = process.versions.node.split(".").map(Number); process.exit(major > 20 || major === 20 && minor >= 12 ? 0 : 1)'; then
  echo 'Install Node.js 20.12 or newer first.' >&2
  exit 1
fi

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
adapter="$here/adapters/minecraft"
[[ -f "$adapter/package.json" ]] || adapter="$here/.."
(cd "$adapter" && npm install --omit=dev --no-package-lock)

umask 077
config="$HOME/.game-sidekick/minecraft"
mkdir -p -- "$config"
if [[ $# == 0 && -t 0 && ! -e "$config/.env" ]]; then
  if read -rsp 'Optional DeepSeek API key (Enter for offline mode): ' key; then
    printf '\n'
    if [[ -n "$key" ]]; then
      if [[ ! "$key" =~ ^[a-zA-Z0-9._:/+=-]+$ ]]; then
        echo 'Enter a single API key without spaces or quotes.' >&2
        exit 1
      fi
      printf 'DEEPSEEK_API_KEY=%s\n' "$key" > "$config/.env"
    fi
  fi
fi
printf 'Minecraft Sidekick is installed. Config: %s\n' "$config"
