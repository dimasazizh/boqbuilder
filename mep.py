"""Local MEP training and takeoff, independent of tower revisions."""
import base64
import csv
import hashlib
import json
import math
import os
from pathlib import Path
import re
import subprocess
import sys
from collections import Counter, defaultdict

import cv2
import numpy as np
import pymupdf as pdf
from revu import measured_area, measured_length
from takeoff import centers, layers, symbol_image
from learn import active_model, progress
from gpu_images import Images, peaks, failure_reason

# Exact layer mappings supplied by the project take priority over these tokens.
SYSTEMS = {
    'HVAC': 'DUCT SAD RAD FAD EAD KED PAD SED SA RA EA FA SUPPLY RETURN EXHAUST',
    'ACV piping': 'ACV CHWS CHWR CWS CWR VRF VRV REFRIGERANT CONDENSATE',
    'Plumbing': 'PLUMB PLUMBING DCW DHW HWS HWR SAN VENT DRAIN DR STORM RWP SOIL WASTE',
    'Fire protection': 'FP FIRE SPR SPRINKLER HYDRANT FFL',
    'Electrical': 'TRAY CONDUIT BUSWAY CABLE LIGHTING POWER',
    'Low voltage': 'ELV DATA TELECOM BMS CCTV',
    'Medical gas': 'MEDGAS OXYGEN VACUUM',
}
TOKENS = {t:system for system,words in SYSTEMS.items() for t in words.split()}
LEGEND = re.compile(r'\b(legends?|symbols?|legenda)\b',re.I)


def default_rule(layer):
    parts = re.findall('[A-Z0-9]+',layer.upper())
    if set(parts).intersection('TEXT NOTE DIMS DIM ANNO HATCH SYMBOL EQUIP FIXTURE TAG'.split()):
        return None
    for token in reversed(parts):
        if token in TOKENS:
            system = TOKENS[token]
            duct = system=='HVAC'
            return dict(subject=token+' duct' if duct and token!='DUCT' else token,
                        system=system,kind='duct' if duct else 'line')
    return None


def table(folder,name):
    file = folder/name
    if file.exists():
        with file.open(encoding='utf-8-sig',newline='') as src:
            for row in csv.DictReader(src):
                yield {k:(v or '').strip() for k,v in row.items() if k}


def safe(name):
    return bool(name and name[0] not in '=+-@' and len(name)<=180)


def examples(page):
    for annot in page.annots(types=[3,4,5,6,7,13]):
        name = (annot.info.get('subject') or '').strip()
        if not safe(name):
            continue
        if annot.type[0] in (3,7):
            coords = [v for point in annot.vertices or [] for v in point]
            if len(coords)>=4:
                yield dict(subject=name,line=True,coords=coords)
        elif annot.type[0]!=6 or page.parent.xref_get_key(annot.xref,'IT')[1]=='/PolygonCount':
            yield dict(subject=name,line=False,coords=list(annot.rect))


def legend_rows(page,image):
    # A row consists of a compact ink component immediately left of a text span.
    gray,z = image
    for block in page.get_text('dict',flags=0)['blocks']:
        for line in block.get('lines',[]):
            name = ' '.join(s['text'].strip() for s in line['spans']).strip()
            if not safe(name) or LEGEND.fullmatch(name):
                continue
            x,y,_,b = line['bbox']
            h = max(b-y,5)
            left,top = max(0,int((x-7*h)*z)),max(0,int((y-.45*h)*z))
            crop = gray[top:int((b+.45*h)*z),left:max(0,int((x-.15*h)*z))]
            if min(crop.shape)<8:
                continue
            mask = (crop<160).astype(np.uint8)
            mask[:,mask.mean(axis=0)>.95] = 0
            mask[mask.mean(axis=1)>.95,:] = 0
            blobs = cv2.dilate(mask,np.ones((3,max(3,int(.3*h*z))),np.uint8))
            n,_,stats,_ = cv2.connectedComponentsWithStats(blobs)
            candidates = [(i+w,i,j,w,t) for i,j,w,t,_ in stats[1:n]
                          if min(w,t)>=.45*h*z and w<=5*h*z and .2<w/t<5]
            if candidates:
                _,i,j,w,t = max(candidates)
                yield dict(subject=name,line=False,coords=[(left+i)/z,(top+j)/z,
                           (left+i+w)/z,(top+j+t)/z],legend=True)


def sample_key(page,line,coords):
    key = json.dumps([str(page.parent.name),page.number,line,[round(float(v),2) for v in coords]])
    return hashlib.sha256(key.encode()).hexdigest()


def extract(page,marks,lines,image=None,images=None):
    # Spatial index avoids comparing every annotated route to every CAD segment.
    index = defaultdict(list)
    for layer,segments in (lines.items() if any(m["line"] for m in marks) else ()):
        for a,b,c,d in segments:
            length = math.hypot(c-a,d-b)
            steps = max(1,math.ceil(length/16))
            for cell in {(int((a+(c-a)*i/steps)//16),int((b+(d-b)*i/steps)//16)) for i in range(steps+1)}:
                index[cell].append((layer,a,b,(c-a)/length,(d-b)/length,length))
    patches = []
    for m in marks:
        coords = m['coords']
        name = m['subject'].strip()
        if not safe(name):
            continue
        item = dict(subject=name,rejected=(m.get('status') or '').casefold()=='rejected')
        if m['line']:
            votes = Counter()
            pts = list(zip(coords[::2],coords[1::2]))
            for (x,y),(r,b) in zip(pts,pts[1:]):
                length = math.hypot(x-r,y-b)
                if not length:
                    continue
                u,v = (x+r)/2,(y+b)/2
                near = []
                for i in range(int(u//16)-1,int(u//16)+2):
                    for j in range(int(v//16)-1,int(v//16)+2):
                        for key,a,t,dx,dy,size in index[i,j]:
                            dist = abs((u-a)*dy-(v-t)*dx)
                            if (dist<=12 and -1<=(u-a)*dx+(v-t)*dy<=size+1
                                    and abs((x-r)*dy-(y-b)*dx)<.08*length):
                                near.append((dist,key))
                if near:
                    votes[min(near)[1]]+=length
            key = m.get('layer') or (votes.most_common(1)[0][0] if votes else None)
            if not key:
                continue
            item['layer'] = key
        elif len(coords)==4:
            if image is None:
                image = symbol_image(page)
            gray,z = image
            x,y,r,b = [max(0,round(v*z)) for v in coords]
            patch = gray[y:b,x:r]
            if min(patch.shape)<6 or max(patch.shape)>700:
                continue
            item.update(size=[round((r-x)/z,2),round((b-y)/z,2)],legend=m.get('legend',False))
            patches.append((sample_key(page,False,coords),item,(x,y,patch.shape[1],patch.shape[0])))
            continue
        else:
            continue
        yield sample_key(page,m["line"],coords),item
    if patches and images:
        images.request('sheet',gray)
        images.status('Symbol crops and preprocessing')
    for start in range(0,len(patches),256):
        batch = patches[start:start+256]
        encoded = None
        if images:
            encoded = images.request('patches',args=[box for _,_,box in batch])
            if encoded is None:
                images.status('Symbol crops and preprocessing')
        for i,(key,item,(x,y,w,h)) in enumerate(batch):
            if encoded is None:
                patch = gray[y:y+h,x:x+w]
                if patch.std()<6:
                    continue
                patch = cv2.resize(patch,(48,48),interpolation=cv2.INTER_AREA)
                item['patch'] = base64.b64encode(patch.tobytes()).decode()
            elif encoded[i] is None:
                continue
            else:
                item['patch'] = encoded[i]
            yield key,item


def fit(groups,root):
    if not groups:
        return []
    if root:
        try:
            data = np.vstack(groups).astype(np.float32,copy=False)
            offsets = np.cumsum([0]+list(map(len,groups)),dtype=np.int32)
            np.save(root/'samples.npy',data)
            np.save(root/'offsets.npy',offsets)
            cmd = [sys.executable]
            if not getattr(sys,'frozen',False):
                cmd.extend(['-B',str(Path(__file__).with_name('engine.py'))])
            # Inherit the training progress pipe so the device appears during fitting.
            device('Preparing model fitting · CPU')
            subprocess.run(cmd+['--fit-gpu',str(root)],stderr=subprocess.PIPE,
                                    timeout=90,check=True,encoding='utf8',errors='replace')
            result = np.load(root/'centroids.npy',allow_pickle=False)
            if (result.shape!=(len(groups),data.shape[1]) or not np.isfinite(result).all()
                    or not np.allclose(result[:,::97],np.stack([g[:,::97].mean(0) for g in groups]),atol=.001)):
                raise ValueError('Invalid GPU output')
            return result
        except (MemoryError,OSError,subprocess.SubprocessError,ValueError,IndexError,EOFError) as error:
            device('Model fitting · CPU fallback · '+failure_reason(error))
        finally:
            for file in ('samples.npy','offsets.npy','centroids.npy'):
                (root/file).unlink(missing_ok=True)
    return [g.mean(0) for g in groups]


def compile_model(model,root=None):
    votes = defaultdict(list)
    clusters = defaultdict(list)
    for item in model['samples'].values():
        name = item['subject']
        if 'layer' in item:
            if not item['rejected']:
                votes[item['layer']].append(name)
            continue
        image = np.frombuffer(base64.b64decode(item['patch']),np.uint8).astype(np.float32)
        key = name,item['rejected']
        for size,group in clusters[key]:
            if (all(.8<a/b<1.25 for a,b in zip(size,item['size']))
                    and np.mean(np.abs(group[0]-image))<28):
                group.append(image)
                break
        else:
            if len(clusters[key])<12:
                clusters[key].append((item['size'],[image]))
    model['routes'] = {}
    # Fit per-layer class probabilities with one-hot examples. Bound the
    # matrix width when drawings use many individual size labels.
    labels = {layer:[key for key,_ in Counter(items).most_common(64)] for layer,items in votes.items()}
    width = max(map(len,labels.values()),default=0)
    matrices = []
    for layer,items in votes.items():
        mapping = {key:i for i,key in enumerate(labels[layer])}
        matrix = np.zeros((len(items),width),np.float32)
        for i,name in enumerate(items):
            if name in mapping:
                matrix[i,mapping[name]] = 1
        matrices.append(matrix)
    for layer,probability in zip(votes,fit(matrices,root)):
        name = labels[layer][int(np.argmax(probability))]
        base = default_rule(layer) or {}
        model['routes'][layer] = dict(subject=name,system=base.get('system','Custom'),
            kind='duct' if 'duct' in name.lower() else base.get('kind','line'),
            confidence=float(probability.max()))
    model['routes'].update(model['rules'])
    targets = [(name,negative,size,np.stack(group)) for (name,negative),entries in clusters.items()
               for size,group in entries]
    model['templates'] = []
    if root and not targets and not votes:
        print('DEVICE|CPU · CAD rules only',flush=True)
    for (name,negative,size,_),mean in zip(targets,fit([v[3] for v in targets],root)):
        model['templates'].append(dict(subject=name,rejected=negative,size=size,
            patch=base64.b64encode(mean.astype(np.uint8).tobytes()).decode()))


def detect_symbols(page,templates,threshold=.84,notify=None,images=None):
    if not templates:
        return
    gray,z = symbol_image(page)
    if images:
        images.request('sheet',gray)
        images.status('Matching symbols')
    candidates = []
    for number,t in enumerate(templates,1):
        base = np.frombuffer(base64.b64decode(t['patch']),np.uint8).reshape(48,48)
        w,h = [round(v*z) for v in t['size']]
        if min(w,h)<5 or max(w,h)>1600:
            continue
        original = cv2.resize(base,(w,h))
        seen = set()
        for rotation in range(4):
            image = np.ascontiguousarray(np.rot90(original,rotation))
            h,w = image.shape
            if image.std()<5 or h>gray.shape[0] or w>gray.shape[1] or image.tobytes() in seen:
                continue
            seen.add(image.tobytes())
            if notify:
                notify(f"Matching symbol {number}/{len(templates)} · {rotation*90}°",
                       (number-1)*4+rotation,len(templates)*4+1)
            matches = images.request('match',image,threshold) if images else None
            if matches is None:
                if images:
                    images.status('Matching symbols')
                matches = peaks(cv2.matchTemplate(gray,image,cv2.TM_CCOEFF_NORMED),image.shape,threshold)
            for x,y,score in matches:
                candidates.append((score,t['rejected'],t['subject'],x,y,w,h))
    if notify:
        if images:
            images.report('Filtering matches · CPU')
        notify('Filtering matches',len(templates)*4,len(templates)*4+1)
    occupied = defaultdict(list)
    for score,negative,name,x,y,w,h in sorted(candidates,reverse=True):
        a,b = x+w/2,y+h/2
        i,j = int(a//32),int(b//32)
        if any(abs(a-u)<.45*min(w,r) and abs(b-v)<.45*min(h,s)
               for p in range(int((a-w/2)//32),int((a+w/2)//32)+1)
               for q in range(int((b-h/2)//32),int((b+h/2)//32)+1)
               for u,v,r,s in occupied[p,q]):
            continue
        occupied[i,j].append((a,b,w,h))
        if not negative:
            yield name,[x/z,y/z,(x+w)/z,(y+h)/z],score


def network(segments):
    # Only infer fittings at shared endpoints. Crossing lines may be at different heights.
    from sizing import split_tees
    nodes = defaultdict(set)
    if len(segments)<=1200:
        edges = split_tees([('', '', None, [v[:2],v[2:]]) for v in segments])
        segments = (a+b for _,_,_,(a,b) in edges)
    for a,b,c,d in segments:
        for x,y,r,s in ((a,b,c,d),(c,d,a,b)):
            angle = round(math.degrees(math.atan2(s-y,r-x))/5)%72
            nodes[round(x),round(y)].add(angle)
    for (x,y),directions in nodes.items():
        n = len(directions)
        if n==2 and abs(abs(min(directions)-max(directions))-36)>1:
            yield 'Elbow',x,y
        elif n in (3,4):
            yield ('Tee' if n==3 else 'Cross'),x,y


def trace(page,lines,model,subject=None,notify=None,images=None):
    for name,line,coords,source,layer in proposals(page,lines,model,notify,images):
        if model['feedback']:
            edit = model['feedback'].get(sample_key(page,line,coords))
            if edit:
                if edit['rejected']:
                    continue
                name = edit['subject']
        if not subject or subject.casefold()==name.casefold():
            yield name,line,coords,source,layer


def proposals(page,lines,model,notify,images=None):
    templates = model['templates']
    total = len(lines)+4*len(templates)+2
    for index,(layer,segments) in enumerate(lines.items()):
        rule = model['routes'].get(layer,default_rule(layer))
        if not rule or rule['kind']=='ignore':
            continue
        if notify:
            notify(f'Tracing CAD layer {index+1}/{len(lines)}',index,total)
        name = rule['subject']
        runs = sorted(centers(segments) if rule['kind']=='duct' else segments)
        for coords in runs:
            yield name,True,coords,'CAD · '+rule['system'],layer
        for fitting,x,y in network(runs):
            label = name+' '+fitting
            yield label,False,[x-4,y-4,x+4,y+4],'Junction',layer
    if notify and templates:
        notify('Rendering sheet for symbol matching',len(lines),total)
    def symbol_progress(message,done,steps):
        notify(message,total-steps+done,total)
    for name,box,score in detect_symbols(page,templates,notify=symbol_progress if notify else None,images=images):
        yield name,False,box,f'Symbol {score:.0%}',None
    if notify:
        notify('Finalizing results',total,total)


def read_model(model_id=None):
    if model_id is not None:
        if not re.fullmatch('[0-9a-f]{32}',model_id):
            raise ValueError('Invalid tracing model ID')
        path = Path(os.environ['BOQ_MODEL_HOME'])/model_id/'model'/'mep.json'
        if not path.is_file():
            raise ValueError('The selected tracing model is unavailable.')
    else:
        path = active_model()/'mep.json'
    return json.loads(path.read_text(encoding='utf8')) if path.is_file() else None


def learn_selected(page,marks,lines):
    path = active_model()/'mep.json'
    model = read_model()
    if not model or path.parent.parent.parent!=Path(os.environ['BOQ_MODEL_HOME']):
        raise ValueError('Train a local MEP model first.')
    updates = dict(extract(page,marks,lines))
    if updates:
        for item in updates.values():
            item['review_source'] = str(Path(page.parent.name).resolve())
        model['samples'].update(updates)
        model['feedback'].update(updates)
        compile_model(model)
        pending = path.with_name('pending.json')
        pending.write_text(json.dumps(model),encoding='utf8')
        pending.replace(path)
    return len(updates)


def device(label):
    print('DEVICE|'+label,flush=True)


def run_training(folder,output):
    images = Images(device)
    try:
        _train(folder,output,images)
    finally:
        images.close()


def _train(folder,output,images):
    device('Reading plans and legends · CPU')
    folder = Path(folder).resolve()
    root = Path(output)/'model'
    root.mkdir(parents=True,exist_ok=False)
    model = dict(folder=str(folder),samples={},feedback={},rules={},schedule={},dataset=[])
    manifest = Path(output)/'input.json'
    config = json.loads(manifest.read_text(encoding='utf-8-sig')) if manifest.is_file() else None
    included = set(config['files']) if config is not None else None
    if config is None:
        previous = read_model()
    else:
        previous = read_model(config['previous']) if config.get('previous') else None
    if previous and previous['folder']==str(folder):
        removed = set()
        if included is not None:
            old = previous.get('files') or [row['file'] for row in previous['dataset']+previous['validation']]
            removed = {(folder/name).resolve() for name in set(old)-included}
        # Legacy feedback lacks provenance. Keep those explicit user decisions.
        model['feedback'] = {key:item for key,item in previous['feedback'].items()
                             if not item.get('review_source') or Path(item['review_source']) not in removed}
    def rows(name):
        return table(folder,name) if included is None or name in included else ()
    for row in rows('systems.csv'):
        if not safe(row['subject']) or row['kind'] not in ('line','duct','ignore'):
            raise ValueError('Check systems.csv subject and kind (line, duct or ignore).')
        model['rules'][row['layer']] = row
    for row in rows('schedule.csv'):
        qty = float(row['quantity'])
        if not math.isfinite(qty) or qty<0 or not safe(row['subject']):
            raise ValueError('Invalid schedule subject or quantity')
        key = row['subject']
        model['schedule'][key] = model['schedule'].get(key,0)+qty
    jobs = []
    if included is not None:
        paths = [folder/name for name in sorted(included)]
        for path in paths:
            if not path.resolve().is_relative_to(folder) or not path.is_file():
                raise ValueError(f'Missing or invalid training file: {path.name}')
        model['files'] = sorted(included)
    else:
        paths = sorted(folder.rglob('*'))
    for path in paths:
        if path.suffix.lower()!='.pdf' or not path.is_file():
            continue
        with pdf.open(path) as doc:
            if doc.needs_pass:
                raise ValueError('Unlock training PDF '+path.name)
            jobs.append((path,len(doc),'validation' in [s.lower() for s in path.relative_to(folder).parts[:-1]]))
    pages = sum(count for _,count,valid in jobs if not valid)
    if not pages:
        raise ValueError('Choose a folder with at least one training PDF.')
    total = sum(count*(4 if valid else 1) for _,count,valid in jobs)+max(1,pages//5)+1
    done = 0
    progress('Reading plans and legends',done,total)
    for path,count,valid in jobs:
        if valid:
            continue
        with pdf.open(path) as doc:
            for page in doc:
                progress('Extracting examples',done,total)
                device('PDF, legends and CAD extraction · CPU')
                page.set_rotation(0)
                marks = list(examples(page))
                legend = LEGEND.search(' '.join(path.relative_to(folder).parts)) or re.search(
                    r'(?im)^\s*(?:[a-z ]{0,30}\s)?(?:legends?|symbol legend|legenda)\s*$',page.get_text())
                image = symbol_image(page) if legend else None
                if legend:
                    marks.extend(legend_rows(page,image))
                lines = training_lines(page)
                samples = dict(extract(page,marks,lines,image,images))
                model['samples'].update(samples)
                model['dataset'].append(dict(file=str(path.relative_to(folder)),page=page.number+1,
                    examples=len(samples),legends=sum(bool(i.get('legend')) for i in samples.values()),
                    layers=sorted(lines)))
                done+=1
    model['samples'].update(model['feedback'])
    device('Grouping examples · CPU')
    progress('Fitting MEP model',done,total)
    compile_model(model,root)
    route_rules = (model['routes'].get(k,default_rule(k)) for page in model['dataset'] for k in page['layers'])
    if not any(not t['rejected'] for t in model['templates']) and not any(
            r and r['kind']!='ignore' for r in route_rules):
        raise ValueError('No usable examples. Add count boxes, a text legend, annotated CAD lines or systems.csv.')
    done+=max(1,pages//5)
    device('Model validation · CPU')
    progress('Validating model',done,total)
    model['validation'] = []
    for path,count,valid in jobs:
        if not valid:
            continue
        with pdf.open(path) as doc:
            for page in doc:
                page.set_rotation(0)
                expected = Counter((m['subject'],m['line']) for m in examples(page))
                device('Validation · PDF and CAD · CPU')
                found = Counter((name,line) for name,line,*_ in trace(page,training_lines(page),model,images=images))
                device('Comparing counts · CPU')
                model['validation'].append(dict(file=str(path.relative_to(folder)),page=page.number+1,
                    counts=[dict(subject=k[0],line=k[1],annotations=expected[k],proposals=found[k])
                            for k in sorted(expected.keys()|found.keys())]))
                done+=4
                progress('Comparing held-out sheets',done,total)
    device('Saving model · CPU')
    (root/'mep.json').write_text(json.dumps(model),encoding='utf8')
    progress('Finished',total,total)


def boq(target,pages,compare):
    model = read_model() or {}
    schedule = model.get('schedule',{}) if compare else {}
    totals = Counter()
    review = Counter()
    for page in pages:
        for m in page['marks']:
            status = (m.get('status') or '').casefold()
            if status=='rejected':
                continue
            c = m['coords']
            if m['line']:
                value,unit = measured_length(list(zip(c[::2],c[1::2])),page['scale']),'m'
            elif len(c)>4:
                value,unit = measured_area(c,page['scale']),'m²'
            else:
                value,unit = 1,'Count'
            key = (m['subject'],unit)
            totals[key]+=value
            if status in ('unresolved','connection','conflict'):
                review[key]+=1
    with Path(target).open('x',encoding='utf-8-sig',newline='') as stream:
        writer = csv.writer(stream,delimiter=';')
        writer.writerow(['Subject','Unit','Quantity','Needs review','Scheduled count','Difference'])
        for key in sorted(totals.keys()|{(name,'Count') for name in schedule}):
            name,unit = key
            expected = schedule.get(name) if unit=='Count' else None
            writer.writerow([name if safe(name) else "'"+name,unit,round(totals[key],4),review[key],
                             expected,totals[key]-expected if expected is not None else None])
    return True

def library(model_id=None):
    model = read_model(model_id)
    if not model:
        return dict(summary='Legacy tower model',subjects=[],pages=[],symbols=[])
    names = {rule['subject'] for rule in model['routes'].values() if rule and rule['kind']!='ignore'}
    rows = []
    for page in model['dataset']:
        rows.append(f"{page['file']}   p.{page['page']} · {page['examples']} examples · {page['legends']} legend symbols")
        for key in page['layers']:
            rule = model['routes'].get(key,default_rule(key))
            if rule and rule['kind']!='ignore':
                names.add(rule['subject'])
    for row in model['validation']:
        for c in row['counts']:
            rows.append(f"Validation · {row['file']} p.{row['page']} · {c['subject']} · {c['annotations']} annotations / {c['proposals']} proposals")
    symbols = []
    for t in model['templates']:
        if t['rejected']:
            continue
        names.add(t['subject'])
        img = np.frombuffer(base64.b64decode(t['patch']),np.uint8).reshape(48,48)
        symbols.append(dict(name=t['subject'],image=base64.b64encode(cv2.imencode('.png',img)[1]).decode()))
    files = model.get('files')
    if files is None:
        files = sorted({p['file'] for p in model['dataset']+model['validation']})
        for name,key in [('systems.csv','rules'),('schedule.csv','schedule')]:
            if model.get(key):
                files.append(name)
    return dict(summary=f"{model['folder']} · {len(model['feedback'])} reviewed examples · {len(model['schedule'])} scheduled subjects",
                subjects=sorted(names),pages=rows,symbols=symbols,folder=model['folder'],
                files=files)


def training_lines(page,known=None):
    # Flattened vector PDFs may preserve stroke style even when layer names are gone.
    paths = page.get_cdrawings()
    result = layers(page,paths) if known is None else dict(known)
    for p in paths:
        if p.get('layer') or p['type']!='s':
            continue
        color = tuple(round(v,2) for v in (p.get('color') or ()))
        style = f"Stroke {color} {round(p.get('width') or 0,2)} {p.get('dashes') or ''}".strip()
        for item in p['items']:
            if item[0]=='l':
                a,b = sorted(item[1:])
                if math.dist(a,b)>=8:
                    result.setdefault(style,set()).add(a+b)
    return result
