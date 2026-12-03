#!/bin/bash
# Builds, signs, notarizes and packages Fast Search Itda for one Mac architecture.
#
# Needs, once per Mac:
#   - a "Developer ID Application" certificate in the login keychain
#   - xcrun notarytool store-credentials "$NOTARY_PROFILE" --apple-id … --team-id … (app-specific password)
#
# Usage:
#   SIGN_IDENTITY="Developer ID Application: Name (TEAMID)" NOTARY_PROFILE=fast-search-itda \
#     ARCH=arm64 ./src/FastSearchItda.Mac/release.sh
#   DRY_RUN=1 ARCH=x86_64 ./src/FastSearchItda.Mac/release.sh   # build and package without signing or upload
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
project="$(cd "$here/../.." && pwd)"
architecture="${ARCH:-$(uname -m)}"
version="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$here/Info.plist")"
output="$project/dist/release-$version.noindex"
dry_run="${DRY_RUN:-0}"

if [ "$dry_run" != 1 ]; then
    : "${SIGN_IDENTITY:?Set SIGN_IDENTITY to your Developer ID Application certificate name}"
    : "${NOTARY_PROFILE:?Set NOTARY_PROFILE to a notarytool keychain profile}"
    security find-identity -v -p codesigning | grep -F "$SIGN_IDENTITY" >/dev/null ||
        { printf 'Signing identity not found: %s\n' "$SIGN_IDENTITY" >&2; exit 1; }
else
    unset SIGN_IDENTITY
    export HARDENED=1
fi

mkdir -p "$output"
app="$(ARCH="$architecture" "$here/build.sh" "$output/$architecture.noindex" | tail -1)"
name="Fast-Search-Itda-$version-$( [ "$architecture" = arm64 ] && echo apple-silicon || echo intel )"

notarize() {
    xcrun notarytool submit "$1" --keychain-profile "$NOTARY_PROFILE" --wait
}

if [ "$dry_run" != 1 ]; then
    codesign --verify --strict --verbose=2 "$app"
    zip="$output/$name-app.zip"
    ditto -c -k --keepParent "$app" "$zip"
    notarize "$zip"
    xcrun stapler staple "$app"
    rm -f "$zip"
fi

volume="$(mktemp -d "$output/.dmg.XXXXXX")"
trap 'rm -rf "$volume"' EXIT
ditto "$app" "$volume/Fast Search Itda.app"
ln -s /Applications "$volume/Applications"
dmg="$output/$name.dmg"
rm -f "$dmg"
hdiutil create -volname "Fast Search Itda" -srcfolder "$volume" -fs HFS+ -format UDZO "$dmg" >/dev/null

if [ "$dry_run" != 1 ]; then
    codesign --force --sign "$SIGN_IDENTITY" --timestamp "$dmg"
    notarize "$dmg"
    xcrun stapler staple "$dmg"
    spctl --assess --type open --context context:primary-signature --verbose "$dmg"
    spctl --assess --type execute --verbose "$app"
fi
shasum -a 256 "$dmg"
printf '%s\n' "$dmg"
