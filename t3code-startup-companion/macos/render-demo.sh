#!/bin/bash
set -euo pipefail

project_dir="$(cd "$(dirname "$0")" && pwd)"
dist="$project_dir/dist"
staging="$(mktemp -d "${TMPDIR:-/tmp}/t3-companion-video.XXXXXXXX")"
trap 'rm -rf "$staging"' EXIT
mkdir -p "$dist"

xcrun swiftc -O "$project_dir/Sources/Animation.swift" "$project_dir/Video/main.swift" -o "$staging/render"
"$staging/render" | ffmpeg -hide_banner -loglevel error \
    -f rawvideo -pixel_format bgr0 -video_size 1920x1080 -framerate 60 -i pipe:0 \
    -c:v libx264 -preset fast -crf 17 -pix_fmt yuv420p -movflags +faststart "$staging/demo.mp4"
mv -f "$staging/demo.mp4" "$dist/T3CodeStartupCompanion-demo.mp4"
printf '%s\n' "$dist/T3CodeStartupCompanion-demo.mp4"
