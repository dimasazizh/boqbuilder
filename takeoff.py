import csv
import math
from pathlib import Path
from collections import defaultdict
import cv2
import numpy as np
import pymupdf as pdf
from revu import measured_area, grid_scale, write_marks, measured_length


def symbol_image(page):
    scale = min(3, (24000000 / page.rect.get_area()) ** .5)
    pix = page.get_pixmap(matrix=pdf.Matrix(scale, scale), colorspace=pdf.csGRAY, annots=False)
    gray = np.frombuffer(pix.samples, np.uint8).reshape(pix.height, pix.width)
    return gray, scale


def symbol_template(page, box):
    gray, scale = symbol_image(page)
    x, y, r, b = [round(v * scale) for v in box]
    w, h = r-x, b-y
    template = gray[y:b, x:r]
    if min(w,h) < 7 or max(w,h) > 700 or template.std() < 4:
        raise ValueError("Draw a tight box around one distinct symbol.")
    return template.copy(),scale


def symbols(page, box, threshold, reference=None):
    template, original = reference or symbol_template(page,box)
    gray, scale = symbol_image(page)
    if scale != original:
        template = cv2.resize(template,None,fx=scale/original,fy=scale/original)
    h,w = template.shape
    if h>gray.shape[0] or w>gray.shape[1]:
        return
    scores = cv2.matchTemplate(gray, template, cv2.TM_CCOEFF_NORMED)
    for _ in range(500):
        _, score, _, (i,j) = cv2.minMaxLoc(scores)
        if score < threshold:
            return
        yield tuple(v/scale for v in (i,j,i+w,j+h))
        scores[max(0,j-h//2):j+h//2+1, max(0,i-w//2):i+w//2+1] = -1


def layers(page,paths=None):
    lines = defaultdict(set)
    dashed = defaultdict(list)
    for path in page.get_cdrawings() if paths is None else paths:
        name = path.get("layer")
        if not name or "s" not in path["type"]:
            continue
        pipe = name in ('0-MSP-VAC-CHWS','0-MSP-VAC-CHWR','0-MSP-VAC-DR')
        if pipe and path['type']!='s':
            continue  # filled valve and fitting symbols
        for item in path["items"]:
            if item[0]!='l':
                continue
            a,b = sorted(item[1:])
            if pipe and math.dist(a,b)>=1 and (a[0]==b[0] or a[1]==b[1]):
                vertical = a[0]==b[0]
                along = 1 if vertical else 0
                dashed[name,vertical,round(a[1-along],1)].append((a[along],b[along]))
            elif math.dist(a,b) >= (2 if pipe else 8):
                lines[name].add(a+b)
    for (name,vertical,fixed),pieces in dashed.items():
        pieces.sort()
        runs = []
        gap = {'0-MSP-VAC-DR':7.08,'0-MSP-VAC-CHWR':3.4}.get(name)
        for start,end in pieces:
            if runs:
                delta = start-runs[-1][1]
                if delta<=.02 or (gap and abs(delta-gap)<.18):
                    runs[-1][1] = max(runs[-1][1],end)
                    continue
            runs.append([start,end])
        for start,end in runs:
            if end-start>=2:
                lines[name].add((fixed,start,fixed,end) if vertical else (start,fixed,end,fixed))
    return lines


def centers(lines):
    # Pair parallel edges with nearly coincident endpoints along the run.
    groups = defaultdict(list)
    for x,y,r,b in lines:
        if abs(x-r)<.25:
            groups[True].append((x,y,b))
        elif abs(y-b)<.25:
            groups[False].append((y,x,r))
    for vertical, edges in groups.items():
        edges.sort()
        used = set()
        for i,(a,start,end) in enumerate(edges):
            if i in used:
                continue
            for j in range(i+1,len(edges)):
                z,s,e = edges[j]
                if z-a > min(40,end-start):
                    break
                if j in used or z-a < 1 or max(abs(start-s),abs(end-e)) > 1:
                    continue
                used.add(j)
                m = (a+z)/2
                yield (m,start,m,end) if vertical else (start,m,end,m)
                break


def export(doc, index, marks, scale, target, methods=None, precision=2, labels=None, properties=None):
    export_sheets(doc,[(index,marks,scale,methods,precision,labels,properties)],target,target.with_suffix('.csv'),False)


def export_sheets(doc,sheets,pdf_path,csv_path,whole):
    for _,marks,scale,*_ in sheets:
        if not scale and any(line or len(c)>4 for _,line,c in marks):
            raise ValueError("Enter the page scale before exporting lengths or areas.")
    if pdf_path:
        with pdf.open(stream=doc.tobytes(),filetype='pdf') as out:
            if not whole:
                out.select([sheets[0][0]])
            for index,marks,scale,methods,precision,labels,properties in sheets:
                if not marks:
                    continue
                page = out[index if whole else 0]
                if not whole:
                    out.xref_set_key(page.xref,'Annots','[]')
                    page = out.reload_page(page)
                write_marks(page,marks,scale,annotation_templates(doc,index),methods,precision,labels,properties)
            out.save(pdf_path,garbage=3,deflate=True)
    if csv_path:
        with csv_path.open('x',encoding='utf-8-sig',newline='') as stream:
            writer = csv.writer(stream,delimiter=';')
            writer.writerow(["Subject","Measurement","Measurement Unit","Page Label","X1","Y1","X2","Y2","Vertices",
                             "Label","D1","D2","Duct Area","System","Diameter","Size source","Status","Color"])
            write_rows(doc,sheets,writer)


def annotation_templates(doc,index):
    templates = {}
    source = doc[index]
    for a in source.annots(types=[6,7]):
        intent = doc.xref_get_key(a.xref,'IT')[1]
        if intent in ('/PolygonCount','/PolyLineDimension'):
            key = (a.info['subject'],intent=='/PolyLineDimension')
            label = doc.xref_get_key(a.xref,'Label')[1]
            columns = doc.xref_get_key(a.xref,'BSIColumnData')[1]
            entry = (label if label!='null' else key[0],columns)
            if key in templates and templates[key]!=entry:
                entry = (key[0],'[]')
            templates[key] = entry
    return templates


def write_rows(doc,sheets,writer):
    from sizing import fields
    for index,marks,scale,methods,_,labels,properties in sheets:
        rows = []
        page_label = doc[index].get_label() or index+1
        for label, line, coords in marks:
            if line:
                points = list(zip(coords[::2],coords[1::2]))
                length = measured_length(points,scale)
                value = round(length, 4)
                unit = "m"
            elif len(coords)>4:
                value,unit = round(measured_area(coords,scale),4),"m²"
            else:
                value, unit = 1, "Count"
            rows.append([label,value,unit,page_label,*coords[:2],*coords[-2:],str(coords)])
        for mark,row in zip(marks,rows):
            data = fields(row[0],row[1]) if row[2]=='m' else None
            extra = ['']*6
            if data:
                label,values = data
                extra = [label]+(values[5:8]+['',''] if len(values)>5 else ['','','']+values[3:5])
            if labels and mark in labels:
                extra[0] = labels[mark]
            info = (properties or {}).get(mark,{})
            writer.writerow(row+extra+[(methods or {}).get(mark,''),info.get('status'),info.get('color')])
