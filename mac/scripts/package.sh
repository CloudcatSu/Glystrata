#!/bin/bash
# Builds a Release Glystrata.app for Apple Silicon and zips it into dist/ as
# Glystrata-v<version>-mac-arm64.zip, the same naming as the Windows downloads.
# The app is ad-hoc signed only (no Apple Developer ID, not notarized), so a downloaded copy is
# stopped by Gatekeeper the first time; README's download section says how to open it anyway.
set -euo pipefail
cd "$(dirname "$0")/.."

app=".build/xcode/Build/Products/Release/Glystrata.app"
expected_version=$(sed -n 's/^ *MARKETING_VERSION: *//p' project.yml)
if [[ -z "$expected_version" ]]; then
    echo "MARKETING_VERSION not found in project.yml" >&2
    exit 1
fi

# The previous build's app goes first, so nothing below can pick up an old bundle if this build
# fails to produce a new one.
rm -rf "$app"
xcodegen generate --quiet
log="$(mktemp -t glystrata-package)"
if ! xcodebuild -project Glystrata.xcodeproj -scheme Glystrata -configuration Release \
    -derivedDataPath .build/xcode ARCHS=arm64 ONLY_ACTIVE_ARCH=NO build >"$log" 2>&1; then
    grep -E "error:|BUILD FAILED" "$log" || tail -n 30 "$log"
    echo "Build failed. Full log: $log" >&2
    exit 1
fi
grep -E "warning: " "$log" || true

if [[ ! -d "$app" ]]; then
    echo "The build reported success but produced no $app" >&2
    exit 1
fi
version=$(/usr/libexec/PlistBuddy -c "Print CFBundleShortVersionString" "$app/Contents/Info.plist")
if [[ "$version" != "$expected_version" ]]; then
    echo "The app says version $version but project.yml says $expected_version" >&2
    exit 1
fi
codesign --verify --strict "$app"
lipo -verify_arch arm64 "$app/Contents/MacOS/Glystrata"

# The licence texts go beside the app, as they do beside the Windows exe.
name="Glystrata-v$version-mac-arm64"
staging="$(mktemp -d)/$name"
mkdir "$staging"
ditto "$app" "$staging/Glystrata.app"
cp ../LICENSE "$staging/LICENSE.txt"
cp THIRD-PARTY-NOTICES.txt "$staging/"

mkdir -p ../dist
zip="../dist/$name.zip"
# ditto keeps the bundle's symlinks, permissions and signature intact, which plain zip does not,
# and replaces a zip left from an earlier run. Extended attributes stay out: they would unpack as
# "._" files elsewhere, and the signature lives inside the bundle anyway.
# Written beside the final name first, so an interrupted run never leaves a half-written zip there.
partial="$(mktemp "../dist/.$name.XXXXXX")"
trap 'rm -f "$partial"' EXIT
ditto -c -k --norsrc --noextattr --noacl --keepParent "$staging" "$partial"
chmod 644 "$partial"
mv -f "$partial" "$zip"
echo "Package: $(cd ../dist && pwd)/$(basename "$zip")"
