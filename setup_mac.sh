#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
python="${BOQ_PYTHON:-python3.12}"
if [[ -x .boq-env/bin/python ]]; then python=.boq-env/bin/python; fi
if ! command -v "$python" >/dev/null || ! command -v dotnet >/dev/null; then
    echo "Install native Python 3.12 and the .NET 10 SDK. Set BOQ_PYTHON for a custom interpreter." >&2
    exit 1
fi
if [[ "$("$python" -I -B -c 'import platform; print(platform.machine())')" != "$(uname -m)" ||
      "$(sysctl -in sysctl.proc_translated 2>/dev/null || true)" == "1" ]]; then
    echo "Use a native shell and Python for this Mac. Do not reuse an environment from another architecture." >&2
    exit 1
fi
"$python" -I -B launch_setup.py "$@"
