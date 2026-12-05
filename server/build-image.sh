#!/bin/sh
# Builds the company server image for one architecture and saves it as a file a server with no
# internet can load: ./build-image.sh <version> [amd64|arm64] -> bohm-server-<version>-<arch>.tar
set -eu
version="$1"
arch="${2:-amd64}"
case "$arch" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; *) echo "arch: amd64 or arm64" >&2; exit 2 ;; esac
here="$(cd "$(dirname "$0")" && pwd)"
rm -rf "$here/publish"
dotnet publish "$here/../src/Bohm.Runtime.Host" -c Release -r "$rid" --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none \
  -p:Version="$version" -o "$here/publish"
docker build --platform "linux/$arch" -t "bohm-server:$version" "$here"
docker save "bohm-server:$version" -o "$here/bohm-server-$version-$arch.tar"
echo "$here/bohm-server-$version-$arch.tar"
