#!/bin/bash
set -euo pipefail
project="$(cd "$(dirname "$0")/.." && pwd)"
sources="$project/src/FastSearchItda.Mac"
temporary="$(mktemp -d /tmp/itda-monitor-smoke.XXXXXX)"
trap 'rm -rf "$temporary"' EXIT
xcrun swiftc -O -swift-version 5 -target "$(uname -m)-apple-macosx14.0" \
    "$sources/Catalog.swift" "$sources/CatalogMonitor.swift" "$project/tests/catalog-monitor-mac.swift" \
    -o "$temporary/WatchSmoke"
# Run inside the temporary folder so a failed run leaves nothing behind.
cd "$temporary" && "$temporary/WatchSmoke"
