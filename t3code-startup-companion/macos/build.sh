#!/bin/bash
set -euo pipefail

project_dir="$(cd "$(dirname "$0")" && pwd)"
dist="$project_dir/dist"
if [[ $# -gt 1 || ($# -eq 1 && ! -f "$1") ]]; then
    printf 'Usage: bash macos/build.sh [path/to/startup.mp4]\n' >&2
    exit 64
fi
video="${1:-$project_dir/Media/Startup.mp4}"
mkdir -p "$dist"
staging="$(mktemp -d "$dist/.build.XXXXXXXX")"
trap 'rm -rf "$staging"' EXIT
app_name="T3 Code Startup Companion.app"
app="$staging/$app_name"
output_app="$dist/$app_name"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp "$project_dir/Info.plist" "$app/Contents/Info.plist"
cp "$project_dir/Resources/AppIcon.icns" "$app/Contents/Resources/AppIcon.icns"
cp "$project_dir/Resources/StatusIcon.png" "$app/Contents/Resources/StatusIcon.png"
if [[ -f "$video" ]]; then
    cp "$video" "$app/Contents/Resources/Startup.mp4"
fi

for arch in arm64 x86_64; do
    xcrun swiftc -module-cache-path "${SWIFT_MODULE_CACHE_PATH:-$project_dir/module-cache}" -O -target "$arch-apple-macosx13.0" \
        "$project_dir/Sources/Animation.swift" "$project_dir/Sources/Companion.swift" \
        "$project_dir/Sources/StartupVideoView.swift" "$project_dir/Sources/SoftwareUpdate.swift" \
        -o "$staging/$arch"
done
xcrun lipo -create "$staging/arm64" "$staging/x86_64" -output "$app/Contents/MacOS/T3BootCompanion"
codesign --force --sign - "$app"
codesign --verify --strict "$app"
ditto -c -k --keepParent "$app" "$staging/T3CodeStartupCompanion-macOS.zip"
if [[ -d "$output_app" ]]; then
    mv "$output_app" "$staging/previous.app"
fi
if ! mv "$app" "$output_app"; then
    if [[ -d "$staging/previous.app" ]]; then
        mv "$staging/previous.app" "$output_app"
    fi
    exit 1
fi
mv -f "$staging/T3CodeStartupCompanion-macOS.zip" "$dist/T3CodeStartupCompanion-macOS.zip"
printf '%s\n' "$output_app" "$dist/T3CodeStartupCompanion-macOS.zip"
