#!/usr/bin/env bash
# TEMPORARY (docs/before-release.md): packs the Parties add-on (eolent/eolent-parties-dotnet) from a checkout into build/kernel-feed at the version EolentPartiesVersion of Directory.Packages.props,
# because IPartyWriter (Parties PRD K5, K6) is not in a release on nuget.org yet. Run build/kernel-from-source.sh first (it empties the feed). Parties is built against the released kernel
# that EolentPartiesKernelVersion names; the kernel from source satisfies its dependency because the dev version sorts after it.
# Usage: build/parties-from-source.sh <path to a checkout of eolent-parties-dotnet>
set -euo pipefail
parties="${1:?usage: build/parties-from-source.sh <path to a checkout of eolent-parties-dotnet>}"
here="$(cd "$(dirname "$0")/.." && pwd)"
version="$(sed -n 's:.*<EolentPartiesVersion[^>]*>\(.*\)</EolentPartiesVersion>.*:\1:p' "$here/Directory.Packages.props" | head -n 1)"
kernel="$(sed -n 's:.*<EolentPartiesKernelVersion[^>]*>\(.*\)</EolentPartiesKernelVersion>.*:\1:p' "$here/Directory.Packages.props" | head -n 1)"
[[ -n "$version" && -n "$kernel" ]] || { echo "EolentPartiesVersion or EolentPartiesKernelVersion not found in Directory.Packages.props"; exit 1; }
mkdir -p "$here/build/kernel-feed"
echo "Packing Parties at $(git -C "$parties" rev-parse --short HEAD) as $version on the kernel $kernel"
( cd "$parties" && dotnet pack Eolent.Parties.sln -c Release -o "$here/build/kernel-feed" -p:Version="$version" -p:EolentKernelVersion="$kernel" --nologo -v q )
