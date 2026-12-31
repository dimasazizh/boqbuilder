"""Provision one project-local environment for source runs and packaging."""
import os
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parent
ENV = ROOT/'.boq-env'
PYTHON = ENV/'Scripts/python.exe'


def prepare(ocr=True):
    if sys.version_info[:2] != (3,12) or sys.maxsize<=2**32:
        raise SystemExit('Use 64-bit Python 3.12 with Tk.')
    if os.environ.get('BOQ_OCR_DEVICE','auto').lower() not in ('auto','winml','nvidia','amd','intel','cpu'):
        raise SystemExit('Choose auto, winml, nvidia, amd, intel or cpu.')
    if not PYTHON.is_file():
        subprocess.run([sys.executable,'-I','-m','venv',ENV],check=True)
    pip = [PYTHON,'-I','-m','pip','--disable-pip-version-check','install','--quiet']
    requirements = ['-r','requirements.txt']
    if ocr:
        requirements.extend(['-r','requirements-winml.txt'])
    print('Checking shared BOQBuilder dependencies ...',flush=True)
    subprocess.run(pip+requirements,cwd=ROOT,check=True)
    if ocr:
        # Only the ONNX weights. The package's default runtime conflicts with Windows ML.
        subprocess.run(pip+['--no-deps','rapidocr-onnxruntime==1.4.4'],check=True)
        folder = ENV/'Lib/site-packages/rapidocr_onnxruntime/models'
        for kind in ('det','rec'):
            if not any(folder.glob(f'*{kind}*.onnx')):
                raise SystemExit(f'Missing {kind} weights in {folder}')


if __name__=='__main__':
    try:
        prepare('--no-ocr' not in sys.argv)
    except subprocess.CalledProcessError as exc:
        raise SystemExit(f'Setup failed (exit {exc.returncode}). Check Python and internet access.')
