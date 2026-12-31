"""Provision one project-local environment for source runs and packaging."""
import os
from pathlib import Path
import subprocess
import sys
import platform

ROOT = Path(__file__).resolve().parent
ENV = ROOT/'.boq-env'
MAC = sys.platform == 'darwin'
PYTHON = ENV/('bin/python' if MAC else 'Scripts/python.exe')


def prepare(ocr=True):
    if sys.version_info[:2] != (3,12) or sys.maxsize<=2**32:
        raise SystemExit('Use 64-bit Python 3.12.')
    devices = ('auto','cpu','coreml') if MAC else ('auto','winml','nvidia','amd','intel','cpu')
    if os.environ.get('BOQ_OCR_DEVICE','auto').lower() not in devices:
        raise SystemExit('Choose '+', '.join(devices))
    if MAC and int(platform.mac_ver()[0].split('.')[0]) < 15:
        raise SystemExit('The pinned OpenCV wheels require macOS 15 or later.')
    if not PYTHON.is_file():
        subprocess.run([sys.executable,'-I','-m','venv',ENV],check=True)
    pip = [PYTHON,'-I','-m','pip','--disable-pip-version-check','install','--quiet']
    requirements = ['-r','requirements.txt']
    if ocr:
        requirements.extend(['onnxruntime==1.23.2'] if MAC else ['-r','requirements-winml.txt'])
    print('Checking shared BOQBuilder dependencies ...',flush=True)
    subprocess.run(pip+requirements,cwd=ROOT,check=True)
    if ocr:
        # Only the ONNX weights. The package's default runtime conflicts with Windows ML.
        subprocess.run(pip+['--no-deps','rapidocr-onnxruntime==1.4.4'],check=True)
        folder = ENV/('lib/python3.12' if MAC else 'Lib')/'site-packages/rapidocr_onnxruntime/models'
        for kind in ('det','rec'):
            if not any(folder.glob(f'*{kind}*.onnx')):
                raise SystemExit(f'Missing {kind} weights in {folder}')


if __name__=='__main__':
    try:
        prepare('--no-ocr' not in sys.argv)
    except subprocess.CalledProcessError as exc:
        raise SystemExit(f'Setup failed (exit {exc.returncode}). Check Python and internet access.')
