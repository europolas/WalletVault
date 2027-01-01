#!/usr/bin/env bash
# Resolve the test SDK before running Robolectric. Only a pinned, complete
# file can enter the Maven cache. Test failures are never retried here.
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
  for base in https://maven-central.storage-download.googleapis.com/maven2 https://repo.maven.apache.org/maven2; do
    echo "Downloading $file from $base"
    if curl --proto '=https' --proto-redir '=https' --location --max-redirs 5 \
        --fail --silent --show-error --retry 2 --retry-max-time 60 \
        --connect-timeout 15 --max-time 180 --write-out 'HTTP %{response_code}, %{size_download} bytes\n' \
        "$base/$path/$file" --output "$temp/$file"; then
      if printf '%s  %s\n' "$expected" "$temp/$file" | sha256sum --strict -c -; then
        mv "$temp/$file" "$dest/$file"
        return 0
      fi
      echo "Discarding unverified response from $base" >&2
      rm -f -- "$temp/$file"
    fi
  done
  echo "No verified download of $file from Maven Central or its mirror" >&2
  return 1
}
fetch pom 66fd972dda30382c94afc84414cdb62bfdd7a43ddd558ccda0f04a92ab9aea1a
fetch jar 3fdac2d463f431c6b8d83b9d0ca739e795de75fffedee648c6761bd4bd864701
