#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
source_dir="${1:-local/monero-official-src}"
build_dir="${2:-local/monero-official-build}"
pin=85f036ba7019cd36f08e8a38a27c37ea7b522618
if [[ ! -d "$source_dir" ]]; then
  git clone --branch v0.18.5.4 --recurse-submodules https://github.com/monero-project/monero.git "$source_dir"
fi
[[ "$(git -C "$source_dir" rev-parse HEAD)" == "$pin" ]]
[[ -z "$(git -C "$source_dir" status --porcelain --untracked-files=no)" ]]
! git -C "$source_dir" submodule status --recursive | rg '^[+\-U]'
adapter_dir="$(pwd)/apps/monero-helper"
cmake -S "$source_dir" -B "$build_dir" -DCMAKE_BUILD_TYPE=Release -DARCH=default \
  -DBUILD_TESTS=OFF -DBUILD_GUI_DEPS=OFF -DUSE_DEVICE_TREZOR=OFF \
  -DCMAKE_PROJECT_monero_INCLUDE="$adapter_dir/inject.cmake" \
  -DWV_MONERO_HELPER_SOURCE="$adapter_dir" -DCMAKE_POLICY_VERSION_MINIMUM=3.5
cmake --build "$build_dir" --target WalletVault-Monero -j3
