"""Render overlapping 432 dpi tiles and run the isolated OCR interpreter."""
import json
import hashlib
import time
import os
from pathlib import Path
import subprocess
import sys
import sysconfig
import tempfile

import cv2
import numpy as np
import pymupdf as pdf
from annotations import collect


def cad_batches(paths):
    """Group glyphs into label strips and pack undecoded strips into OCR images."""
    strokes = []
    for p in paths:
        a,b,c,d = p['rect']
        if max(c-a,d-b)>14:
            continue
        strokes.extend((i[1],i[2]) for i in p['items'] if i[0]=='l')
    if not strokes:
        return
    xy = np.array(strokes)
    origin = np.floor(xy.min(axis=(0,1)))-3
    w,h = np.ceil(xy.max(axis=(0,1))-origin+3).astype(int)
    if w*h>16000000:
        raise ValueError('CAD text bounds too large. Use full sheet OCR.')
    mask = np.zeros((h*2,w*2),np.uint8)
    for a,b in np.rint((xy-origin)*2).astype(np.int32):
        cv2.line(mask,tuple(a),tuple(b),255,1)
    decoded = collect(paths)
    crops = []
    for vertical in (False,True):
        kernel = np.ones((17,3) if vertical else (3,17),np.uint8)
        _,_,stats,_ = cv2.connectedComponentsWithStats(cv2.dilate(mask,kernel))
        for x,y,width,height,_ in stats[1:]:
            along,across = (height,width) if vertical else (width,height)
            if along<42 or not 9<=across<=38:
                continue
            left,top = origin+[x/2,y/2]
            right,bottom = left+width/2,top+height/2
            if along<190 and any(left<=l.x<=right and top<=l.y<=bottom for l in decoded):
                continue
            crops.append((int(left)-1,int(top)-1,int(right)+2,int(bottom)+2))
    # Each strip has a private offset, so predictions can return to page coordinates.
    image = np.full((1536,1536),255,np.uint8)
    mapping = []
    x=y=16
    row_height=0
    for left,top,right,bottom in sorted(crops,key=lambda r:r[1]-r[3]):
        for a in range(left,right,184):
            for b in range(top,bottom,184):
                width,height = min(244,right-a)*6,min(244,bottom-b)*6
                if x+width>1520:
                    x=16
                    y+=row_height+32
                    row_height=0
                if y+height>1520:
                    yield mapping,image
                    image = np.full_like(image,255)
                    mapping=[]
                    x=y=16
                    row_height=0
                roi = image[y:y+height,x:x+width]
                inside = ((xy[:,:,0]>=a)&(xy[:,:,0]<=a+width/6)&
                          (xy[:,:,1]>=b)&(xy[:,:,1]<=b+height/6)).any(axis=1)
                for p,q in np.rint((xy[inside]-[a,b])*6).astype(np.int32):
                    cv2.line(roi,tuple(p),tuple(q),0,2,cv2.LINE_AA)
                mapping.append([x,y,width,height,a,b])
                x+=width+32
                row_height=max(row_height,height)
    if mapping:
        yield mapping,image


def model_folder():
    if getattr(sys,'frozen',False):
        return Path(os.environ.get('BOQ_OCR_HOME',sys._MEIPASS))/'ocr-models'
    return Path(sysconfig.get_path('purelib'))/'rapidocr_onnxruntime/models'


def ocr_available():
    if getattr(sys,'frozen',False) and 'BOQ_OCR_HOME' in os.environ:
        root = model_folder().parent
        if not all((root/name).is_file() for name in (
                '.installed','onnxruntime/capi/onnxruntime_pybind11_state.pyd','onnxruntime/capi/onnxruntime.dll')):
            return False
    return all(any(model_folder().glob(f'*{kind}*.onnx')) for kind in ('det','rec'))


def backends(preference=None):
    config = Path(sys.executable).parent/'device.txt'
    default = config.read_text().strip() if getattr(sys,'frozen',False) and config.is_file() else 'auto'
    preference = (preference or os.environ.get('BOQ_OCR_DEVICE',default)).lower()
    if sys.platform=='darwin' and preference in ('auto','coreml'):
        return ('coreml','cpu')
    if sys.platform!='win32':
        return ('cpu',)
    if preference in ('auto','winml') and sys.getwindowsversion().build<26100:
        return ('dml','cpu')
    if preference in ('auto','winml'):
        return ('nvidia','amd','intel','dml','cpu')
    if preference in ('nvidia','amd','intel'):
        return (preference,'cpu')
    return ('cpu',)


def read_cache(entry):
    try:
        saved = json.loads(entry.read_text())
        if isinstance(saved,list) and all(isinstance(b,list) and len(b)==6 for b in saved):
            return saved
    except (OSError,ValueError):
        pass
    return None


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


def scan(page,paths,full=False,on_provider=None,on_failure=None,use_gpu=True):
    """Yield progress strings. Closing the iterator cancels and removes temp tiles."""
    start = time.monotonic()
    if not ocr_available():
        raise RuntimeError('OCR unavailable. Install or repair OCR in Options → Features.')
    if paths:
        identity = repr([(p['rect'],p['items']) for p in paths]).encode()
    else:
        identity = page.parent.tobytes(no_new_id=True)
    digest = hashlib.sha256(identity).hexdigest()
    key = f'onnx-v4-1.4.4-r1-{digest}-{page.number}-{int(full)}.json'
    cache = Path(os.environ.get('BOQ_OCR_CACHE') or Path(os.environ.get('LOCALAPPDATA',Path.home()))/'BOQBuilder'/'ocr')
    entry = cache/key
    saved = read_cache(entry)
    if saved is not None:
        if on_provider:
            on_provider('Cache · no inference')
        yield f'OCR cache hit · PP-OCRv4 · {len(saved)} text boxes'
        return saved
    del identity
    with tempfile.TemporaryDirectory(prefix='boq-ocr-') as tmp:
        folder = Path(tmp)
        locations = []
        targeted = bool(paths) and not full
        yield 'CAD first · locating undecoded labels' if targeted else 'Preparing full OCR'
        images = cad_batches(paths) if targeted else tiles(page,paths)
        for i,(location,image) in enumerate(images):
            (folder/f'{i}.png').write_bytes(cv2.imencode('.png',image)[1].tobytes())
            locations.append(location)
            yield f'Preparing OCR batch {i+1}'
        if not locations:
            yield 'CAD only · no undecoded text regions'
            return []
        (folder/'tiles.json').write_text(json.dumps(locations))
        failures = []
        for device in (backends() if use_gpu else ('cpu',)):
            if device=='cpu' and failures and on_failure:
                on_failure('OCR · CPU fallback · '+' / '.join(failures))
            try:
                if on_provider:
                    on_provider('Loading '+device.upper())
                result = yield from infer(folder,device,len(locations),start,on_provider)
                break
            except (OSError,RuntimeError,ValueError) as error:
                if device=='cpu':
                    raise
                detail = str(error).strip().splitlines()
                failures.append(device.upper()+' · '+(detail[-1][:300] if detail else type(error).__name__))
                try:
                    cache.mkdir(parents=True,exist_ok=True)
                    (cache/f'{device}-error.log').write_text(str(error),encoding='utf8')
                except OSError:
                    pass
                yield f'OCR · {device.upper()} unavailable, trying next backend'
        try:
            cache.mkdir(parents=True,exist_ok=True)
            with tempfile.NamedTemporaryFile(dir=cache,delete=False,mode='w') as out:
                json.dump(result,out)
            os.replace(out.name,entry)
        except OSError:
            pass
        return result


def clock(seconds):
    minutes,seconds = divmod(int(seconds),60)
    return f'{minutes:02d}:{seconds:02d}'


def infer(folder,device,total,start,on_provider=None):
    family = {'cpu':'ONNX Runtime','coreml':'Core ML','dml':'DirectML'}.get(device,'Windows ML')+' · PP-OCRv4'
    label = device.upper()
    for name in ('progress','active','result.json'):
        (folder/name).unlink(missing_ok=True)
    if getattr(sys,'frozen',False):
        command = [sys.executable,'--ocr-worker']
    else:
        command = [sys.executable,'-B',str(Path(__file__).with_name('ocr_worker.py'))]
    with (folder/'worker.log').open('wb') as log:
        proc = subprocess.Popen([*command,str(folder),device],cwd=folder,
                                stdout=log,stderr=subprocess.STDOUT,
                                creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
    try:
        active = None
        last_change = time.monotonic()
        done = 0
        while proc.poll() is None:
            now = time.monotonic()
            try:
                if active is None and (folder/'active').exists():
                    name = (folder/'active').read_text()
                    if name:
                        label = name
                        active = now
                        if on_provider:
                            on_provider(label)
                current = int((folder/'progress').read_text())
                if current!=done:
                    done = current
                    last_change = now
            except (OSError,ValueError):
                pass
            if device!='cpu' and now-last_change>240:
                raise RuntimeError(f'{device} stopped making progress for four minutes')
            eta = clock((now-active)*(total-done)/done) if done and active else 'estimating'
            phase = 'loading' if not active else 'batch'
            yield (f'{family} · {label} · {phase} {done}/{total} '
                   f'({done/total:.0%}) · elapsed {clock(now-start)} · remaining {eta}')
        if proc.returncode:
            raise RuntimeError((folder/'worker.log').read_text(errors='replace')[-900:] or
                               f'OCR process exited with {proc.returncode}')
        result = json.loads((folder/'result.json').read_text())
        label = (folder/'active').read_text()
        if on_provider:
            on_provider(label)
        yield f'{family} · {label} · {total}/{total} batches (100%) · elapsed {clock(time.monotonic()-start)}'
        return result
    finally:
        if proc.poll() is None:
            proc.kill()
            proc.wait()
