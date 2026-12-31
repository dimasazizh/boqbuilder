import json
import re
import os
from takeoff import pdf, np, cv2, Path, csv, math

ROOT = Path(__file__).resolve().parent
INPUT = ROOT/'samples/DWF'
OUTPUT = ROOT/'outputs'
MODEL = OUTPUT/'model'


def drawing(trade,rev):
    matches = [p for p in INPUT.iterdir() if p.is_file() and
               trade.lower() in p.name.lower() and p.name.lower().endswith(f'#{rev}.pdf')]
    if len(matches)!=1:
        raise ValueError(f'Expected one *{trade}*#{rev}.pdf in {INPUT}, found {len(matches)}.')
    return matches[0]


def active_model():
    home = os.environ.get('BOQ_MODEL_HOME')
    if home:
        pointer = Path(home)/'active.txt'
        if pointer.is_file():
            name = pointer.read_text(encoding='utf-8-sig').strip()
            if re.fullmatch('[0-9a-f]{32}',name):
                folder = pointer.parent/name/'model'
                if folder.is_dir():
                    return folder
    return ROOT/'outputs/model'


def progress(stage,done,total):
    print(f'PROGRESS|{stage}|{done}|{total}',flush=True)

TEST = {'L41','L46','L51','L56','L61','L66','L71','LMR','ROOF'}


def image(page):
    pix = page.get_pixmap(colorspace=pdf.csGRAY, annots=False)
    return np.frombuffer(pix.samples,np.uint8).reshape(pix.height,pix.width)


def truth(page):
    rows = []
    for a in page.annots(types=[pdf.PDF_ANNOT_POLY_LINE]):
        content = a.info['content'].splitlines()
        if len(content)<2 or not re.fullmatch(r'(L = )?[0-9.,]+ m',content[1]):
            raise ValueError((page.get_label(),content))
        rows.append([content[0],a.info['subject'],float(content[1][:-2].removeprefix('L = ').replace(',','.')),a.vertices])
    return rows


def prepare():
    MODEL.mkdir(parents=True,exist_ok=True)
    for trade in ['Duct','Pipe']:
        for rev in [214,219]:
            with pdf.open(drawing(trade,rev)) as doc:
                for page in doc:
                    progress(f'Reading {trade} #{rev}',page.number,len(doc))
                    label = page.get_label()
                    if (label in TEST)!=(rev==219):
                        continue
                    if not label or any(c in label for c in '/\\:.') or any(ord(c)<32 for c in label):
                        raise ValueError(f'Invalid page label on {trade} #{rev}, page {page.number+1}')
                    key = MODEL/f'{trade}-{rev}-{label}'
                    if key.with_suffix('.json').exists():
                        continue
                    pixels = image(page)
                    if pixels.shape != (1684,2384):
                        raise ValueError(f'{trade} #{rev} {label} requires an aligned 2384 × 1684 pt drawing.')
                    key.with_suffix('.png').write_bytes(cv2.imencode('.png',pixels)[1].tobytes())
                    key.with_suffix('.json').write_text(json.dumps(truth(page)))


M = .0254*100/72


def length(row):
    return sum(math.dist(a,b) for a,b in zip(row[3],row[3][1:]))*M


def sample(row):
    points = []
    for a,b in zip(row[3],row[3][1:]):
        n = max(1,math.ceil(math.dist(a,b)))
        points.append(np.linspace(a,b,n,endpoint=False))
    return np.rint(np.concatenate(points)).astype(int).T


def masks(rows):
    # 3 PDF points (~106 mm at 1:100) around each system's routes.
    result = {}
    for row in rows:
        if row[0] not in result:
            result[row[0]] = np.zeros((1684,2384),np.uint8)
        cv2.polylines(result[row[0]],[np.rint(row[3]).astype(np.int32)],False,1,6)
    return result


def overlap(row,reference):
    if row[0] not in reference:
        return 0.
    x,y = sample(row)
    return reference[row[0]][y,x].mean()


def descriptor(img):
    return cv2.resize(img,(298,211),interpolation=cv2.INTER_AREA).astype(np.float32)


def library(trade):
    bank = {}
    for key in sorted(MODEL.glob(f'{trade}-214-*.json')):
        img = cv2.imdecode(np.fromfile(key.with_suffix('.png'),dtype=np.uint8),0)
        rows = json.loads(key.read_text())
        if rows:
            bank[key.stem.split('-')[-1]] = (descriptor(img),img,rows)
    return bank


def candidates(bank,img,exclude=None):
    if img.shape != (1684,2384):
        raise ValueError('This model requires aligned 2384 × 1684 pt tower drawings.')
    desc = descriptor(img)
    distances = sorted((np.mean(np.abs(desc-d)),name) for name,(d,_,_) in bank.items() if name!=exclude)
    distance,name = distances[0]
    _,source,rows = bank[name]
    diff = cv2.absdiff(source,img)
    features = [[distance,length(row)] for row in rows]
    coords = [sample(row) for row in rows]
    for k in (5,21,65):
        for field in (diff,255-img,255-source):
            blurred = cv2.blur(field,(k,k))
            for values,(x,y) in zip(features,coords):
                v = blurred[y,x]
                values.extend([v.mean(),v.max(),v.std()])
    return name,rows,np.asarray(features,np.float32)


def train(trade,bank):
    # Leave each training floor out when generating route classification examples.
    xs,ys = [],[]
    for i,(label,(_,img,actual)) in enumerate(bank.items()):
        progress(f'Comparing {trade} floors',i,len(bank))
        _,rows,x = candidates(bank,img,label)
        reference = masks(actual)
        xs.append(x)
        ys.extend(int(overlap(row,reference)>=.7) for row in rows)
    rng = np.random.default_rng(42)
    x,y = np.vstack(xs),np.array(ys)

    def grow(ids,depth):
        labels = y[ids]
        if depth and len(ids)>=32 and labels.min()!=labels.max():
            cols = rng.choice(x.shape[1],12)
            cuts = x[rng.choice(ids,12),cols]
            left = x[ids[:,None],cols]<cuts
            n = left.sum(axis=0)
            pos = (left*labels[:,None]).sum(axis=0)
            score = np.where((n>=8)&(len(ids)-n>=8),
                             (pos-n*labels.mean())**2/np.maximum(1,n*(len(ids)-n)),0)
            i = score.argmax()
            if score[i]>0:
                return [int(cols[i]),float(cuts[i]),grow(ids[left[:,i]],depth-1),
                        grow(ids[~left[:,i]],depth-1)]
        return float(labels.mean())

    trees = []
    for i in range(32):
        progress(f'Training {trade} trees',i,32)
        trees.append(grow(rng.choice(len(y),len(y)),8))
    (MODEL/f'{trade}.json').write_text(json.dumps(trees))


def predict(trade,img,bank=None):
    trees = json.loads((MODEL/f'{trade}.json').read_text())
    source,rows,x = candidates(bank or library(trade),img)
    def vote(node,values):
        while isinstance(node,list):
            node = node[2] if values[node[0]]<node[1] else node[3]
        return node
    keep = [np.mean([vote(t,v) for t in trees])>=.5 for v in x]
    return source,[r for r,k in zip(rows,keep) if k]


def cad_segments(page,trade):
    from takeoff import layers
    for name,lines in layers(page).items():
        if trade=='Pipe':
            if name in ('0-MSP-VAC-CHWS','0-MSP-VAC-CHWR','0-MSP-VAC-DR'):
                for line in sorted(lines):
                    yield name,[line[:2],line[2:]]
        elif name.startswith('0-MSP-VAC-DUCT'):
            for vertical in (False,True):
                edges = []
                for x,y,r,b in lines:
                    if vertical:
                        x,y,r,b = y,x,b,r
                    if abs(y-b)<.25:
                        edges.append((y,x,r))
                edges.sort()
                pairs = []
                for i,(y,x,r) in enumerate(edges):
                    for j in range(i+1,len(edges)):
                        b,s,t = edges[j]
                        if b-y>40:
                            break
                        start,end = max(x,s),min(r,t)
                        if b-y>=1 and end-start>=max(6,.55*min(r-x,t-s)):
                            pairs.append((b-y,i,j,start,end,(b+y)/2))
                used = set()
                for _,i,j,x,r,y in sorted(pairs):
                    if i not in used and j not in used:
                        used.update((i,j))
                        yield name,[(y,x),(y,r)] if vertical else [(x,y),(r,y)]


def fit_layers(trade):
    from collections import Counter,defaultdict
    scores = defaultdict(Counter)
    with pdf.open(drawing(trade,214)) as doc:
        for page in doc:
            progress(f'Mapping {trade} layers',page.number,len(doc))
            if page.get_label() not in {'L42','L43','L47','L53','L62','L72'}:
                continue
            reference = masks(truth(page))
            for name,points in cad_segments(page,trade):
                x,y = sample(['','',0,points])
                for system,mask in reference.items():
                    scores[name][system]+=int(mask[y,x].sum())
    mapping = {n:c.most_common(1)[0][0] for n,c in scores.items() if max(c.values())}
    (MODEL/f'{trade}-layers.json').write_text(json.dumps(mapping,indent=2))


def detect(trade,page,bank=None):
    source,guess = predict(trade,image(page),bank)
    if len(guess)<10:
        mapping = json.loads((MODEL/f'{trade}-layers.json').read_text())
        if trade=='Pipe':
            mapping['0-MSP-VAC-CHWR'] = 'Chilled Water Pipe'
        guess = [[mapping[name],name,None,pts] for name,pts in cad_segments(page,trade) if name in mapping]
        source = 'CAD'
    return source,guess


def validate(trade,bank):
    results = []
    with pdf.open(drawing(trade,219)) as doc, pdf.open() as review:
        for page in doc:
            progress(f'Validating {trade}',page.number,len(doc))
            floor = page.get_label()
            if floor not in TEST:
                continue
            key = MODEL/f'{trade}-219-{floor}'
            source,guess = detect(trade,page,bank)
            actual = json.loads(key.with_suffix('.json').read_text())
            review.insert_pdf(doc,from_page=page.number,to_page=page.number,annots=False)
            sheet = review[-1]
            for routes,color,title,width in [(actual,(1,.35,0),'Manual',4),(guess,(0,.35,1),'Predicted',1.5)]:
                for row in routes:
                    a = sheet.add_polyline_annot(row[3])
                    a.set_info(title=title,subject=row[0],content=f'{floor} {length(row):.2f} m plan')
                    a.set_colors(stroke=color)
                    a.set_border(width=width)
                    a.update()
            ref,pred = masks(actual),masks(guess)
            for system in ['ALL']+sorted({r[0] for r in actual+guess}):
                a,g = [[r for r in rows if system in ('ALL',r[0])] for rows in (actual,guess)]
                manual = sum(map(length,a))
                auto = sum(map(length,g))
                hit = sum(length(r)*overlap(r,ref) for r in g)
                found = sum(length(r)*overlap(r,pred) for r in a)
                results.append([trade,floor,source,system,len(a),len(g),sum(r[2] for r in a),
                                manual,auto,auto-manual,hit,found])
        review.save(OUTPUT/f'{trade}-review.pdf',garbage=3,deflate=True)
    return results


def run_training(folder, destination):
    """General project trainer used by the desktop and command line."""
    from mep import run_training as train_project
    return train_project(folder,destination)


def train_legacy_tower(folder=None, destination=None):
    global INPUT, OUTPUT, MODEL
    if folder is not None:
        INPUT = Path(folder)
        OUTPUT = Path(destination)
        MODEL = OUTPUT/'model'
    for trade in ('Duct','Pipe'):
        for rev in (214,219):
            drawing(trade,rev)
    prepare()
    results = []
    for trade in ['Duct','Pipe']:
        bank = library(trade)
        if len(bank)<2:
            raise ValueError(f'{trade} needs at least two #214 floors with Revu polylength annotations.')
        train(trade,bank)
        fit_layers(trade)
        results.extend(validate(trade,bank))
    with (OUTPUT/'comparison.csv').open('w',newline='',encoding='utf-8-sig') as f:
        writer = csv.writer(f)
        writer.writerow('Trade Floor Reference System Manual_runs Auto_runs Revu_m Plan_m Auto_m Delta_plan_m Matched_auto_m Covered_plan_m Precision_pct Recall_pct'.split())
        for row in results:
            writer.writerow(row[:6]+[round(x,3) for x in row[6:]]+
                            [round(100*n/d,2) if d else '' for n,d in [(row[10],row[8]),(row[11],row[7])]])
    progress('Finished',1,1)


if __name__=='__main__':
    import sys
    if sys.argv[1:]==['--tower']:
        train_legacy_tower()
    elif len(sys.argv)==3:
        run_training(*sys.argv[1:])
    else:
        raise SystemExit('Usage: learn.py TRAINING_FOLDER NEW_OUTPUT_FOLDER or learn.py --tower')
