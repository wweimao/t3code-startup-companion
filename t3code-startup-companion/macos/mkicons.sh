#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
python3 - <<'PY'
from PIL import Image
app = Image.open('Resources/Companion.png').convert('RGBA')
app.save('Resources/AppIcon.icns', sizes=[16, 32, 64, 128, 256, 512, 1024])
app.resize((32, 32), Image.Resampling.LANCZOS).save('Resources/StatusIcon.png')
PY
