#!/bin/bash
set -euo pipefail
# The Core Spotlight search API used by this check requires macOS 15 or later.
project="$(cd "$(dirname "$0")/.." && pwd)"
sources="$project/src/FastSearchItda.Mac"
temporary="$(mktemp -d /tmp/itda-spotlight-smoke.XXXXXX)"
trap 'rm -rf "$temporary"' EXIT

bundle="$temporary/Spotlight Smoke.app"
mkdir -p "$bundle/Contents/MacOS"
cp "$sources/Info.plist" "$bundle/Contents/Info.plist"
plutil -replace CFBundleIdentifier -string com.itda.fast-search-itda.spotlight-smoke "$bundle/Contents/Info.plist"
plutil -replace CFBundleExecutable -string SpotlightSmoke "$bundle/Contents/Info.plist"
xcrun swiftc -O -swift-version 5 -target "$(uname -m)-apple-macosx15.0" \
    "$sources/Catalog.swift" "$sources/CatalogMonitor.swift" \
    "$sources/SpotlightDocuments.swift" "$project/tests/spotlight-mac.swift" \
    -o "$bundle/Contents/MacOS/SpotlightSmoke"
codesign --force --sign - "$bundle"
"$bundle/Contents/MacOS/SpotlightSmoke"
