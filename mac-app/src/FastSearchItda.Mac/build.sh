#!/bin/bash
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
project="$(cd "$here/../.." && pwd)"
# ARCH=arm64 or ARCH=x86_64 builds for another Mac; the .NET single-file engine cannot be universal,
# so each architecture ships as its own app.
architecture="${ARCH:-$(uname -m)}"
case "$architecture" in
    arm64) runtime=osx-arm64 ;;
    x86_64) runtime=osx-x64 ;;
    *) printf 'Unsupported Mac architecture: %s\n' "$architecture" >&2; exit 1 ;;
esac
dotnet="${DOTNET_BIN:-dotnet}"
if ! command -v "$dotnet" >/dev/null && [ -x "$HOME/.dotnet/dotnet" ]; then
    dotnet="$HOME/.dotnet/dotnet"
fi

destination="${1:-$project/dist/fast-search-itda-mac-$architecture.noindex}"
mkdir -p "$destination"
staging="$(mktemp -d "$destination/.fast-search-itda.XXXXXX")"
trap 'rm -rf "$staging"' EXIT
app="$staging/Fast Search Itda.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp "$here/Info.plist" "$app/Contents"
xcrun swiftc -O -swift-version 5 -target "$architecture-apple-macosx14.0" \
    "$here/Catalog.swift" "$here/CatalogMonitor.swift" "$here/SpotlightDocuments.swift" \
    "$here/MenuBarPanel.swift" "$here/Settings.swift" "$here/StatusPanel.swift" "$here/FastSearchItda.swift" \
    -o "$app/Contents/MacOS/FastSearchItda"

"$dotnet" publish "$project/src/ComfySearch.Cli" -c Release -r "$runtime" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$staging/engine"
cp "$staging/engine/comfy-search" "$app/Contents/MacOS"
ditto "$project/third-party" "$app/Contents/Resources/ThirdPartyNotices"

icons="$staging/FastSearchItda.iconset"
mkdir -p "$icons"
for size in 16 32 128 256 512; do
    sips -z "$size" "$size" "$project/assets/icon.png" \
        --out "$icons/icon_${size}x${size}.png" >/dev/null
    doubled=$((2 * size))
    sips -z "$doubled" "$doubled" "$project/assets/icon.png" \
        --out "$icons/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$icons" -o "$app/Contents/Resources/FastSearchItda.icns"
# SIGN_IDENTITY="Developer ID Application: …" signs for notarization with the hardened runtime and a
# secure timestamp. Without it the build is ad-hoc signed for local use; HARDENED=1 adds the hardened
# runtime to an ad-hoc build to check the engine entitlements before notarizing.
identity="${SIGN_IDENTITY:--}"
options=()
if [ "$identity" != "-" ]; then
    options=(--options runtime --timestamp)
elif [ "${HARDENED:-0}" = 1 ]; then
    options=(--options runtime)
fi
codesign --force --sign "$identity" ${options[@]+"${options[@]}"} \
    --entitlements "$here/Engine.entitlements" "$app/Contents/MacOS/comfy-search"
codesign --force --sign "$identity" ${options[@]+"${options[@]}"} "$app"
codesign --verify --deep --strict "$app"
if [ "$architecture" = "$(uname -m)" ] || /usr/bin/arch -x86_64 /usr/bin/true 2>/dev/null; then
    /usr/bin/arch "-$architecture" "$app/Contents/MacOS/comfy-search" --help >/dev/null
fi

result="$destination/Fast Search Itda.app"
if [ -d "$result" ]; then
    mv "$result" "$staging/previous.app"
fi
if ! mv "$app" "$result"; then
    if [ -d "$staging/previous.app" ]; then mv "$staging/previous.app" "$result"; fi
    exit 1
fi
printf '%s\n' "$result"
