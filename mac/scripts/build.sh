#!/bin/bash
# Builds Glystrata.app (Debug by default; pass "Release" for a release build).
# Needs Xcode and XcodeGen (brew install xcodegen).
set -euo pipefail
cd "$(dirname "$0")/.."

configuration="${1:-Debug}"
xcodegen generate --quiet

# The full log goes to a file and only its summary to the screen; a failed build stops the script
# here instead of printing an app path that would point at an older build.
log="$(mktemp -t glystrata-build)"
if ! xcodebuild -project Glystrata.xcodeproj -scheme Glystrata -configuration "$configuration" \
    -derivedDataPath .build/xcode build >"$log" 2>&1; then
    grep -E "error:|BUILD FAILED" "$log" || tail -n 30 "$log"
    echo "Build failed. Full log: $log" >&2
    exit 1
fi
grep -E "warning: " "$log" || true
echo "App: $PWD/.build/xcode/Build/Products/$configuration/Glystrata.app"
