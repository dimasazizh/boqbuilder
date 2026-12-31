"""Render overlapping 432 dpi tiles and run the isolated OCR interpreter."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

import cv2
import numpy as np
import pymupdf as pdf


def runtime():
    if getattr(sys,'frozen',False):
        root = Path(sys.executable).parent/'ocr'
        script = root/'ocr_worker.py'
    else:
        root = Path(__file__).parent/'build/ocr'
        script = Path(__file__).parent/'ocr_worker.py'
    return root/'Scripts/python.exe',script


def tiles(page,paths):
    for top in range(0,int(page.rect.height)+1,216):
        for left in range(0,int(page.rect.width)+1,216):
            rect = pdf.Rect(left,top,left+288,top+288) & page.rect
            if min(rect.width,rect.height)<8:
                continue
            if paths:
                # Render annotation strokes in black without furniture or Revu marks.
                image = np.full((1728,1728),255,np.uint8)
                count = 0
                for path in paths:
                    a,b,c,d = path['rect']
                    if c<left or d<top or a>rect.x1 or b>rect.y1:
                        continue
                    for item in path['items']:
                        if item[0]!='l':
                            continue
                        p,q = [(round(6*(x-left)),round(6*(y-top))) for x,y in item[1:]]
                        cv2.line(image,p,q,0,2,cv2.LINE_AA)
                        count+=1
                if count<3:
                    continue
            else:
                pix = page.get_pixmap(matrix=pdf.Matrix(6,6),clip=rect,colorspace=pdf.csGRAY,annots=False)
                image = np.frombuffer(pix.samples,np.uint8).reshape(pix.height,pix.width)
            yield (left,top,6),image


def scan(page,paths):
    """Yield progress strings. Closing the iterator cancels and removes temp tiles."""
    python,worker = runtime()
    if not python.exists() or not worker.exists():
        raise RuntimeError('PaddleOCR is unavailable. Run Launch.cmd for source setup or use an OCR-enabled build.')
    with tempfile.TemporaryDirectory(prefix='boq-ocr-') as tmp:
        folder = Path(tmp)
        locations = []
        for i,(location,image) in enumerate(tiles(page,paths)):
            (folder/f'{i}.png').write_bytes(cv2.imencode('.png',image)[1].tobytes())
            locations.append(location)
            yield f'Preparing tile {i+1}'
        if not locations:
            return []
        (folder/'tiles.json').write_text(json.dumps(locations))
        env = os.environ.copy()
        env['PYTHONUTF8']='1'
        frozen = os.name=='nt' and getattr(sys,'frozen',False)
        if frozen:
            import ctypes
            ctypes.windll.kernel32.SetDllDirectoryW(None)
            env['PATH'] = os.pathsep.join(p for p in env.get('PATH','').split(os.pathsep)
                                         if not p.lower().startswith(sys._MEIPASS.lower()))
        try:
            with (folder/'worker.log').open('wb') as log:
                proc = subprocess.Popen([str(python),'-I',str(worker),tmp],cwd=tmp,
                                        env=env,stdout=log,stderr=subprocess.STDOUT,
                                        creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
        finally:
            if frozen:
                ctypes.windll.kernel32.SetDllDirectoryW(sys._MEIPASS)
        try:
            while proc.poll() is None:
                try:
                    done = (folder/'progress').read_text()
                except OSError:
                    done = '0'
                yield f'PaddleOCR {done}/{len(locations)}'
            if proc.returncode:
                raise RuntimeError((folder/'worker.log').read_text(errors='replace')[-900:] or
                                   f'OCR process exited with {proc.returncode}')
            return json.loads((folder/'result.json').read_text())
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait()
