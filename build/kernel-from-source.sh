#!/usr/bin/env bash
# TEMPORARY (docs/before-release.md): packs the kernel (eolent/eolent-dotnet) from a checkout into build/kernel-feed at the version EolentKernelVersion of
# Directory.Packages.props, so this repository can use the mail module and IPrincipalDirectory before the kernel release that has them is on nuget.org.
# Usage: build/kernel-from-source.sh <path to a checkout of eolent-dotnet>
set -euo pipefail
kernel="${1:?usage: build/kernel-from-source.sh <path to a checkout of eolent-dotnet>}"
here="$(cd "$(dirname "$0")/.." && pwd)"
version="$(sed -n 's:.*<EolentKernelVersion[^>]*>\(.*\)</EolentKernelVersion>.*:\1:p' "$here/Directory.Packages.props" | head -n 1)"
[[ -n "$version" ]] || { echo "EolentKernelVersion not found in Directory.Packages.props"; exit 1; }
rm -rf "$here/build/kernel-feed"
mkdir -p "$here/build/kernel-feed"
echo "Packing the kernel at $(git -C "$kernel" rev-parse --short HEAD) as $version"
( cd "$kernel" && dotnet pack Eolent.sln -c Release -o "$here/build/kernel-feed" -p:Version="$version" --nologo -v q )
