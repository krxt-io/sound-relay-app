#!/bin/sh
set -eu

export GNUPGHOME=/signing
cd "$1"
fingerprint=$2
repo-add --sign --key "$fingerprint" sound-relay.db.tar.gz ./*.pkg.tar.zst

# Publish regular files so static hosts do not need to preserve Arch's database symlinks.
for suffix in db db.sig files files.sig; do
    cp -L "sound-relay.$suffix" "sound-relay.$suffix.file"
    mv -f "sound-relay.$suffix.file" "sound-relay.$suffix"
done
