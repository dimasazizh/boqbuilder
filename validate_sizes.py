"""Score exact subject agreement on the same held-out pages as learn.py."""
import csv
import json
import re
from pathlib import Path
from collections import defaultdict
from learn import ROOT, MODEL, TEST, library, detect, length, masks, overlap, pdf
from takeoff import grid_scale, export
from sizing import assign, fields, pipe_routes, PIPE_LAYERS
from annotations import collect
from drawing_ocr import scan


def keyed(rows,exact):
    return [[r[1] if exact else r[0],*r[1:]] for r in rows]


def score(rows,reference):
    mask = masks(reference)
    return [length(r)*overlap(r,mask) for r in rows]


def audit_manual(folder):
    with (folder/'manual-conflicts.csv').open('w',newline='') as f:
        writer = csv.writer(f)
        writer.writerow(['Trade','Floor','Subject','Column size','Revu ID','X','Y'])
        for trade in ('Duct','Pipe'):
            with pdf.open(next((ROOT/'samples/DWF').glob(f'*{trade}*#219.pdf'))) as doc:
                for page in doc:
                    if page.get_label() not in TEST:
                        continue
                    for a in page.annots(types=[7]):
                        subject = a.info['subject']
                        vals = re.findall(r'\(([^)]*)\)',doc.xref_get_key(a.xref,'BSIColumnData')[1])
                        size = 'x'.join(vals[5:7]) if trade=='Duct' else ''.join(vals[4:5])
                        if not size or not subject.endswith(' '+size):
                            writer.writerow([trade,page.get_label(),subject,size,a.info['id'],*a.vertices[0]])


def run(ocr=False,network=False):
    import time
    suffix = ('-network' if network else '')+('-ocr' if ocr else '')
    folder = ROOT/'outputs'/('size-validation'+suffix)
    folder.mkdir(exist_ok=True)
    audit_manual(folder)
    with (folder/'floors.csv').open('w',newline='') as summary, (folder/'subjects.csv').open('w',newline='') as detail, (folder/'routes.csv').open('w',newline='') as audit:
        floors,subjects,routes = map(csv.writer,(summary,detail,audit))
        floors.writerow('Trade Floor Source Manual_m Auto_m Sized_m System_match_m Sized_system_match_m Exact_m Manual_exact_covered_m'.split())
        subjects.writerow('Trade Floor Subject Manual_runs Auto_runs Revu_m Manual_plan_m Auto_plan_m Difference_m Manual_area_m2 Auto_area_m2'.split())
        routes.writerow('Trade Floor Subject Size_source Length_m System_match_m Exact_m Start_x Start_y'.split())
        for trade in ['Duct','Pipe']:
            if network and trade!='Pipe':
                continue
            bank = None if network else library(trade)
            with pdf.open(next((ROOT/'samples/DWF').glob(f'*{trade}*#219.pdf'))) as doc:
                for page in doc:
                    floor = page.get_label()
                    if floor not in TEST:
                        continue
                    paths = page.get_cdrawings()
                    text_paths = [p for p in paths if p.get('layer')=='0-MSP-VAC-TEXT']
                    boxes = []
                    if ocr:
                        job = scan(page,text_paths)
                        while True:
                            try:
                                progress = next(job)
                            except StopIteration as done:
                                boxes = done.value
                                break
                            if progress.startswith(('ONNX','Windows ML','OCR ·')):
                                time.sleep(.2)
                    labels = collect(text_paths,boxes)
                    if network:
                        from takeoff import layers
                        lines = layers(page,paths)
                        raw = [[system,name,None,[line[:2],line[2:]]]
                               for name,system in PIPE_LAYERS.items() for line in sorted(lines.get(name,()))]
                        source = 'CAD'
                    else:
                        source,raw = detect(trade,page,bank)
                    if trade=='Pipe' and source=='CAD':
                        sized = list(pipe_routes(raw,text_paths,labels))
                        guesses = [[fields(s,0)[0] if fields(s,0) else s,s,m,v] for s,m,v in sized]
                    else:
                        sized = list(assign(trade,source,raw,text_paths,labels))
                        guesses = [[r[0],subject,method,pts] for r,(subject,method,pts) in zip(raw,sized)]
                    if floor in ('L56','L41'):
                        target = folder/f'{trade}-{floor}.pdf'
                        marks = [(s,True,tuple(v for p in pts for v in p)) for s,_,pts in sized]
                        import tempfile
                        with tempfile.TemporaryDirectory(dir=folder) as tmp:
                            copy = Path(tmp)/target.name
                            export(doc,page.number,marks,grid_scale(page,paths)[0],copy,
                                   {mark:r[1] for mark,r in zip(marks,sized)})
                            for ext in ('.pdf','.csv'):
                                copy.with_suffix(ext).replace(target.with_suffix(ext))
                    manual = json.loads((MODEL/f'{trade}-219-{floor}.json').read_text())
                    matched = score(guesses,manual)
                    exact = score(keyed(guesses,True),keyed(manual,True))
                    covered = score(keyed(manual,True),keyed(guesses,True))
                    total = [sum(map(length,manual)),sum(map(length,guesses)),0,sum(matched),0,sum(exact),sum(covered)]
                    for r,m,e in zip(guesses,matched,exact):
                        if fields(r[1],0):
                            total[2]+=length(r)
                            total[4]+=m
                        routes.writerow([trade,floor,r[1],r[2],round(length(r),4),round(m,4),round(e,4),*r[3][0]])
                    floors.writerow([trade,floor,source,*[round(v,4) for v in total]])
                    totals = defaultdict(lambda:[0]*8)
                    for idx,rows in enumerate([manual,guesses]):
                        for row in rows:
                            rec = totals[row[1]]
                            rec[idx]+=1
                            if idx==0:
                                rec[2]+=row[2]
                            rec[3+idx]+=length(row)
                            rec[5]+=length(row)*(1 if idx else -1)
                            data = fields(row[1],length(row))
                            if data and trade=='Duct':
                                rec[6+idx]+=float(data[1][7])
                    for subject,rec in sorted(totals.items()):
                        subjects.writerow([trade,floor,subject,*[round(v,3) for v in rec]])
                    print(trade,floor,len(guesses),flush=True)


if __name__=='__main__':
    import argparse
    parser = argparse.ArgumentParser()
    parser.add_argument('--ocr',action='store_true',help='Include local ONNX OCR')
    parser.add_argument('--network',action='store_true',help='Score Trace pipe network independently of floor transfer')
    run(**vars(parser.parse_args()))
