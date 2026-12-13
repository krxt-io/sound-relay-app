#!/bin/sh
set -eu
umask 022

case "$(uname -s):$(uname -m)" in
    Linux:x86_64) ;;
    *) printf '%s\n' 'This installer requires 64-bit x86 Linux.' >&2; exit 1 ;;
esac

if [ "$(id -u)" -eq 0 ]; then
    printf '%s\n' 'Run this installer as your desktop user.' >&2
    exit 1
fi

data_home=${XDG_DATA_HOME:-"$HOME/.local/share"}
app="$data_home/sound-relay"
bin="$HOME/.local/bin"
digest='@PAYLOAD_SHA256@'
release="$app/releases/@RELEASE_VERSION@-$(printf '%s' "$digest" | cut -c1-12)"
launcher="$bin/sound-relay"
mkdir -p -- "$app/releases" "$bin"

if [ -e "$launcher" ] || [ -L "$launcher" ]; then
    case "$(readlink -- "$launcher" 2>/dev/null || true)" in
        "$app/releases/"*/SoundRelay) ;;
        *) printf '%s\n' "An existing command at $launcher needs to be moved before installing." >&2; exit 1 ;;
    esac
fi

stage=$(mktemp -d "$app/.install.XXXXXXXX")
link_stage=$(mktemp -d "$bin/.sound-relay.XXXXXXXX")
trap 'rm -rf -- "$stage" "$link_stage"' EXIT
trap 'exit 1' HUP INT TERM

payload=$(awk '/^__SOUND_RELAY_PAYLOAD__$/ {print NR + 1; exit}' "$0")
[ -n "$payload" ] || { printf '%s\n' 'Installer payload is missing.' >&2; exit 1; }
tail -n "+$payload" -- "$0" > "$stage/sound-relay.tar.gz"
if ! printf '%s  %s\n' "$digest" "$stage/sound-relay.tar.gz" | sha256sum --check --status -; then
    printf '%s\n' 'The installer archive failed its SHA-256 check.' >&2
    exit 1
fi

if [ ! -x "$release/SoundRelay" ]; then
    mkdir -- "$stage/app"
    tar -xzf "$stage/sound-relay.tar.gz" -C "$stage/app" --no-same-owner --no-same-permissions --strip-components=1
    test -x "$stage/app/SoundRelay"
    if ! mv -T -- "$stage/app" "$release"; then test -x "$release/SoundRelay"; fi
fi

ln -s -- "$release/SoundRelay" "$link_stage/sound-relay"
mv -Tf -- "$link_stage/sound-relay" "$launcher"
printf 'Sound Relay is installed. Run "%s".\n' "$launcher"
exit 0
__SOUND_RELAY_PAYLOAD__
