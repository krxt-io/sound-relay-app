#!/bin/sh
set -eu

if [ "$(uname -s):$(uname -m)" != Linux:x86_64 ]; then
    printf '%s\n' 'This package repository is for Linux x86_64.' >&2
    exit 1
fi
if [ "$(id -u)" -ne 0 ]; then
    printf '%s\n' 'Run this setup with sudo.' >&2
    exit 1
fi

origin='@ORIGIN@/packages'
key_hash='@KEY_HASH@'
fingerprint='@KEY_FPR@'
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
curl -fsSL --proto '=https' "$origin/signing-key.asc" -o "$stage/key.asc"
printf '%s  %s\n' "$key_hash" "$stage/key.asc" | sha256sum --check --status -

if command -v apt-get >/dev/null 2>&1; then
    install -d -m 0755 /etc/apt/keyrings
    install -m 0644 "$stage/key.asc" /etc/apt/keyrings/sound-relay.asc
    cat > "$stage/sound-relay.sources" <<EOF
Types: deb
URIs: $origin/apt
Suites: stable
Components: main
Architectures: amd64
Signed-By: /etc/apt/keyrings/sound-relay.asc
EOF
    install -m 0644 "$stage/sound-relay.sources" /etc/apt/sources.list.d/sound-relay.sources
    apt-get update -o Dir::Etc::sourcelist=/etc/apt/sources.list.d/sound-relay.sources \
        -o Dir::Etc::sourceparts=- -o APT::Get::List-Cleanup=false
    printf '%s\n' 'Download with apt download sound-relay'
elif command -v dnf >/dev/null 2>&1; then
    install -d -m 0755 /etc/pki/rpm-gpg /etc/yum.repos.d
    install -m 0644 "$stage/key.asc" /etc/pki/rpm-gpg/RPM-GPG-KEY-sound-relay
    cat > "$stage/sound-relay.repo" <<EOF
[sound-relay]
name=Sound Relay
baseurl=$origin/fedora/x86_64
enabled=1
gpgcheck=1
repo_gpgcheck=1
gpgkey=file:///etc/pki/rpm-gpg/RPM-GPG-KEY-sound-relay
includepkgs=sound_relay
skip_if_unavailable=1
EOF
    install -m 0644 "$stage/sound-relay.repo" /etc/yum.repos.d/sound-relay.repo
    printf '%s\n' 'Download with dnf download sound_relay'
elif command -v pacman >/dev/null 2>&1; then
    pacman-key --init
    pacman-key --add "$stage/key.asc"
    pacman-key --lsign-key "$fingerprint"
    cat > "$stage/sound-relay.conf" <<EOF
[sound-relay]
SigLevel = Required
Server = $origin/arch/x86_64
Usage = Search Install
EOF
    install -m 0644 "$stage/sound-relay.conf" /etc/pacman.d/sound-relay.conf
    entry='Include = /etc/pacman.d/sound-relay.conf'
    if ! grep -Fxq "$entry" /etc/pacman.conf; then
        printf '\n%s\n' "$entry" >> /etc/pacman.conf
    fi
    printf '[options]\nArchitecture = auto\n' > "$stage/pacman.conf"
    sed '/^Usage = /d' "$stage/sound-relay.conf" >> "$stage/pacman.conf"
    pacman --config "$stage/pacman.conf" -Sy
    printf '%s\n' 'Download with sudo pacman -Sw sound-relay'
else
    printf '%s\n' 'Use the portable Sound Relay installer on this distribution.' >&2
    exit 1
fi
