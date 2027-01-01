#!/usr/bin/env bash
# Resolve the test SDK before running Robolectric. A transport failure can
# use the Central mirror. A digest mismatch or a failing test must stop CI.
set -euo pipefail
version=14-robolectric-10818077-i7
name=android-all-instrumented
path="org/robolectric/$name/$version"
dest="$HOME/.m2/repository/$path"
mkdir -p "$dest"
temp=$(mktemp -d "$dest/.sdk-XXXXXXXX")
trap 'rm -rf -- "$temp"' EXIT
fetch() {
  local file="$name-$version.$1" expected="$2" base
  for base in https://repo.maven.apache.org/maven2 https://maven-central.storage-download.googleapis.com/maven2; do
    if curl --proto '=https' --fail --silent --show-error --retry 2 --retry-max-time 60 \
        --connect-timeout 15 --max-time 180 "$base/$path/$file" --output "$temp/$file"; then
      printf '%s  %s\n' "$expected" "$temp/$file" | sha256sum --strict -c -
      mv "$temp/$file" "$dest/$file"
      return 0
    fi
  done
  echo "Cannot download $file from Maven Central or its mirror" >&2
  return 1
}
fetch pom 66fd972dda30382c94afc84414cdb62bfdd7a43ddd558ccda0f04a92ab9aea1a
fetch jar 3fdac2d463f431c6b8d83b9d0ca739e795de75fffedee648c6761bd4bd864701
