import csv
import math
import sys
from pathlib import Path
from collections import defaultdict
import tkinter as tk
from tkinter import ttk, filedialog, messagebox, simpledialog

if __name__=='__main__' and sys.argv[1:2]==['--ocr-worker']:
    from ocr_worker import main
    main(*sys.argv[2:])
    raise SystemExit(0)
import cv2
import numpy as np
import pymupdf as pdf
from revu import grid_scale, write_marks
from annotations import collect
from drawing_ocr import ocr_available, scan
from legend import LEGEND, route_color, route_status


def symbols(page, box, threshold):
    scale = min(3, (24000000 / page.rect.get_area()) ** .5)
    pix = page.get_pixmap(matrix=pdf.Matrix(scale, scale), colorspace=pdf.csGRAY, annots=False)
    gray = np.frombuffer(pix.samples, np.uint8).reshape(pix.height, pix.width)
    x, y, r, b = [round(v * scale) for v in box]
    w, h = r-x, b-y
    template = gray[y:b, x:r]
    if min(w,h) < 7 or max(w,h) > 700 or template.std() < 4:
        raise ValueError("Draw a tight box around one distinct symbol.")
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


def export(doc, index, marks, scale, target, methods=None):
    rows = []
    if not scale and any(line for _,line,_ in marks):
        raise ValueError("No verified grid scale. Enter the page scale before exporting lengths.")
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
    with pdf.open(stream=doc.tobytes(),filetype='pdf') as out:
        out.select([index])
        page = out[0]
        out.xref_set_key(page.xref,'Annots','[]')
        page = out.reload_page(page)
        write_marks(page,marks,scale,templates,methods)
        for label, line, coords in marks:
            if line:
                points = list(zip(coords[::2],coords[1::2]))
                length = sum(math.dist(a,b) for a,b in zip(points,points[1:]))
                value = round(length*scale*.0254/72 if scale else length, 4)
                unit = "m" if scale else "pt"
            else:
                value, unit = 1, "Count"
            rows.append([label,value,unit,source.get_label() or index+1,*coords[:2],*coords[-2:],str(coords)])
        out.save(target, garbage=3, deflate=True)
    with target.with_suffix(".csv").open("x", encoding="utf-8-sig", newline="") as stream:
        writer = csv.writer(stream,delimiter=";")
        from sizing import fields
        writer.writerow(["Subject","Measurement","Measurement Unit","Page Label","X1","Y1","X2","Y2","Vertices",
                         "Label","D1","D2","Duct Area","System","Diameter","Size source"])
        for mark,row in zip(marks,rows):
            data = fields(row[0],row[1]) if row[2]=='m' else None
            extra = ['']*6
            if data:
                label,values = data
                extra = [label]+(values[5:8]+['',''] if len(values)>5 else ['','','']+values[3:5])
            writer.writerow(row+extra+[(methods or {}).get(mark,'')])


class Desk(tk.Tk):
    def __init__(self):
        super().__init__()
        self.title("BOQBuilder   /   MEP takeoff")
        self.geometry("1200x800")
        self.doc = None
        self.marks = []
        self.ocr_job = None
        self.ocr_cache = {}
        self.labels = []
        bar = ttk.Frame(self,padding=8)
        bar.pack(fill="x")
        def button(text, action):
            ttk.Button(bar,text=text,command=action).pack(side="left",padx=3)
        def field(label,values,width):
            ttk.Label(bar,text=label).pack(side="left",padx=6)
            widget = ttk.Combobox(bar,values=values,width=width)
            widget.current(0)
            widget.pack(side="left")
            return widget
        button("Open PDF",self.open_pdf)
        button("‹ Previous",lambda:self.turn(-1))
        button("Next ›",lambda:self.turn(1))
        self.subject = field("Subject",["Duct","Pipe","Cable tray","Lighting fixture","Sprinkler head","Valve"],19)
        self.scale = field("Scale  1 /",["","50","100","150","200"],6)
        button("Undo batch",self.undo)
        button("Export PDF + CSV",self.save)
        bar = ttk.Frame(self,padding=8)
        bar.pack(fill="x")
        self.layer = field("CAD layer",[""],30)
        button("Trace lines",lambda:self.trace(False))
        button("Pair edges",lambda:self.trace(True))
        self.mode = field("Drag tool",["Find symbols","Add box","Add line"],14)
        self.mode.configure(state="readonly")
        self.score = field("Match %",["85","75","90","95"],5)
        button("Tower model",self.auto)
        bar = ttk.Frame(self,padding=6)
        bar.pack(fill="x")
        self.use_ocr = tk.BooleanVar(value=ocr_available())
        self.full_ocr = tk.BooleanVar()
        self.show_labels = tk.BooleanVar()
        self.show_leaders = tk.BooleanVar()
        ttk.Checkbutton(bar,text="OCR",variable=self.use_ocr,command=self.refresh_labels).pack(side="left")
        ttk.Checkbutton(bar,text="Full OCR",variable=self.full_ocr,command=self.refresh_labels).pack(side="left")
        button("Detect text",self.detect_text)
        button("Cancel OCR",self.cancel_ocr)
        for title,flag in [('Show labels',self.show_labels),('Show leaders',self.show_leaders)]:
            ttk.Checkbutton(bar,text=title,variable=flag,command=self.draw).pack(side="left",padx=4)
        button("Trace pipe network",self.network)
        button("Review unresolved",self.review)
        legend = ttk.Frame(self,padding=(8,3))
        legend.pack(fill="x")
        entries = []
        for color,caption in LEGEND.values():
            item = ttk.Frame(legend)
            ttk.Label(item,text="●",foreground=color,font=("Segoe UI",13)).pack(side="left")
            ttk.Label(item,text=caption,padding=(4,0,12,0)).pack(side="left")
            entries.append(item)

        def wrap_legend(event):
            row = col = used = 0
            for item in entries:
                width = item.winfo_reqwidth()
                if col and used+width>event.width-16:
                    row += 1
                    col = used = 0
                item.grid(row=row,column=col,sticky="w")
                col += 1
                used += width
        legend.bind("<Configure>",wrap_legend)
        self.notice = ttk.Label(self,padding=(10,2))
        self.notice.pack(side="bottom",fill="x")
        self.status = ttk.Label(self,padding=10,text="Open a drawing to start")
        self.status.pack(side="bottom",fill="x")
        c = self.c = tk.Canvas(self,bg="#233447",highlightthickness=0)
        c.pack(fill="both",expand=True)
        c.bind("<MouseWheel>",self.zoom)
        c.bind("<Button-2>",lambda e:c.scan_mark(e.x,e.y))
        c.bind("<B2-Motion>",lambda e:c.scan_dragto(e.x,e.y,gain=1))
        c.bind("<Button-1>",lambda e:setattr(self,"start",self.point(e)))
        c.bind("<B1-Motion>",self.preview)
        c.bind("<ButtonRelease-1>",self.drag)
        c.bind("<Button-3>",self.remove)
        self.protocol("WM_DELETE_WINDOW",self.close)

    def close(self):
        if self.discard():
            self.cancel_ocr()
            self.destroy()

    def cancel_ocr(self):
        if self.ocr_job is not None:
            self.ocr_job.close()
            self.ocr_job = None
            self.notice.configure(text="OCR cancelled")

    def refresh_labels(self):
        if not self.doc:
            return
        self.cancel_ocr()
        boxes = self.ocr_cache.get((self.index,self.full_ocr.get()),[]) if self.use_ocr.get() else []
        self.labels = collect(self.callout_paths,boxes)
        unsure = sum(l.conflict or l.confidence<.8 for l in self.labels)
        self.notice.configure(text=f"{len(self.labels)} MEP labels · {len(boxes)} OCR boxes · {unsure} uncertain labels")
        self.draw()

    def detect_text(self):
        self.show_labels.set(True)
        self.prepare_labels(self.draw)

    def prepare_labels(self,action):
        if not self.doc:
            raise ValueError("Open a drawing first.")
        if self.ocr_job is not None:
            self.notice.configure(text="OCR already running. Wait or cancel before starting another trace.")
            return
        key = self.index,self.full_ocr.get()
        if not self.use_ocr.get() or key in self.ocr_cache:
            self.refresh_labels()
            action()
            return
        job = self.ocr_job = scan(self.page,self.callout_paths,full=key[1])
        def step():
            if self.ocr_job is not job:
                return
            try:
                progress = next(job)
            except StopIteration as finished:
                self.ocr_job = None
                status = self.notice.cget('text')
                self.ocr_cache[key] = finished.value
                self.refresh_labels()
                self.notice.configure(text=status+' · '+self.notice.cget('text'))
                action()
            except Exception as error:
                self.ocr_job = None
                self.use_ocr.set(False)
                self.refresh_labels()
                if messagebox.askyesno("OCR unavailable",f"{error}\n\nContinue with CAD labels only?"):
                    action()
            else:
                self.notice.configure(text=progress)
                self.after(120 if progress.startswith(('ONNX','Windows ML','OCR ·')) else 1,step)
        self.after(1,step)

    def report_callback_exception(self,kind,error,tb):
        messagebox.showerror("Takeoff",str(error))

    def discard(self):
        return not self.marks or messagebox.askyesno("Leave sheet?","Clear current marks? Export first to keep a copy.")

    def open_pdf(self):
        path = filedialog.askopenfilename(filetypes=[("PDF","*.pdf")])
        if path and self.discard():
            doc = pdf.open(path)
            if doc.needs_pass:
                raise ValueError("Open an unlocked drawing.")
            self.cancel_ocr()
            self.ocr_cache.clear()
            self.doc = doc
            self.load_sheet(0)

    def turn(self,step):
        if self.doc and 0 <= self.index+step < len(self.doc) and self.discard():
            self.load_sheet(self.index+step)

    def load_sheet(self,index):
        self.cancel_ocr()
        self.labels = []
        self.review_index = 0
        self.index = index
        self.page = self.doc[index]
        self.page.set_rotation(0)
        self.marks, self.history = [], []
        self.methods = {}
        self.scale.set("")
        paths = self.page.get_cdrawings()
        self.callout_paths = [p for p in paths if p.get('layer')=='0-MSP-VAC-TEXT']
        calibration = grid_scale(self.page,paths)
        self.grid = 'Manual scale needed'
        if calibration:
            self.scale.set(f'{calibration[0]:.6g}')
            self.grid = calibration[1]
        self.lines = layers(self.page,paths)
        names = sorted(self.lines)
        self.layer.configure(values=names)
        self.layer.set(next((n for n in names if "DUCT SA" in n),names[0] if names else ""))
        rect = self.page.rect
        self.fit = min(self.c.winfo_width()/rect.width,self.c.winfo_height()/rect.height)
        self.render(self.fit,0,0)
        self.refresh_labels()

    def render(self,z,x,y):
        self.z = z
        pix = self.page.get_pixmap(matrix=pdf.Matrix(z,z),annots=False)
        self.photo = tk.PhotoImage(data=pix.tobytes("ppm"),format="PPM")
        self.c.delete("all")
        self.c.create_image(0,0,image=self.photo,anchor="nw")
        self.c.configure(scrollregion=(0,0,pix.width,pix.height))
        self.c.xview_moveto(x/pix.width)
        self.c.yview_moveto(y/pix.height)
        self.draw()

    def zoom(self,e):
        if self.doc:
            x,y = self.point(e)
            z = max(self.fit,min(self.z*1.35**(1 if e.delta>0 else -1),self.fit*5))
            self.render(z,x*z-e.x,y*z-e.y)

    def point(self,e):
        return self.c.canvasx(e.x),self.c.canvasy(e.y)

    def draw(self):
        if not self.doc:
            return
        self.c.delete("mark")
        self.c.delete("overlay")
        for i,(_,line,coords) in enumerate(self.marks):
            create = self.c.create_line if line else self.c.create_rectangle
            method = self.methods.get(self.marks[i])
            color = route_color(method,coords)
            create(*[v*self.z for v in coords],width=3,tags=("mark",str(i)),
                   **({"fill":color} if line else {"outline":"#ff451e"}))
        for label in self.labels:
            color = LEGEND['conflict' if label.conflict else 'unresolved' if label.confidence<.8 else 'direct'][0]
            if self.show_leaders.get() and label.leader:
                self.c.create_line(*[v*self.z for p in label.leader for v in p],
                                   fill='#536578',width=2,arrow='last',tags='overlay')
            if self.show_labels.get():
                caption = f'{label.code} {label.size}'
                if self.z>1:
                    caption += f' · {label.source}'
                    if 'OCR' in label.source:
                        caption += f' {label.confidence:.0%}'
                item = self.c.create_text(label.x*self.z,label.y*self.z,text=caption,
                                          fill=color,tags='overlay',font=('Segoe UI',9,'bold'))
                bg = self.c.create_rectangle(*self.c.bbox(item),fill='white',outline=color,tags='overlay')
                self.c.tag_lower(bg,item)
        count = sum(not m[1] for m in self.marks)
        self.status.configure(text=f"{Path(self.doc.name).name}    •    Sheet {self.index+1}/{len(self.doc)}    |    {count} boxes    {len(self.marks)-count} lines    |    {self.grid}   |   Wheel zoom   ·   Middle drag pan   ·   Right-click edge to remove")

    def add(self,line,items):
        label = self.subject.get().strip()
        if not label or label[0] in "=+-@":
            raise ValueError("Enter a subject starting with a letter.")
        batch = [(label,line,c) for c in items if (label,line,c) not in self.marks]
        if not batch:
            return messagebox.showinfo("Review","No new matches.")
        self.history.append(self.marks)
        self.marks = self.marks + batch
        self.draw()

    def auto(self):
        trade = self.subject.get()
        if not self.doc or trade not in ('Duct','Pipe'):
            raise ValueError("Open a tower sheet and select Duct or Pipe.")
        self.prepare_labels(lambda:self.trace_model(trade))

    def trace_model(self,trade):
        from learn import detect
        source,rows = detect(trade,self.page)
        from sizing import assign, pipe_routes
        if trade=='Pipe' and source=='CAD':
            sized = pipe_routes(rows,self.callout_paths,self.labels)
        else:
            sized = assign(trade,source,rows,self.callout_paths,self.labels)
        self.add_routes(source,list(sized))

    def network(self,layer=None):
        from sizing import PIPE_LAYERS, pipe_routes
        rows = [[system,name,None,[line[:2],line[2:]]]
                for name,system in PIPE_LAYERS.items() if layer in (None,name)
                for line in sorted(self.lines.get(name,()))] if self.doc else []
        if not rows:
            raise ValueError("No CHWS, CHWR or DR CAD pipe layers found on this page.")
        self.prepare_labels(lambda:self.add_routes(layer or 'pipe network',
                            list(pipe_routes(rows,self.callout_paths,self.labels))))

    def review(self):
        from sizing import CODES, PIPE
        pending = [m for m in self.marks if m[1] and route_status(self.methods.get(m),m[2])
                   in ('unresolved','conflict','connection')]
        if not pending:
            return messagebox.showinfo("Review","No flagged routes.")
        mark = pending[self.review_index%len(pending)]
        self.review_index += 1
        subject,_,coords = mark
        x,y = coords[::2],coords[1::2]
        z = max(self.fit,min(self.fit*5,self.c.winfo_width()/(max(x)-min(x)+45),
                             self.c.winfo_height()/(max(y)-min(y)+45)))
        self.render(z,(min(x)+max(x))*z/2-self.c.winfo_width()/2,
                    (min(y)+max(y))*z/2-self.c.winfo_height()/2)
        self.c.create_line(*[v*z for v in coords],fill='#172434',width=2,dash=(5,5),tags='overlay')
        code = CODES.get(subject)
        if PIPE.fullmatch(subject):
            code = PIPE.fullmatch(subject)[1]
        reason = route_status(self.methods[mark],coords)
        self.notice.configure(text=f"{len(pending)} flagged · {subject} · {LEGEND[reason][1]}")
        if reason=='connection':
            return
        if code in ('DR','CHWS/R'):
            size = simpledialog.askinteger("Review pipe",f"{subject} — diameter in mm (Cancel skips)",
                                           parent=self,minvalue=10,maxvalue=999)
            if size is not None:
                replacement = (f'{code} {size}',True,coords)
                self.history.append(self.marks)
                self.marks = [replacement if m==mark else m for m in self.marks]
                self.methods[replacement]='manual'
                self.review_index -= 1
                self.draw()

    def add_routes(self,source,sized):
        batch = [(subject,True,tuple(v for p in points for v in p)) for subject,_,points in sized]
        self.methods.update({mark:r[1] for mark,r in zip(batch,sized)})
        batch = list(dict.fromkeys(m for m in batch if m not in self.marks))
        if not batch:
            return messagebox.showinfo("Review","No new routes found.")
        self.history.append(self.marks)
        self.marks = self.marks+batch
        self.draw()
        pending = sum(method=='unresolved' for _,method,_ in sized)
        conflicts = sum(method=='reference conflict' for _,method,_ in sized)
        messagebox.showinfo("Review",f"{len(batch)} routes from {source}. {pending} unresolved sizes, {conflicts} label conflicts. Verify sizes and scale.")

    def trace(self,pair):
        from sizing import PIPE_LAYERS
        layer = self.layer.get()
        lines = self.lines.get(layer,()) if self.doc else ()
        if not lines or len(lines)>5000:
            raise ValueError("Choose a layer with 1–5000 straight segments.")
        if not pair and layer in PIPE_LAYERS:
            return self.network(layer)
        self.add(True,centers(lines) if pair else sorted(lines))

    def preview(self,e):
        self.c.delete("preview")
        create = self.c.create_line if self.mode.current()==2 else self.c.create_rectangle
        create(*self.start,*self.point(e),tags="preview",width=2)

    def drag(self,e):
        self.c.delete("preview")
        if not self.doc:
            return
        x,y,r,b = [v/self.z for v in (*self.start,*self.point(e))]
        if not (pdf.Point(x,y) in self.page.rect and pdf.Point(r,b) in self.page.rect):
            return
        if self.mode.current()==2:
            if math.hypot(x-r,y-b)>1:
                self.add(True,[(x,y,r,b)])
            return
        box = (min(x,r),min(y,b),max(x,r),max(y,b))
        if min(abs(x-r),abs(y-b))<1:
            return
        if self.mode.current()==1:
            return self.add(False,[box])
        threshold = float(self.score.get())/100
        if not .5 <= threshold <= 1:
            raise ValueError("Choose 50–100%.")
        self.add(False,symbols(self.page,box,threshold))

    def undo(self):
        if self.doc and self.history:
            self.marks = self.history.pop()
            self.draw()

    def remove(self,e):
        x,y = self.point(e)
        for item in reversed(self.c.find_overlapping(x-4,y-4,x+4,y+4)):
            tags = self.c.gettags(item)
            if "mark" in tags:
                i = int(tags[1])
                self.history.append(self.marks)
                self.marks = self.marks[:i]+self.marks[i+1:]
                self.draw()
                break

    def save(self):
        if not self.marks:
            return
        scale = None
        if self.scale.get() and any(m[1] for m in self.marks):
            scale = float(self.scale.get())
            if not 0 < scale < 100000:
                raise ValueError("Enter the verified sheet scale before exporting lengths.")
        name = filedialog.asksaveasfilename(defaultextension=".pdf",filetypes=[("PDF","*.pdf")])
        if name:
            target = Path(name).with_suffix(".pdf")
            if target.exists() or target.with_suffix(".csv").exists():
                raise ValueError("Choose a new filename for both outputs.")
            export(self.doc,self.index,self.marks,scale,target,self.methods)
            messagebox.showinfo("Saved",f"Current sheet and CSV saved in {target.parent}")


if __name__ == "__main__":
    Desk().mainloop()
