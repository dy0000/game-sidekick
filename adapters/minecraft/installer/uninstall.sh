#!/usr/bin/env bash
set -euo pipefail

interactive=true
purge=false
for arg in "$@"; do
  case "$arg" in
    --non-interactive) interactive=false ;;
    --purge) purge=true ;;
    *) echo 'Usage: uninstall.sh [--non-interactive] [--purge]' >&2; exit 1 ;;
  esac
done

config="$HOME/.game-sidekick/minecraft"
if "$interactive" && ! "$purge" && [[ -t 0 && -d "$config" ]]; then
  if read -rp "Remove adapter configuration and memory at $config? [y/N] " answer; then
    case "$answer" in y|Y|yes|YES) purge=true ;; esac
  fi
fi
rm -f -- "$HOME/.game-sidekick/minecraft-sidekick.json"
if "$purge"; then
  rm -rf -- "$config"
fi
echo 'Minecraft Sidekick registration removed.'
