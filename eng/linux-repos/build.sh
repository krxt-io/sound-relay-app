#!/bin/sh
set -eu

version=$1
origin=$2
case "$version" in ''|*[!0-9.]*) exit 2;; esac
case "$origin" in https://*) ;; *) exit 2;; esac

export GNUPGHOME=/signing
chmod 700 "$GNUPGHOME"
if ! gpg --batch --list-secret-keys 'Sound Relay Package Signing' >/dev/null 2>&1; then
    gpg --batch --pinentry-mode loopback --passphrase '' \
        --quick-gen-key 'Sound Relay Package Signing' rsa3072 sign 2y
fi
fingerprint=$(gpg --batch --with-colons --list-secret-keys 'Sound Relay Package Signing' | awk -F: '/^fpr:/ { print $10; exit }')
[ -n "$fingerprint" ]

cd /work
archive="Sound-Relay-v$version-Linux-x64.tar.gz"
sha256sum -c "$archive.sha256"
mkdir -p release/fedora/x86_64 release/arch/x86_64 release/apt/pool/main/s/sound-relay \
    release/apt/dists/stable/main/binary-amd64
gpg --batch --armor --export "$fingerprint" > release/signing-key.asc
printf '%s\n' "$fingerprint" > release/signing-fingerprint.txt
key_digest=$(sha256sum release/signing-key.asc | cut -d' ' -f1)
sed -e "s|@ORIGIN@|$origin|g" -e "s/@KEY_HASH@/$key_digest/g" -e "s/@KEY_FPR@/$fingerprint/g" \
    setup.sh > release/setup.sh

stage=$(mktemp -d /work/native-release.XXXXXX)
trap 'rm -rf -- "$stage"' EXIT
mkdir -p "$stage/app/opt/sound-relay" "$stage/app/usr/bin" "$stage/app/usr/share/applications" \
    "$stage/app/usr/share/pixmaps" "$stage/rpm/SOURCES"
tar -xzf "$archive" -C "$stage/app/opt/sound-relay" --strip-components=1
ln -s /opt/sound-relay/SoundRelay "$stage/app/usr/bin/sound-relay"
install -m 644 sound-relay.desktop "$stage/app/usr/share/applications/"
install -m 644 sound-relay.png "$stage/app/usr/share/pixmaps/"

cp "$archive" sound-relay.desktop sound-relay.png "$stage/rpm/SOURCES/"
rpmbuild --define "_topdir $stage/rpm" --define "app_version $version" -bb sound-relay.spec
rpm=$(find "$stage/rpm/RPMS/x86_64" -maxdepth 1 -name '*.rpm')
rpmsign --define "_gpg_name $fingerprint" --define "__gpg /usr/bin/gpg" --addsign "$rpm"
cp "$rpm" release/fedora/x86_64/
createrepo_c release/fedora/x86_64
gpg --batch --local-user "$fingerprint" --armor --detach-sign release/fedora/x86_64/repodata/repomd.xml

mkdir "$stage/app/DEBIAN"
cat > "$stage/app/DEBIAN/control" <<EOF
Package: sound-relay
Version: $version-1
Section: sound
Priority: optional
Architecture: amd64
Maintainer: Sound Relay
Depends: libc6, libgcc-s1, libstdc++6, ca-certificates, tzdata, libbrotli1, libx11-6, libxext6, libxrender1, libxi6, libice6, libsm6, libfontconfig1, libicu78 | libicu77 | libicu76 | libicu75 | libicu74 | libicu72 | libicu70, libssl3t64 | libssl3, libgssapi-krb5-2, zlib1g
Recommends: pulseaudio-utils, openssh-client
Description: Share and route desktop audio
 Share browser-tab or system audio online, or mirror local audio to several
 outputs. The .NET runtime is included.
EOF
dpkg-deb --root-owner-group --build "$stage/app" "release/apt/pool/main/s/sound-relay/sound-relay_${version}-1_amd64.deb"
rm -- "$stage/app/DEBIAN/control"
rmdir -- "$stage/app/DEBIAN"
(
    cd release/apt
    packages=dists/stable/main/binary-amd64/Packages
    apt-ftparchive packages pool > "$packages"
    gzip -nk "$packages"
    apt-ftparchive -o APT::FTPArchive::Release::Origin='Sound Relay' \
        -o APT::FTPArchive::Release::Label='Sound Relay' \
        -o APT::FTPArchive::Release::Suite=stable -o APT::FTPArchive::Release::Codename=stable \
        -o APT::FTPArchive::Release::Architectures=amd64 -o APT::FTPArchive::Release::Components=main \
        release dists/stable > "$stage/Release"
    mv "$stage/Release" dists/stable/Release
    gpg --batch --local-user "$fingerprint" --clearsign --output dists/stable/InRelease dists/stable/Release
    gpg --batch --local-user "$fingerprint" --armor --detach-sign dists/stable/Release
)

installed_size=$(du -sb "$stage/app" | cut -f1)
cat > "$stage/app/.PKGINFO" <<EOF
pkgname = sound-relay
pkgbase = sound-relay
pkgver = $version-1
pkgdesc = Share and route desktop audio
xdata = pkgtype=pkg
builddate = $(date +%s)
packager = Sound Relay
size = $installed_size
arch = x86_64
license = MIT
depend = glibc
depend = gcc-libs
depend = ca-certificates
depend = tzdata
depend = libx11
depend = libxext
depend = libxrender
depend = libxi
depend = libice
depend = libsm
depend = fontconfig
depend = icu
depend = openssl
depend = krb5
depend = zlib
optdepend = libpulse: system capture and local playback tools
optdepend = openssh: backup online sharing
EOF
arch="release/arch/x86_64/sound-relay-$version-1-x86_64.pkg.tar.zst"
bsdtar --uid 0 --gid 0 -c -f - -C "$stage/app" .PKGINFO opt usr | zstd -q -9 -o "$arch"
gpg --batch --local-user "$fingerprint" --detach-sign "$arch"
printf 'Package signing key %s\n' "$fingerprint"
