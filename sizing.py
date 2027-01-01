"""Read the tower's single-stroke CAD lettering without using PDF annotations."""
import math
import re
from bisect import bisect_left, bisect_right
from collections import defaultdict


SYSTEMS = {
    'SAD':'Supply Air Duct', 'RAD':'Return Air Duct', 'EAD':'Exhaust Air Duct',
    'SAD DI':'Supply Air Duct Double Insulation', 'RAD DI':'Return Air Duct Double Insulation',
    'FAD':'Fresh Air Duct', 'FAD OI':'Fresh Air Duct Outside Insulation',
    'KED':'Kitchen Exhaust Air Duct', 'PAD':'Pressurized Air Duct',
    'SED':'Smoke Exhaust Air Duct', 'DR':'Drain Pipe', 'CHWS/R':'Chilled Water Pipe'
}
CODES = {v:k for k,v in SYSTEMS.items()}
PIPE_LAYERS = {'0-MSP-VAC-CHWS':'Chilled Water Pipe',
               '0-MSP-VAC-CHWR':'Chilled Water Pipe',
               '0-MSP-VAC-DR':'Drain Pipe'}
DUCT = re.compile(r'([A-Z ]+) : (\d{2,4})x(\d{2,4})')
PIPE = re.compile(r'(CHWS/R|DR) (\d{2,3})(?: Header)?')


def fields(subject,metres):
    """Only populate derived values, never copy another run's area or remarks."""
    m = DUCT.fullmatch(subject)
    if m and m[1] in SYSTEMS:
        area = 2*(int(m[2])+int(m[3]))*metres*1.15/1000
        return SYSTEMS[m[1]],['']*5+[m[2],m[3],f'{area:.2f}','']
    m = PIPE.fullmatch(subject)
    if m:
        label = SYSTEMS[m[1]]
        return label,['','','',label.removesuffix(' Pipe'),m[2]]


def glyph(path):
    # The SHX font emits each numeral as one ordered vector path.
    x,y,r,b = path['rect']
    w,h = r-x,b-y
    items = path['items']
    n = len(items)
    if not all(i[0]=='l' for i in items):
        return '?'
    if n==1 and 4.4<max(w,h)<5 and min(w,h)>2:
        return 'x'
    if n==16 and 4.4<max(w,h)<5:
        return 'o'
    if not 6.5<max(w,h)<7.6:
        return '?'
    start,end = items[0][1:]
    if n==16:
        return '5' if math.dist(start,end)>1.7 else '0'
    if n==22:
        return '6' if (start[1]-y if h>w else start[0]-x)<max(w,h)*.5 else '9'
    if n==2 and math.dist(start,end)>2.9 and min(w,h)>3:
        if abs(start[1]-end[1] if h>w else start[0]-end[0])<.2:
            return '7'
    return {3:'1',13:'2',14:'3',5:'4',28:'8'}.get(n,'?')


def callouts(paths,trade):
    strokes = [p for p in paths if p.get('layer')=='0-MSP-VAC-TEXT' and p['type']=='s']
    # In this SHX font 4 can be a two-stroke angle plus a separate upright.
    chars = []
    kept = []
    for path in strokes:
        if kept and len(kept[-1]['items'])==2 and len(path['items'])==1:
            a,b,c,d = kept[-1]['rect']
            x,y,r,s = path['rect']
            if (3<c-a<4.3 and 4.3<d-b<5.1 and a<x<c and abs(x-r)<.1 and
                    abs(y-b)<.25 and 6.6<s-y<7.5):
                chars[-1]='4'
                continue
        kept.append(path)
        chars.append(glyph(path))
    strokes = kept
    text = ''.join(chars)
    counts = [len(p['items']) for p in strokes]
    found = defaultdict(list)
    pattern = r'(\d{3,4})xx(\d{3,4})' if trade=='Duct' else r'o\?(\d{2,3})'
    for match in re.finditer(pattern,text):
        i,j = match.span()
        if trade=='Duct':
            prefix = counts[max(0,i-6):i]
            if len(prefix)<5 or prefix[-3:]!=[2,1,12]:
                continue
            if prefix[-4]==19:
                code='SAD'
            elif prefix[-5:-3]==[10,1]:
                code='RAD'
            elif prefix[-6:-3]==[2,1,1]:
                code='EAD'
            elif prefix[-5:-3]==[2,1]:
                code='FAD'
            else:
                continue
            size = match[1]+'x'+match[2]
        else:
            if i>=2 and counts[i-2:i]==[17,12]:
                code='DR'
            elif i>=2 and counts[i-2:i]==[10,1]:
                code='CHWS/R'
            else:
                continue
            size = match[1]
        boxes = [p['rect'] for p in strokes[i:j]]
        x,y = min(p[0] for p in boxes),min(p[1] for p in boxes)
        r,b = max(p[2] for p in boxes),max(p[3] for p in boxes)
        if max(r-x,b-y)<50 and min(r-x,b-y)<9:
            found[code].append(((x+r)/2,(y+b)/2,size))
    return found


def pipe_anchors(paths,labels):
    leaders = []
    for path in paths:
        items = path['items']
        if path.get('layer')!='0-MSP-VAC-TEXT' or not 2<=len(items)<=6:
            continue
        if not all(i[0]=='l' for i in items):
            continue
        _,(a,b),(c,d) = items[-1]
        if abs(d-b)<.2 and abs(c-a)>20:
            leaders.append((min(a,c),max(a,c),b,items[0][1]))
    result = defaultdict(list)
    for code,entries in labels.items():
        for x,y,size in entries:
            if size not in {'20','25','32','40','50','65','80','100','125','150','200','250','300','350','400','500'}:
                continue
            near = [(abs(b-y),point) for a,c,b,point in leaders if a<x<c and abs(b-y)<11]
            if near:
                point = min(near)[1]
                result[code].append((*point,size,True))
            else:
                result[code].append((x,y,size,False))
    return result


def node(p):
    return tuple(round(x,1) for x in p)


def split_tees(rows):
    """Cut a main only where a same-layer endpoint lands on its interior."""
    endpoints = defaultdict(set)
    for _,layer,_,points in rows:
        endpoints[layer].update(node(p) for p in (points[0],points[-1]))
    # Search along the narrower axis, retaining the exact projection test below.
    axes = {layer:(sorted(points),sorted((y,x) for x,y in points))
            for layer,points in endpoints.items()}
    for system,layer,_,points in rows:
        for a,b in zip(points,points[1:]):
            a,b = node(a),node(b)
            dx,dy = b[0]-a[0],b[1]-a[1]
            norm = dx*dx+dy*dy
            if not norm:
                continue
            cuts = [(0,a),(1,b)]
            axis = int(abs(dy)<abs(dx))
            ordered = axes[layer][axis]
            low,high = sorted((a[axis],b[axis]))
            first = bisect_left(ordered,(low-.06,))
            last = bisect_right(ordered,(high+.06,math.inf))
            tolerance = .06*math.sqrt(norm)
            for point in ordered[first:last]:
                p = point[::-1] if axis else point
                x,y = p[0]-a[0],p[1]-a[1]
                t = (x*dx+y*dy)/norm
                if 0<t<1 and abs(x*dy-y*dx)<tolerance:
                    cuts.append((t,p))
            cuts.sort()
            for (_,start),(_,end) in zip(cuts,cuts[1:]):
                yield [system,layer,None,[start,end]]


def propagate(rows,predictions):
    ends = defaultdict(list)
    for i,(system,layer,_,points) in enumerate(rows):
        for p in (points[0],points[-1]):
            ends[system,layer,node(p)].append(i)
    neighbors = defaultdict(set)
    for ids in ends.values():
        if len(ids)==2:
            a,b = ids
            neighbors[a].add(b)
            neighbors[b].add(a)
    seen = set()
    for i in range(len(rows)):
        if i in seen:
            continue
        stack,component = [i],set()
        while stack:
            j = stack.pop()
            component.add(j)
            stack.extend(neighbors[j]-component)
        seen.update(component)
        if any(predictions[j][1]=='reference conflict' for j in component):
            continue
        sizes = {predictions[j][0] for j in component if PIPE.fullmatch(predictions[j][0])}
        if len(sizes)==1:
            for j in component:
                if predictions[j][1]=='unresolved':
                    predictions[j] = (next(iter(sizes)),'connected',rows[j][3])


def join_pipes(rows,predictions):
    """Pair matching ends. At a tee the straight pair wins over the branch."""
    ends = defaultdict(list)
    for i,((_,layer,_,_), (subject,_,points)) in enumerate(zip(rows,predictions)):
        if PIPE.fullmatch(subject):
            for side in (0,1):
                ends[layer,subject,node(points[-side])].append((i,side))
    links = {}
    def direction(index,side):
        pts = predictions[index][2]
        a,b = (pts[-1],pts[-2]) if side else (pts[0],pts[1])
        dist = math.dist(a,b) or 1
        return (b[0]-a[0])/dist,(b[1]-a[1])/dist
    for group in ends.values():
        pairs = []
        for k,left in enumerate(group):
            for right in group[k+1:]:
                if left[0]==right[0]:
                    continue
                u,v = direction(*left),direction(*right)
                dot = u[0]*v[0]+u[1]*v[1]
                if dot<-.99 or len(group)==2 and dot<.99:
                    pairs.append((dot,left,right))
        for _,left,right in sorted(pairs):
            if left not in links and right not in links:
                links[left],links[right] = right,left
    seen = set()
    starts = [(i,s) for i in range(len(rows)) for s in (0,1) if (i,s) not in links]
    for i,side in starts+[(j,0) for j in range(len(rows))]:
        if i in seen:
            continue
        route,methods = [],set()
        while i not in seen:
            seen.add(i)
            subject,method,pts = predictions[i]
            methods.add(method)
            ordered = pts[::-1] if side else pts
            route.extend(ordered[1:] if route else ordered)
            following = links.get((i,1-side))
            if not following:
                break
            i,side = following
        yield subject,' + '.join(sorted(methods)),route


def pipe_routes(rows,paths,labels=None):
    from annotations import collect, pipe_evidence
    parts = list(split_tees(rows))
    evidence = pipe_evidence(parts,collect(paths) if labels is None else labels)
    predictions = []
    for i,(system,_,_,pts) in enumerate(parts):
        hits = evidence[i]
        strong = [lab for lab,_ in hits if lab.leader]
        chosen = strong or [lab for lab,_ in hits]
        if not chosen:
            predictions.append((system,'unresolved',pts))
        elif len({lab.size for lab in chosen})>1 or any(lab.conflict for lab in chosen):
            predictions.append((system,'reference conflict',pts))
        else:
            lab = max(chosen,key=lambda v:v.confidence)
            method = lab.source+(' leader' if strong else ' callout')
            predictions.append((CODES[system]+' '+lab.size,method,pts))
    propagate(parts,predictions)
    bridge_mains(parts,predictions)
    yield from join_pipes(parts,predictions)


def bridge_mains(rows,predictions):
    """Fill a straight gap only when both bounding diameters agree."""
    ends = defaultdict(list)
    for i,(_,layer,_,points) in enumerate(rows):
        for p in points:
            ends[layer,p].append(i)
    for i,(_,layer,_,pts) in enumerate(rows):
        if predictions[i][1]!='unresolved':
            continue
        bounds = []
        for p in pts:
            other = [j for j in ends[layer,p] if j!=i and
                     all(distance_to_axis(q,*pts)<.1 for q in rows[j][3])]
            if len(other)==1 and PIPE.fullmatch(predictions[other[0]][0]):
                bounds.append(predictions[other[0]][0])
        if len(bounds)==2 and bounds[0]==bounds[1]:
            predictions[i] = (bounds[0],'connected',pts)


def distance_to_axis(p,a,b):
    return abs((p[0]-a[0])*(b[1]-a[1])-(p[1]-a[1])*(b[0]-a[0]))/math.dist(a,b)


def assign(trade,source,rows,paths,detected=None):
    if detected is None:
        labels = callouts(paths,trade)
    else:
        labels = defaultdict(list)
        for lab in detected:
            if not lab.conflict and (lab.source!='OCR' or lab.confidence>=.8):
                if trade=='Pipe' and lab.leader:
                    labels[lab.code].append((*lab.leader[-1],lab.size,True))
                else:
                    labels[lab.code].append((lab.x,lab.y,lab.size))
    if trade=='Pipe' and detected is None:
        labels = pipe_anchors(paths,labels)
    predictions = []
    for system,prior,_,points in rows:
        code = CODES.get(system,'')
        candidates = []
        for x,y,size,*flags in labels.get(code.split(' ')[0],[]):
            anchored = bool(flags and flags[0])
            for (a,b),(c,d) in zip(points,points[1:]):
                dx,dy = c-a,d-b
                t = ((x-a)*dx+(y-b)*dy)/max(dx*dx+dy*dy,.001)
                if anchored or -.2<=t<=1.2:
                    t = max(0,min(1,t))
                    distance = math.hypot(x-a-dx*t,y-b-dy*t)
                    if distance<(9 if anchored else 16 if trade=='Pipe' else 45):
                        candidates.append((distance,size,anchored))
        candidates.sort()
        subject,method = system,'unresolved'
        if source!='CAD' and fields(prior,0):
            subject,method = prior,'reference '+source
        if candidates:
            distance,size,anchored = candidates[0]
            proposal = code+(' : ' if trade=='Duct' else ' ')+size
            if proposal==subject:
                method='confirmed'
            elif source=='CAD' and not any(s!=size and dist<distance+3 for dist,s,_ in candidates):
                subject,method = proposal,'leader' if anchored else 'callout'
            elif source!='CAD' and distance<15:
                method='reference conflict'
        predictions.append((subject,method,points))
    if trade=='Pipe' and source=='CAD':
        propagate(rows,predictions)
    yield from predictions
