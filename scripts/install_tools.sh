#!/usr/bin/env bash
# Downloads the exact tool versions this repo is tested with into .tools/bin.
# Checksums are pinned here, so a changed download fails instead of running.
set -euo pipefail

KIND_VERSION=v0.33.0
HELM_VERSION=v4.3.3
KUBECTL_VERSION=v1.36.8

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
BIN="$ROOT/.tools/bin"
mkdir -p "$BIN" "$ROOT/.tools/tmp"
export HOME="$ROOT/.tools"

case "$(uname -s)-$(uname -m)" in
  Darwin-arm64)
    PLATFORM=darwin-arm64
    RID=osx-arm64
    SDK_SHA=4930fde3d05c805ea811953d18fdad639dc5b06d865a24a5cbfa19552ec136b5cd30795d73c9cac5df4ec7e3f8c9236df154d2edb3ee3adbee0156f674cf4543
    KIND_SHA=0c8c7dbe5e23594a198b786c4bc13dacc101fa6196b0cb0b23a1ca44e61f4b4f
    HELM_SHA=f9159afca8952e25e7fd4f9b74b07cb402b11a6c38c5366f930cfd2ef27f5462
    KUBECTL_SHA=b25a51b25b06b80e594916ed7eea9011db3847f10cd12e1c9bf7010084961fb8 ;;
  Linux-x86_64)
    PLATFORM=linux-amd64
    RID=linux-x64
    SDK_SHA=04194d97c08e371b9a91fa0617ad23dc6b228d3f7c776201c01af1433d569f95f3f30c88c6617c3bbc70f54eb8b4c4333a8b02bdb3ec80fb684dce54e2a37da5
    KIND_SHA=aee6151561422756b764a4ae28e7f44cda5af5a9eead3cc9985112b1de8d8e0d
    HELM_SHA=6cdf79e68da335e67f615c89c9ff090ff4733dbfef5ee8fd5f93ffbdd7460656
    KUBECTL_SHA=ce77dd448bc306a1dee7b5913fa805b2dd1d6039340b8032b17be1b1c0c79f4d ;;
  Linux-aarch64|Linux-arm64)
    RID=linux-arm64
    SDK_SHA=edd11c67120c01ca567547f5eaf018fbff6dad7f3bf09b2528b81f4e52c99aec931be3a486552578b988937ef3fabf7a097e9d9fdc91473c79503ae3cee8d7bb ;;
  *) echo "unsupported platform" >&2; exit 1 ;;
esac

if command -v sha256sum >/dev/null; then SHA="sha256sum"; else SHA="shasum -a 256"; fi
if command -v sha512sum >/dev/null; then SHA512="sha512sum"; else SHA512="shasum -a 512"; fi
TMP="$(mktemp -d "$ROOT/.tools/tmp/install.XXXXXX")"; trap 'rm -rf "$TMP"' EXIT

fetch() { # url sha256 dest
  curl -fsSL --retry 6 --retry-all-errors --max-time 1800 --connect-timeout 60 -o "$3" "$1"
  echo "$2  $3" | $SHA -c - >/dev/null || { echo "checksum mismatch for $1" >&2; exit 1; }
}

have() { [ -x "$BIN/$1" ] && "$BIN/$1" $2 2>/dev/null | grep -Fq "$3"; }

SDK="$ROOT/.tools/dotnet"
if [[ ! -x "$SDK/dotnet" || "$("$SDK/dotnet" --version)" != 10.0.405 ]]; then
  curl -fsSL --retry 6 --retry-all-errors --max-time 1800 --connect-timeout 60 -o "$TMP/sdk.tgz" \
    "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-$RID.tar.gz"
  echo "$SDK_SHA  $TMP/sdk.tgz" | $SHA512 -c -
  mkdir -p "$SDK"
  tar -xzf "$TMP/sdk.tgz" -C "$SDK"
fi
"$SDK/dotnet" --version
# Only the SDK has a pinned Linux arm64 download.
if [[ -z ${KIND_SHA:-} || -z ${HELM_SHA:-} || -z ${KUBECTL_SHA:-} ]]; then
  echo "No pinned downloads for $RID. Install kind, helm and kubectl manually." >&2
  exit 1
fi
if ! have kind version "${KIND_VERSION}"; then
  fetch "https://github.com/kubernetes-sigs/kind/releases/download/$KIND_VERSION/kind-$PLATFORM" "$KIND_SHA" "$TMP/kind"
  install -m 0755 "$TMP/kind" "$BIN/kind"
fi
if ! have helm version "$HELM_VERSION"; then
  fetch "https://get.helm.sh/helm-$HELM_VERSION-$PLATFORM.tar.gz" "$HELM_SHA" "$TMP/helm.tgz"
  tar -xzf "$TMP/helm.tgz" -C "$TMP" && install -m 0755 "$TMP/$PLATFORM/helm" "$BIN/helm"
fi
if ! have kubectl "version --client" "$KUBECTL_VERSION"; then
  fetch "https://dl.k8s.io/release/$KUBECTL_VERSION/bin/${PLATFORM%-*}/${PLATFORM#*-}/kubectl" "$KUBECTL_SHA" "$TMP/kubectl"
  install -m 0755 "$TMP/kubectl" "$BIN/kubectl"
fi
echo "tools ready: kind $KIND_VERSION, helm $HELM_VERSION, kubectl $KUBECTL_VERSION"
