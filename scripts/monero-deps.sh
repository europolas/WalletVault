#!/usr/bin/env bash
# Run from the repository root in MSYS2 UCRT64. Keep the runner's own
# OpenSSL and Boost installations intact for CMake and other tools.
set -euo pipefail
dest=local/monero-deps
mkdir -p "$dest"
stage=$(mktemp -d "$dest/stage.XXXXXXXX")
trap 'rm -rf "$stage"' EXIT

extract_package() {
    local package="mingw-w64-ucrt-x86_64-$1-any.pkg.tar.zst"
    local file="$dest/$package"
    if [[ ! -f "$file" ]]; then
        curl -fsSL --retry 4 "https://repo.msys2.org/mingw/ucrt64/$package" -o "$stage/$package"
        mv "$stage/$package" "$file"
    fi
    printf '%s  %s\n' "$2" "$file" | sha256sum --check
    tar --zstd -xf "$file" -C "$stage" ucrt64
}

extract_package boost-1.92.0-5      03f93157434639defe003867e80846213ca47bbd40a145bc08a6ec4b4c6f532f
extract_package boost-libs-1.92.0-5 5fe9b320ced5f8bcc2c72a32e9ebb7ace380723a3af133be354b3163a5764a96
extract_package openssl-3.6.5-1     773e021ebad83f14b5c103db467411e8ff064663e1c7e7f730e2be72f4117064
# This static library was compiled against the OpenSSL package above.
# Newer MSYS2 builds use OpenSSL 4-only SSL_set1_dnsname / SSL_set1_ipaddr.
extract_package unbound-1.26.2-1    6b5418fd14b2f2de3bd2689880321c978ef721972294adfc0ee2baf903a10a56
rm -rf "$dest/ucrt64"
mv "$stage/ucrt64" "$dest/ucrt64"
