#!/usr/bin/env bash
# Builds self-contained single-file executables into dist/<rid>/.
#   tools/publish.sh            # win-x64 and linux-x64
#   tools/publish.sh linux-x64  # one runtime; osx-arm64 and osx-x64 (#618) cross-publish from Linux as well
# VERSION=1.2.3 stamps that version into the binary (default: the csproj's <Version>).
# Fails when the trimmer warns IL2026 for BoosterAI's own code (#470): published builds are trimmed (TrimMode=full), so
# reflection that works in Debug and tests (such as a {ReflectionBinding}) can come out empty in a release.
set -euo pipefail
cd "$(dirname "$0")/.."
log=$(mktemp)
trap 'rm -f "$log"' EXIT
for rid in "${@:-win-x64 linux-x64}"; do
  for r in $rid; do
    dotnet publish src/BoosterAI -c Release -r "$r" --self-contained \
      -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
      -p:PublishTrimmed=true -p:TrimMode=full \
      -p:EnableCompressionInSingleFile=true -p:DebugType=none ${VERSION:+-p:Version=$VERSION} -o "dist/$r" 2>&1 | tee "$log"
    # Strip the trailing [project.csproj] first. MSBuild also appends it to runtime COM warnings.
    if own=$(grep -E 'warning IL2026' "$log" | sed 's/ \[[^]]*\]$//' | grep -E 'IL2026: BoosterAI\.|src[/\\]BoosterAI[/\\]' | sort -u) && [ -n "$own" ]; then
      echo "error: trimming warned IL2026 for BoosterAI's own code ($r); use compiled bindings or trim-safe code (#470):" >&2
      echo "$own" >&2
      exit 1
    fi
  done
done
