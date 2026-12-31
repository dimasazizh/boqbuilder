"""Grid calibration and Revu measurement annotations on a fresh sheet."""
import math
import re
import uuid
from collections import defaultdict
import pymupdf as pdf
from sizing import fields, DUCT, PIPE
from pathlib import Path


def schema(doc,marks):
    """Use the project's column definitions only, without importing annotations."""
    trades = {trade for subject,line,_ in marks if line
              for trade,pattern in [('Duct',DUCT),('Pipe',PIPE)] if pattern.fullmatch(subject)}
    if not trades:
        return
    if len(trades)>1:
        raise ValueError('The duct and pipe sheets use incompatible Revu columns. Export separately.')
    trade = trades.pop()
    key = 'BSIAnnotColumns'
    kind,ref = doc.xref_get_key(doc.pdf_catalog(),key)
    if kind=='null':
        folder = Path(__file__).parent/'samples/DWF'
        sample = next(folder.glob(f'*{trade}*#219.pdf'),None)
        if not sample and trade=='Pipe':
            # Unmarked CAD sheets and standalone builds have no Revu template.
            columns = doc.get_new_xref()
            doc.update_object(columns,'''[
                <</Subtype/Text/Name(Remarks)/DisplayOrder 2/Multiline false>>
                <</Subtype/Text/Name(Dia.)/DisplayOrder -1/Deleted true/Multiline false>>
                <</Subtype/Text/Name(Specification)/DisplayOrder 3/Multiline false>>
                <</Subtype/Text/Name(System)/DisplayOrder 0/Multiline false>>
                <</Subtype/Number/Name(Diameter)/DisplayOrder 1/Format/Normal/Precision 0/Totals false>>
            ]''')
            put(doc,doc.pdf_catalog(),BSIAnnotColumns=f'{columns} 0 R')
            return
        if not sample:
            raise ValueError(f'Missing {trade} Revu column template.')
        with pdf.open(sample) as src:
            def copy_object(match):
                obj = src.xref_object(int(match[1]))
                obj = re.sub(r'(\d+) 0 R',copy_object,obj)
                new = doc.get_new_xref()
                doc.update_object(new,obj)
                return f'{new} 0 R'
            ref = re.sub(r'(\d+) 0 R',copy_object,src.xref_get_key(src.pdf_catalog(),key)[1])
            put(doc,doc.pdf_catalog(),BSIAnnotColumns=ref)
    obj = doc.xref_object(int(ref.split()[0])) if ref.endswith(' R') else ref
    names = re.findall(r'/Name\s*\(([^)]*)',obj)
    if (trade=='Duct' and names[5:8]!=['D1','D2','Duct Area'] or
        trade=='Pipe' and names[3:5]!=['System','Diameter']):
        raise ValueError(f'Column definitions do not match the {trade} sample.')


def grid_scale(page, paths):
    spans = [defaultdict(float),defaultdict(float)]
    for path in paths:
        if not re.search(r'GRID|AXIS',path.get('layer') or '',re.I):
            continue
        for kind,*points in path['items']:
            if kind!='l':
                continue
            a,b = points
            for axis in (0,1):
                if a[axis]==b[axis]:
                    spans[axis][round(a[axis],1)] += math.dist(a,b)
    words = [(float(w),((x+r)/2,(y+b)/2)) for x,y,r,b,w,*_ in page.get_text('words')
             if re.fullmatch('[0-9]{3,6}',w)]
    matches = []
    grids = [sorted(x for x,v in lines.items() if v>page.rect[3-axis]*.12)
             for axis,lines in enumerate(spans)]
    for axis,coords in enumerate(grids):
        cross = grids[1-axis]
        if len(cross)<2:
            continue
        for a,b in zip(coords,coords[1:]):
            if b-a<10:
                continue
            chains = defaultdict(set)
            for value,xy in words:
                side = xy[1-axis]
                if a<xy[axis]<b and (0<cross[0]-side<150 or 0<side-cross[-1]<150):
                    chains[round(side)].add((xy[axis],value))
            for chain in chains.values():
                mm = sum(v for _,v in chain)
                if not mm:
                    continue
                # A grid bay can be dimensioned as e.g. 3300 + 4500.
                step = (b-a)/mm
                pos = a
                for center,value in sorted(chain):
                    if abs(center-pos-value*step/2)>min(4,step*value*.08):
                        break
                    pos += step*value
                else:
                    matches.append((mm*72/25.4/(b-a),axis,a,b,mm))
    # Require independent bays to agree. Repeated labels on one bay get one vote.
    groups = [{m[1:4]:m for m in matches if abs(m[0]/r-1)<.005} for r,*_ in matches]
    best = max(groups,key=len,default={})
    if len(best)<2 or any(len(g)>=2 and abs(next(iter(g.values()))[0]/
                                             next(iter(best.values()))[0]-1)>.01 for g in groups):
        return None
    nearest = min(best.values(),key=lambda m:m[3]-m[2])
    ratio,axis,a,b,mm = nearest
    if abs(ratio-round(ratio))<ratio*.002:
        ratio = round(ratio)
    return ratio,f'{mm:g} mm / {b-a:.1f} pt · {len(best)} bays'


def put(doc,xref,**values):
    for key,value in values.items():
        doc.xref_set_key(xref,key,str(value))


def calibrate(page,scale):
    doc = page.parent
    measure = doc.get_new_xref()
    doc.update_object(measure,'<<>>')
    factor = scale*.0254/72
    put(doc,measure,Type='/Measure',Subtype='/RL',R=f'(1 cm = {scale/100:g} m)',
        TargetUnitConversion='.0003527778')
    for key,unit in [('X','m'),('D','m'),('A','sq m'),('V','cu m'),('T',r'\260')]:
        c = factor if key=='X' else 1
        put(doc,measure,**{key:f'[<</Type/NumberFormat/U({unit})/C {c:.12f}/D 100/SS()>>]'})
    ref = f'{measure} 0 R'
    viewport = doc.get_new_xref()
    doc.update_object(viewport,'<<>>')
    put(doc,viewport,Type='/Viewport',BBox=doc.xref_get_key(page.xref,'MediaBox')[1],
        Measure=ref,NM=f'({uuid.uuid4().hex})')
    put(doc,page.xref,VP=f'[{viewport} 0 R]')
    return ref


def write_marks(page,marks,scale,templates,methods=None):
    doc = page.parent
    schema(doc,marks)
    ref = calibrate(page,scale) if scale else None
    groups = defaultdict(list)
    for subject,line,coords in marks:
        points = list(zip(coords[::2],coords[1::2]))
        if line:
            mark = page.add_polyline_annot(points)
            method = (methods or {}).get((subject,line,coords))
            direct = method and ('leader' in method or 'callout' in method) and 'connected' not in method
            mark.set_colors(stroke={'unresolved':(.9,.56,0),'reference conflict':(.81,.15,.52)}
                            .get(method,(0,.52,.32) if direct else (0,.55,.9)))
            value = sum(math.dist(a,b) for a,b in zip(points,points[1:]))*scale*.0254/72
            caption = f'{value:.2f} m'
            put(doc,mark.xref,IT='/PolyLineDimension',Measure=ref,MeasurementTypes=130,
                RiseDrop=0,Segments='false',AlignOnSegment='true')
        else:
            x,y = [(a+b)/2 for a,b in zip(*points)]
            mark = page.add_polygon_annot([(x,y-5.4),(x-4.677,y+2.7),(x+4.677,y+2.7)])
            mark.set_colors(stroke=(1,.25,.08),fill=(1,.25,.08))
            caption = '1'
            groups[subject].append(mark.xref)
            put(doc,mark.xref,IT='/PolygonCount',MeasurementTypes=128,CountStyle='/Triangle',
                CountScale='.6',Version=1,NumCounts=1,BBMeasure=ref or 'null')
        label,columns = templates.get((subject,line),(subject,'[]'))
        derived = fields(subject,value) if line else None
        if derived:
            label,values = derived
            columns = '['+''.join(pdf.get_pdf_str(v) for v in values)+']'
        mark.set_info(title='BOQBuilder',subject=subject,content=label+'\r'+caption)
        mark.update()
        put(doc,mark.xref,Label=pdf.get_pdf_str(label),BSIColumnData=columns,NM=f'({uuid.uuid4().hex})')
    for subject,ids in groups.items():
        if len(ids)<2:
            continue
        names = ' '.join('/'+doc.xref_get_key(i,'NM')[1] for i in ids)
        put(doc,ids[0],GroupNesting=f'[{pdf.get_pdf_str(subject)} {names}]')
        for i in ids:
            label = doc.xref_get_key(i,'Label')[1]
            put(doc,i,NumCounts=len(ids),Contents=pdf.get_pdf_str(label+'\r'+str(len(ids))))
            if i!=ids[0]:
                put(doc,i,IRT=f'{ids[0]} 0 R',RT='/Group')
