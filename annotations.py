"""MEP callouts in PDF points, independent of the OCR runtime."""
import math
import re
from dataclasses import dataclass
from collections import defaultdict


@dataclass
class Label:
    code: str
    size: str
    x: float
    y: float
    source: str
    confidence: float = 1.
    leader: tuple = ()
    conflict: bool = False


PIPE_CODES = {'CHWS/R','CHWS','CHWR','DR'}
DIAMETERS = set('15 20 25 32 40 50 65 80 100 125 150 200 250 300 350 400 450 500 600'.split())
SYSTEM = r'CHWS/?R|CHWS|CHWR|CD|DR|SAD|RAD|EAD|FAD|KED|PAD|SED'


def parse(text):
    text = re.sub(r'\s+','',text.upper()).replace('×','X')
    m = re.fullmatch(r'('+SYSTEM+r')[:\-]?(?:DI|OI)?[Ø⌀ΦФ∅O]?(\d{2,4}(?:X\d{2,4})?)(?:FA|TA|FB|TB|FATB|TAFB)?',text)
    if not m:
        return
    code = {'CD':'DR','CHWSR':'CHWS/R'}.get(m[1],m[1])
    size = m[2].lower()
    if code in PIPE_CODES:
        if size.startswith('0') and size[1:] in DIAMETERS:
            size = size[1:]
        if size in DIAMETERS:
            return code,size
    elif 'x' in size:
        return code,size


def read_boxes(boxes):
    # OCR sometimes separates the system name from the dimension.
    for a,b,c,d,text,score in boxes:
        parsed = parse(text)
        if not parsed and re.fullmatch(SYSTEM,re.sub(r'\s+','',text.upper())):
            nearby = []
            for x,y,r,s,other,quality in boxes:
                horizontal = -1<=x-c<14 and abs(y+s-b-d)<5
                vertical = -1<=b-s<14 and abs(x+r-a-c)<5
                if horizontal or vertical:
                    pair = parse(text+other)
                    if pair:
                        nearby.append((pair,x,y,r,s,quality))
            if len(nearby)==1:
                parsed,x,y,r,s,quality = nearby[0]
                a,b,c,d = min(x,a),min(y,b),max(c,r),max(d,s)
                score = min(score,quality)
        if parsed and score>=.55:
            yield Label(*parsed,(a+c)/2,(b+d)/2,'OCR',score)


def distance(point,a,b):
    x,y = point
    dx,dy = b[0]-a[0],b[1]-a[1]
    t = ((x-a[0])*dx+(y-a[1])*dy)/max(dx*dx+dy*dy,.000001)
    t = max(0,min(1,t))
    return math.hypot(x-a[0]-t*dx,y-a[1]-t*dy)


def leader_graph(paths):
    # Small letter strokes are excluded. Keep the short ends of brackets.
    graph = defaultdict(set)
    shelves = []
    for path in paths:
        if path.get('layer')!='0-MSP-VAC-TEXT':
            continue
        pieces = [i[1:] for i in path['items'] if i[0]=='l']
        if not any(math.dist(a,b)>11 for a,b in pieces):
            continue
        for a,b in pieces:
            a,b = tuple(a),tuple(b)
            if a==b:
                continue
            graph[a].add(b)
            graph[b].add(a)
            if math.dist(a,b)>18 and min(abs(a[0]-b[0]),abs(a[1]-b[1]))<.3:
                shelves.append((a,b))
    # CAD exports often split the underline and its perpendicular leg.
    for a in graph:
        if len(graph[a])==1:
            for b in graph:
                if a!=b and math.dist(a,b)<.45:
                    graph[a].add(b)
                    graph[b].add(a)
    return graph,shelves


def leader(label,graph,shelves):
    xy = label.x,label.y
    candidates = []
    for a,b in shelves:
        offset = distance(xy,a,b)
        if offset>11:
            continue
        for start,tip in ((a,b),(b,a)):
            chain = [start,tip]
            while len(chain)<9:
                onward = graph[chain[-1]].difference(chain)
                if len(onward)!=1:
                    break
                chain.append(next(iter(onward)))
            if len(chain)>2:
                candidates.append((abs(offset-6.5),tuple(chain)))
    return min(candidates)[1] if candidates else ()


def collect(paths,boxes=()):
    from sizing import callouts
    labels = []
    for trade in ('Pipe','Duct'):
        for code,entries in callouts(paths,trade).items():
            for x,y,size in entries:
                if code not in PIPE_CODES or size in DIAMETERS:
                    labels.append(Label(code,size,x,y,'CAD'))
    graph,shelves = leader_graph(paths)
    for lab in labels:
        lab.leader = leader(lab,graph,shelves)
    for lab in sorted(read_boxes(boxes),key=lambda item:-item.confidence):
        lab.leader = leader(lab,graph,shelves)
        same = [v for v in labels if v.code==lab.code and
                (math.hypot(v.x-lab.x,v.y-lab.y)<6 or
                 (lab.leader and lab.leader==v.leader) or
                 (v.source=='CAD' and abs(v.y-lab.y)<3 and 0<v.x-lab.x<24))]
        if not same:
            labels.append(lab)
        elif len(same)==1:
            other = same[0]
            if other.size!=lab.size and lab.confidence>=.8:
                other.conflict = lab.conflict = True
                labels.append(lab)
            elif other.size==lab.size and other.source=='CAD':
                other.source = 'CAD+OCR'
                other.confidence = lab.confidence
                other.leader = other.leader or lab.leader
    return labels


def gap(a,b,c,d):
    def cross(p,q,r):
        return (q[0]-p[0])*(r[1]-p[1])-(q[1]-p[1])*(r[0]-p[0])
    if cross(a,b,c)*cross(a,b,d)<0 and cross(c,d,a)*cross(c,d,b)<0:
        return 0.
    return min(distance(a,c,d),distance(b,c,d),distance(c,a,b),distance(d,a,b))


def pipe_evidence(rows,labels):
    """One best segment per physical layer for each callout."""
    evidence = defaultdict(list)
    for lab in labels:
        if lab.code not in PIPE_CODES or (lab.source=='OCR' and lab.confidence<.8):
            continue
        by_layer = defaultdict(list)
        for i,(_,layer,_,(a,b)) in enumerate(rows):
            name = layer.split('-')[-1]
            if name!=lab.code and not (lab.code=='CHWS/R' and name in ('CHWS','CHWR')):
                continue
            if lab.leader:
                legs = list(zip(lab.leader[1:],lab.leader[2:]))
                dist = min(gap(a,b,c,d) for c,d in legs)
                if dist>8:
                    continue
                rank = dist+.01*distance(lab.leader[-1],a,b)
            else:
                rank = distance((lab.x,lab.y),a,b)
                if rank>16:
                    continue
            by_layer[layer].append((rank,i))
        for choices in by_layer.values():
            choices.sort()
            rank,i = choices[0]
            if len(choices)>1 and choices[1][0]-rank<.35:
                continue
            evidence[i].append((lab,rank))
    return evidence
