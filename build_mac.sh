#!/bin/bash
# Build locally on the target Mac. PyInstaller and .NET use the same architecture.
set -euo pipefail
cd "$(dirname "$0")"
case "$(uname -m)" in
    arm64) rid=osx-arm64 ;;
    x86_64) rid=osx-x64 ;;
    *) echo "Unsupported Mac architecture" >&2; exit 1 ;;
esac
data=false
ocr=true
device=auto
for arg in "$@"; do
    case "$arg" in
        --include-project-data) data=true ;;
        --no-ocr) ocr=false ;;
        --cpu) device=cpu ;;
        *) echo "Unknown option: $arg" >&2; exit 1 ;;
    esac
done
if $ocr; then bash setup_mac.sh; else bash setup_mac.sh --no-ocr; fi
python=.boq-env/bin/python
"$python" -m pip install 'pyinstaller>=6.5,<7'
options=(--name boq-engine --onedir --console --specpath build --workpath build/mac-work
         --add-data "$PWD/templates/*.columns:templates" --exclude-module paddle --exclude-module paddleocr
         --exclude-module torch --exclude-module pandas)
if $ocr; then
    models="$PWD/.boq-env/lib/python3.12/site-packages/rapidocr_onnxruntime/models"
    for kind in det rec; do
        weights=("$models"/*"$kind"*.onnx)
        [[ -f "${weights[0]}" && ${#weights[@]} == 1 ]] || { echo "Expected one $kind model"; exit 1; }
        options+=(--add-data "${weights[0]}:ocr-models")
    done
    options+=(--collect-binaries onnxruntime)
else
    options+=(--exclude-module ocr_worker --exclude-module winml_ocr --exclude-module onnxruntime)
fi
if $data; then
    echo "Private project data included. Keep this build local."
    for trade in Duct Pipe; do
        base="$PWD/outputs/model/$trade"
        options+=(--add-data "$base.json:outputs/model" --add-data "$base-layers.json:outputs/model")
        for ref in "$base"-214-*.json; do
            [[ -f "$ref" && -f "${ref%.json}.png" ]] || { echo "Missing $trade references"; exit 1; }
            options+=(--add-data "$ref:outputs/model" --add-data "${ref%.json}.png:outputs/model")
        done
    done
fi
mkdir -p dist
stage="$(mktemp -d "$PWD/dist/.mac-XXXXXXXX")"
app="$stage/BOQBuilder.app"
bin="$app/Contents/MacOS"
"$python" -m PyInstaller "${options[@]}" --distpath "$stage" engine.py
mkdir -p "$app/Contents"
mv "$stage/boq-engine" "$bin"
dotnet publish Desktop/BOQBuilder.csproj -c Release -r "$rid" --self-contained true -o "$bin"
echo "$device" > "$bin/device.txt"
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleName</key><string>BOQBuilder</string>
<key>CFBundleIdentifier</key><string>app.boqbuilder.desktop</string>
<key>CFBundleExecutable</key><string>BOQBuilder</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleVersion</key><string>1</string>
<key>NSHighResolutionCapable</key><true/>
<key>LSMinimumSystemVersion</key><string>15.0</string>
</dict></plist>
PLIST
"$python" -B - "$app" <<'PY'
from pathlib import Path
import sys
files = [p for p in Path(sys.argv[1]).rglob('*') if p.is_file()]
size = sum(p.stat().st_size for p in files)
print(f'Distribution size {size:,} bytes')
if size >= 1_000_000_000:
    raise SystemExit('Distribution exceeds the strict sub-1 GB limit.')
if size >= 600_000_000:
    print('Warning: distribution above the 600 MB target.')
for p in files:
    if p.suffix.lower()=='.pdf' or p.name.lower().startswith(('paddle','libpaddle','libcuda','libcudnn','libcublas','libcufft','libnvrtc','libnvinfer')):
        raise SystemExit(f'Disallowed file: {p}')
PY
out="dist/$rid"
if [[ -e "$out/BOQBuilder.app" ]]; then out="$(mktemp -d "$out-XXXXXXXX")"; fi
mkdir -p "$out"
mv "$app" "$out/"
rmdir "$stage"
echo "Built $out/BOQBuilder.app"
