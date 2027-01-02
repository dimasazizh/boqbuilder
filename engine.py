"""Private JSON-lines worker for the desktop app. Keep all MuPDF access serial."""
import base64
import json
import os
from pathlib import Path
import sys
import time

from annotations import collect
from drawing_ocr import ocr_available, scan
from legend import route_color, route_status
from sizing import assign, pipe_routes, PIPE_LAYERS, CODES, PIPE
from takeoff import pdf, layers, grid_scale, symbol_template, symbols, centers, export_sheets


def send(**message):
    print('BOQ:' + json.dumps(message, allow_nan=False, separators=(',', ':')), flush=True)


def recognize(page, paths, full, use_gpu=True):
    job = scan(page, paths, full, on_provider=lambda name: send(provider=name),
               on_failure=lambda reason: send(fallback=reason),use_gpu=use_gpu)
    try:
        while True:
            progress = next(job)
            send(progress=progress)
            if sys.stdin.readline().strip() != 'continue':
                raise RuntimeError('OCR cancelled')
            if progress.startswith(('ONNX','Windows ML','Core ML','OCR ·')):
                time.sleep(.12)
    except StopIteration as result:
        return result.value
    finally:
        job.close()


def mark(subject, line, points, method=''):
    coords = list(map(float, points))
    match = PIPE.fullmatch(subject)
    return dict(subject=subject, line=line, coords=coords, method=method,
                color=route_color(method, coords) if line else '#ff451e',
                status=route_status(method, coords), code=match[1] if match else CODES.get(subject))


def png(page, zoom, clip=None, annotations=False):
    bounds = page.rect if clip is None else pdf.Rect(clip) & page.rect
    if bounds.is_empty or not 0 < zoom or bounds.get_area()*zoom**2 > 24000000:
        raise ValueError('Invalid render bounds')
    pix = page.get_pixmap(matrix=pdf.Matrix(zoom, zoom), clip=bounds, annots=annotations)
    return base64.b64encode(pix.tobytes('png')).decode('ascii')


def snap_segments(paths):
    """Flat page-space segments, including paths without named CAD layers."""
    for path in paths:
        for kind,*args in path['items']:
            if kind == 'l':
                points = args
            elif kind == 're':
                x,y,r,b = args[0]
                points = [(x,y),(r,y),(r,b),(x,b),(x,y)]
            elif kind == 'qu':
                quad = args[0]
                a,b,c,d = zip(quad[::2],quad[1::2]) if len(quad)==8 else quad
                points = [a,b,d,c,a]
            elif kind == 'c':
                points = []
                for i in range(13):
                    t = i/12
                    u = 1-t
                    points.append(tuple(u**3*a+3*u*u*t*b+3*u*t*t*c+t**3*d
                                        for a,b,c,d in zip(*args)))
            else:
                continue
            for a,b in zip(points,points[1:]):
                yield from a
                yield from b


class Engine:
    doc = None
    index = None

    def request(self, q):
        op = q['op']
        if op == 'ocr_status':
            return ocr_available()
        if op == 'model_home':
            os.environ['BOQ_MODEL_HOME'] = q['folder']
            os.environ['BOQ_OCR_CACHE'] = q['cache']
            if q.get('ocrHome'):
                os.environ['BOQ_OCR_HOME'] = q['ocrHome']
            return True
        if op == 'library':
            import mep
            return mep.library(q.get('modelId'))
        if op == 'export':
            sheets = []
            for item in q['pages']:
                scale = item['scale']
                if scale and not all(0 < v < 100000 for v in scale):
                    raise ValueError('Invalid scale')
                props = {(m['subject'],m['line'],tuple(m['coords'])):m for m in item['marks']}
                labels = {k:m['label'] for k,m in props.items() if m.get('label')}
                methods = {k:m.get('method','') for k,m in props.items()}
                sheets.append((item['page'],list(props),scale,methods,item['precision'],labels,props))
            targets = [Path(q[key]) if q.get(key) else None for key in ('pdfPath','csvPath')]
            if any(path and path.exists() for path in targets):
                raise ValueError('Choose a new output name.')
            export_sheets(self.doc,sheets,*targets,q['whole'])
            return True
        if op == 'boq':
            import mep
            return mep.boq(q['target'],q['pages'],q['compare'])
        if op == 'open':
            doc = pdf.open(q['path'])
            try:
                if not doc.is_pdf or doc.needs_pass or not len(doc):
                    raise ValueError('Select an unlocked PDF with at least one page.')
                bookmarks = [dict(level=l, title=t, page=n-1) for l,t,n in doc.get_toc()
                             if 1 <= n <= len(doc)]
            except Exception:
                doc.close()
                raise
            if self.doc is not None:
                self.doc.close()
            self.doc, self.index = doc, None
            model_dir = Path(__file__).resolve().parent/'outputs/model'
            legacy = any((model_dir/name).is_file() for name in ('Duct.json','Pipe.json'))
            return dict(count=len(doc), bookmarks=bookmarks, ocr=ocr_available(), legacy=legacy)

        index = q['page']
        page = self.doc[index]
        if op == 'thumb':
            factor = max(.5,min(3,q.get('factor',1)))
            return png(page, factor*min(156/page.rect.width,110/page.rect.height))
        if op == 'find':
            for offset in range(len(self.doc) if q.get("all",True) else 1):
                n = (index+offset) % len(self.doc)
                hits = self.doc[n].search_for(q['text'])
                if hits:
                    return dict(page=n, hits=[list(r) for r in hits])
            return dict(page=-1, hits=[])

        rotation = page.rotation
        try:
            angle = q['angle'] if op == 'render' else 0
            if rotation != angle:
                page.set_rotation(angle)
            if op == 'render':
                return png(page, q['zoom'], q['clip'], q.get('annotations',False))
            if op == 'template':
                self.reference = symbol_template(page,q['box'])
                return True
            if self.index != index:
                paths = page.get_cdrawings()
                lines = layers(page, paths)
                grid = grid_scale(page, paths)
                self.paths = [p for p in paths if p.get('layer')=='0-MSP-VAC-TEXT']
                self.lines, self.grid = lines, grid
                self.mep_lines = None
                self.segments = list(snap_segments(paths))
                self.index = index
            if op == 'learn':
                import mep
                return mep.learn_selected(page,q['marks'],self.model_lines(page))
            if op == 'ratio':
                return self.grid[0] if self.grid else 0
            if op == 'sheet':
                ratio, evidence = self.grid or (0, 'No confirmed grid')
                return dict(width=page.rect.width, height=page.rect.height, angle=rotation,
                            ratio=ratio, evidence=evidence, layers=sorted(self.lines), segments=self.segments)
            if op == 'symbols':
                return [mark(q['subject'],False,box) for box in symbols(page,None,q['threshold'],self.reference)]
            if op == 'trace':
                return self.trace(page,q)
            raise ValueError('Unknown request')
        finally:
            if page.rotation != rotation:
                page.set_rotation(rotation)

    def model_lines(self,page):
        if self.mep_lines is None:
            import mep
            self.mep_lines = mep.training_lines(page,self.lines)
        return self.mep_lines

    def trace(self, page, q):
        send(provider='MEP · CAD · CPU' if q['mode']=='auto' else 'CAD only')
        mode, layer, trade = q['mode'], q['layer'], q['subject']
        if mode in ('lines','pair'):
            lines = self.lines.get(layer,())
            if not 1 <= len(lines) <= 5000:
                raise ValueError('Choose a layer with 1–5000 straight segments.')
            if mode == 'pair' or layer not in PIPE_LAYERS:
                items = centers(lines) if mode == 'pair' else sorted(lines)
                return dict(marks=[mark(trade,True,c) for c in items], labels=None)
        if mode == 'auto':
            import mep
            model = None if q.get('modelId')=='legacy' else mep.read_model(q.get('modelId'))
            if model:
                send(provider='MEP · PDF and CAD · CPU')
                items = []
                def notify(message,completed=0,total=0):
                    send(progress=message,completed=completed,total=total)
                    if sys.stdin.readline().strip()!='continue':
                        raise RuntimeError('AUTO TRACE cancelled')
                selected = None if q.get('allSystems') else trade
                notify('Preparing CAD geometry')
                lines = self.model_lines(page)
                from gpu_images import Images
                def report(label):
                    if 'CPU fallback' in label:
                        send(fallback='AUTO TRACE · '+label)
                        label = label.split('CPU fallback')[0]+'CPU fallback'
                    send(provider='MEP · '+label)
                images = Images(report) if q.get('useGpu',True) else None
                if images is None:
                    send(provider='MEP · CPU · GPU acceleration disabled')
                try:
                    for name,line,coords,method,source in mep.trace(page,lines,model,selected,notify,images):
                        item = mark(name,line,coords,method)
                        item.update(layer=source,status='unresolved')
                        items.append(item)
                finally:
                    if images:
                        images.close()
                return dict(marks=items,labels=None)
            import learn
            learn.MODEL = learn.ROOT/'outputs/model' if q.get('modelId')=='legacy' else learn.active_model()
            if trade not in ('Duct','Pipe'):
                raise ValueError('Choose Duct or Pipe for AUTO TRACE.')
            if not (learn.MODEL/f'{trade}.json').exists():
                raise ValueError('Choose a training folder and run Train model before AUTO TRACE.')
        boxes = recognize(page,self.paths,q['full'],q.get('useGpu',True)) if q['ocr'] else []
        labels = list(collect(self.paths,boxes))
        routes = []
        if mode == 'auto':
            send(provider='MEP · Legacy route detection · CPU')
            send(progress='Detecting routes')
            if sys.stdin.readline().strip()!='continue':
                raise RuntimeError('AUTO TRACE cancelled')
            source, rows = learn.detect(trade,page)
            if trade == 'Pipe' and source == 'CAD':
                routes = pipe_routes(rows,self.paths,labels)
            else:
                routes = assign(trade,source,rows,self.paths,labels)
        elif mode in ('network','lines'):
            rows = [[system,name,None,[c[:2],c[2:]]] for name,system in PIPE_LAYERS.items()
                    if mode == 'network' or name == layer for c in sorted(self.lines.get(name,()))]
            if not rows:
                raise ValueError('No CHWS, CHWR or DR pipe layers on this sheet.')
            routes = pipe_routes(rows,self.paths,labels)
        return dict(marks=[mark(name,True,[v for p in points for v in p],method)
                           for name,method,points in routes],
                    labels=[dict(x=float(l.x),y=float(l.y),text=f'{l.code} {l.size}',
                                 source=f'{l.source} {l.confidence:.0%}', conflict=bool(l.conflict),
                                 uncertain=bool(l.confidence<.8),
                                 leader=[float(v) for p in (l.leader or []) for v in p]) for l in labels])


if __name__ == '__main__':
    if sys.argv[1:2] == ['--train']:
        from mep import run_training
        run_training(*sys.argv[2:])
    elif sys.argv[1:2] == ['--gpu-images']:
        from gpu_images import worker
        worker()
    elif sys.argv[1:2] == ['--fit-gpu']:
        from gpu_fit import fit
        fit(sys.argv[2])
    elif sys.argv[1:2] == ['--check-ocr']:
        from winml_ocr import model
        with model('cpu'):
            pass
    elif sys.argv[1:2] == ['--ocr-worker']:
        from ocr_worker import main
        main(*sys.argv[2:])
    else:
        pdf.TOOLS.mupdf_display_warnings(False)
        engine = Engine()
        for line in sys.stdin:
            try:
                send(result=engine.request(json.loads(line)))
            except Exception as error:
                send(error=str(error) or type(error).__name__)
