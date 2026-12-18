#!/bin/sh
# Optional host-side setup. The container never receives the user's Codex config.
set -eu
umask 077
cd "$(dirname "$0")"
home=${CODEX_HOME:-"$HOME/.codex"}
case "$home" in
    /*) ;;
    *) echo "Use an absolute CODEX_HOME path." >&2; exit 2 ;;
esac
mode=${1:-desktop}
case "$mode" in
    desktop) file="$home/config.toml" ;;
    cli) file="$home/gigabridge.config.toml" ;;
    *) echo "Usage: sh connect-codex.sh [desktop|cli]" >&2; exit 2 ;;
esac
if [ "$#" -gt 1 ] || [ -L "$file" ] || { [ -e "$file" ] && [ ! -f "$file" ]; }; then
    echo "Expected a regular Codex config file and at most one argument." >&2
    exit 2
fi

docker compose exec -T bridge gigabridge health >/dev/null
set --
if [ "$mode" = cli ]; then
    set -- --cli
elif [ ! -s "$file" ]; then
    set -- --default
fi
settings=$(docker compose exec -T bridge gigabridge config "$@")
case "$settings" in
    *'[model_providers.gigachat-4-708b]'*) ;;
    *) echo "Missing GigaBridge configuration." >&2; exit 1 ;;
esac

mkdir -p "$home"
if [ ! -e "$file" ]; then
    # Never overwrite a config that appeared during startup.
    (set -C; printf '%s\n' "$settings" > "$file")
else
    if [ ! -r "$file" ] || [ ! -w "$file" ]; then
        echo "Cannot read or update $file." >&2
        exit 1
    fi
    case "$(cat "$file")" in
        *"$settings"*)
            chmod go-rwx "$file"
            echo "GigaBridge is already configured."
            exit 0 ;;
    esac
    if [ -s "$file" ] && { [ "$mode" = cli ] || grep -Fq 'gigachat-4-708b' "$file"; }; then
        echo "Existing settings left unchanged. Compare $file with this command:" >&2
        echo "docker compose exec bridge gigabridge config $*" >&2
        exit 1
    fi
    backup=$(mktemp "$file.before-gigabridge.XXXXXX")
    cat "$file" > "$backup"
    echo "Private backup: $backup"
    if ! cmp -s "$file" "$backup"; then
        echo "Settings changed during setup. Try again after Codex finishes saving." >&2
        exit 1
    fi
    # umask only protects new files. Restrict an existing config before adding the private URL.
    chmod go-rwx "$file"
    printf '\n%s\n' "$settings" >> "$file"
fi
echo "Configured GigaBridge in $file"
if [ "$mode" = cli ]; then
    echo "Start Codex with: codex --profile gigabridge"
else
    echo "Select GigaChat 4 708B in Codex. Finish active tasks before restarting the app."
fi
