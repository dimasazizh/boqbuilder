"""Prepare a source checkout without invoking PyInstaller or build.ps1."""
from importlib.metadata import distributions
from pathlib import Path
import subprocess
import sys


ROOT = Path(__file__).resolve().parent
OCR = ROOT / 'build' / 'ocr'


def run(python, *args):
    subprocess.run([python, '-I', '-B', *args], cwd=ROOT, check=True)


def prepare():
    if sys.version_info < (3, 12) or sys.maxsize <= 2**32:
        raise SystemExit('Use 64-bit Python 3.12 with Tk to launch BOQBuilder.')
    deps = ROOT / '.deps'
    pins = (ROOT / 'requirements.txt').read_text().splitlines()
    installed = {f"{d.name}=={d.version}".lower() for d in distributions(path=[str(deps)])}
    if any(pin.lower() not in installed for pin in pins if pin and not pin.startswith('#')):
        print('Installing viewer dependencies in .deps ...', flush=True)
        run(sys.executable, '-m', 'pip', '--disable-pip-version-check', 'install',
            '--target', deps, '--upgrade', '-r', 'requirements.txt')

    worker = OCR / 'Scripts' / 'python.exe'
    if not worker.is_file():
        print('Creating the local PaddleOCR environment ...', flush=True)
        run(sys.executable, '-m', 'venv', OCR)
    print('Checking PaddleOCR dependencies ...', flush=True)
    # Let pip resolve missing transitive dependencies as well as the two pins.
    run(worker, '-m', 'pip', '--disable-pip-version-check', 'install',
        '--quiet', '-r', 'requirements-ocr.txt')
    run(worker, ROOT / 'ocr_worker.py', '--prepare')


if __name__ == '__main__':
    try:
        prepare()
    except subprocess.CalledProcessError as exc:
        raise SystemExit(f'Setup failed (exit {exc.returncode}). Check the Python installation and internet connection.')
