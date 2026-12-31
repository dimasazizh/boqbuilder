#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
export BOQ_SOURCE="$PWD"
export BOQ_OCR_DEVICE="${1:-${BOQ_OCR_DEVICE:-auto}}"
bash setup_mac.sh
exec dotnet run --project Desktop/BOQBuilder.csproj --configuration Release
