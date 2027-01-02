using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using System.Globalization;

namespace BOQBuilder;

enum Tool { Pan, Select, Symbols, Count, Area, Line, Calibrate }

sealed partial class DrawingView : Control
{
    readonly Engine engine;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(105) };
    readonly Dictionary<string,IPen> pens = new();
    Sheet? sheet;
    PageState state = new();
    int page, angle, revision;
    double zoom = 1;
    Point origin, down, cursor, panStart;
    readonly List<Point> vertices=new();
    Point? calibration;
    Point? snapped;
    readonly Dictionary<int,List<int>> bands=new();
    readonly List<int> longEdges=new();
    bool dragging, panning, rendering, fit = true, widthOnly;
    IPointer? capturedPointer;
    Bitmap? tile, preview;
    Rect tileBounds;
    public Tool ToolMode;
    public bool Labels, Leaders, Dark, Annotations;
    public double[]? Highlight;
    public Action<string>? Error;
    public Action? Changed;
    public Action<Tool,double[]>? Drawn;
    public Action<Vector>? Measuring;
    public Action<int>? Remove;

    public DrawingView(Engine engine)
    {
        this.engine = engine;
        ClipToBounds = true;
        Focusable = true;
        SizeChanged += (_,_) => { if (fit) Fit(widthOnly); else Refresh(); };
        timer.Tick += async (_,_) =>
        {
            if (rendering) return;
            timer.Stop();
            rendering=true;
            int version=revision;
            try { await RenderTile(); }
            catch (Exception ex) { if (revision==version) Error?.Invoke(ex.Message); }
            finally { rendering=false; }
        };
    }

    double W => angle % 180 == 0 ? sheet!.Width : sheet!.Height;
    double H => angle % 180 == 0 ? sheet!.Height : sheet!.Width;
    double FitZoom => Math.Max(.0001,Math.Min((Bounds.Width-32)/W,(Bounds.Height-32)/H));
    public string Percent => $"{zoom*75:0}%";

    // Marks and search hits stay in unrotated PDF points, even at 90/270 degrees.
    Point Screen(double x, double y)
    {
        (x,y) = angle switch
        {
            90 => (W-y,x), 180 => (W-x,H-y), 270 => (y,H-x), _ => (x,y)
        };
        return new(origin.X+x*zoom,origin.Y+y*zoom);
    }

    Point Pdf(Point p)
    {
        double x = (p.X-origin.X)/zoom, y = (p.Y-origin.Y)/zoom;
        return angle switch
        {
            90 => new(y,W-x), 180 => new(W-x,H-y), 270 => new(H-y,x), _ => new(x,y)
        };
    }

    public void Reset()
    {
        timer.Stop();
        revision++;
        ClearImages();
        sheet = null;
        Highlight = null;
        CancelDrag();
        InvalidateVisual();
    }

    void ClearImages()
    {
        tile?.Dispose();
        preview?.Dispose();
        tile = preview = null;
    }

    public void ShowAnnotations(bool visible)
    {
        Annotations=visible;
        ClearImages();
        Refresh();
    }

    public void Load(int number, Sheet info, PageState edits)
    {
        Reset();
        page = number;
        sheet = info;
        bands.Clear();
        longEdges.Clear();
        var edges=info.Segments;
        for(int i=0;i<edges.Length;i+=4)
        {
            int first=Band(Math.Min(edges[i+1],edges[i+3]));
            int last=Band(Math.Max(edges[i+1],edges[i+3]));
            if ((long)last-first>64) { longEdges.Add(i); continue; }
            for(int k=first;k<=last;k++)
            {
                if (!bands.TryGetValue(k,out var ids)) bands[k]=ids=new();
                ids.Add(i);
            }
        }
        state = edits;
        angle = edits.Angle ?? info.Angle;
        Fit(false);
    }

    public void Fit(bool width)
    {
        if (sheet == null) return;
        fit = true;
        widthOnly = width;
        zoom = width ? Math.Max(.0001,(Bounds.Width-32)/W) : FitZoom;
        origin = new(16,16);
        Refresh();
    }

    public void Zoom(double factor, Point? anchor = null)
    {
        if (sheet == null) return;
        fit = false;
        Point p = anchor ?? new Point(Bounds.Width/2,Bounds.Height/2);
        double next = Math.Clamp(zoom*factor,FitZoom/3,Math.Max(20,FitZoom*3));
        origin = p - (p-origin)*(next/zoom);
        zoom = next;
        Refresh();
    }

    public void Reveal(double[] coords)
    {
        Highlight = coords;
        fit = false;
        var bounds = Box(coords);
        double target = Math.Min(Bounds.Width/(bounds.Width/zoom+55),Bounds.Height/(bounds.Height/zoom+55));
        double next = Math.Max(FitZoom,Math.Min(6,target));
        origin = new Point(Bounds.Width/2,Bounds.Height/2) - (bounds.Center-origin)*(next/zoom);
        zoom = next;
        Refresh();
    }

    void Refresh()
    {
        if (sheet == null || Bounds.Width < 1 || Bounds.Height < 1) return;
        static double Limit(double p, double size, double span) =>
            size <= span ? (span-size)/2 : Math.Clamp(p,span-size-16,16);
        origin = new(Limit(origin.X,W*zoom,Bounds.Width),Limit(origin.Y,H*zoom,Bounds.Height));
        revision++;
        timer.Stop();
        timer.Start();
        InvalidateVisual();
        Changed?.Invoke();
    }

    async Task RenderTile()
    {
        if (sheet == null) return;
        int version = revision;
        if (preview == null)
        {
            var small = await engine.Image(new {op="render",page,angle,Annotations,zoom=1200/Math.Max(W,H),clip=(double[]?)null});
            if (version != revision) { small.Dispose(); return; }
            preview = small;
            InvalidateVisual();
        }
        double z = zoom*(TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        var area = new Rect(-origin.X/zoom,-origin.Y/zoom,Bounds.Width/zoom,Bounds.Height/zoom)
            .Intersect(new Rect(0,0,W,H));
        if (area.Width <= 0 || area.Height <= 0) return;
        z = Math.Min(z,Math.Sqrt(16000000/(area.Width*area.Height)));
        if (z*Math.Max(W,H) <= 1200)
        {
            tile?.Dispose();
            tile=null;
            InvalidateVisual();
            return;
        }
        double[] clip = [area.Left,area.Top,area.Right,area.Bottom];
        var image = await engine.Image(new {op="render",page,angle,Annotations,zoom=z,clip});
        if (version != revision) { image.Dispose(); return; }
        tile?.Dispose();
        tile = image;
        tileBounds = new(Math.Floor(area.X*z)/z,Math.Floor(area.Y*z)/z,image.PixelSize.Width/z,image.PixelSize.Height/z);
        InvalidateVisual();
    }

    Rect Box(double[] c)
    {
        var first = Screen(c[0],c[1]);
        double x=first.X,y=first.Y,r=x,b=y;
        for (int i=2;i<c.Length;i+=2)
        {
            var p = Screen(c[i],c[i+1]);
            x=Math.Min(x,p.X); y=Math.Min(y,p.Y);
            r=Math.Max(r,p.X); b=Math.Max(b,p.Y);
        }
        return new(x,y,r-x,b-y);
    }

    IEnumerable<(Point,Point)> Edges(Mark mark)
    {
        var c = mark.Coords;
        if (!mark.Count)
        {
            if(mark.Area) yield return (Screen(c[^2],c[^1]),Screen(c[0],c[1]));
            for (int i=2;i<c.Length;i+=2)
                yield return (Screen(c[i-2],c[i-1]),Screen(c[i],c[i+1]));
        }
        else
        {
            var b = Box(c);
            yield return (b.TopLeft,b.TopRight);
            yield return (b.TopRight,b.BottomRight);
            yield return (b.BottomRight,b.BottomLeft);
            yield return (b.BottomLeft,b.TopLeft);
        }
    }

    int Hit(Point p)
    {
        for (int i=state.Marks.Length-1;i>=0;i--)
        {
            bool inside=false;
            foreach (var (a,b) in Edges(state.Marks[i]))
            {
                Vector v=b-a, u=p-a;
                double t=Math.Clamp((u.X*v.X+u.Y*v.Y)/Math.Max(.001,v.X*v.X+v.Y*v.Y),0,1);
                if ((u-v*t).Length <= 5) return i;
                if((a.Y>p.Y)!=(b.Y>p.Y) && p.X<a.X+(p.Y-a.Y)*v.X/v.Y) inside=!inside;
            }
            if(ToolMode==Tool.Select && inside && !state.Marks[i].Line) return i;
        }
        return -1;
    }

    public override void Render(DrawingContext dc)
    {
        var viewport = new Rect(Bounds.Size);
        dc.FillRectangle(Dark ? Brush.Parse("#121315") : Brush.Parse("#d9dee5"),viewport);
        if (sheet == null) return;
        var paper = new Rect(origin,new Size(W*zoom,H*zoom));
        dc.FillRectangle(Brushes.White,paper);
        using var clipped = dc.PushClip(paper);
        if (preview != null) dc.DrawImage(preview,paper);
        if (tile != null)
            dc.DrawImage(tile,new Rect(origin.X+tileBounds.X*zoom,origin.Y+tileBounds.Y*zoom,
                                       tileBounds.Width*zoom,tileBounds.Height*zoom));
        if(selectionState!=state.Marks) ResetSelection();
        for(int index=0;index<state.Marks.Length;index++)
        {
            var mark=previews.GetValueOrDefault(index,state.Marks[index]);
            if (!pens.TryGetValue(mark.Color,out var pen)) pens[mark.Color]=pen=new Pen(Brush.Parse(mark.Color),2.5);
            foreach (var (a,b) in Edges(mark)) dc.DrawLine(pen,a,b);
        }
        DrawSelection(dc);
        if (Highlight != null)
            dc.DrawRectangle(Brush.Parse("#45ffcb00"),new Pen(Brushes.DarkOrange,2),Box(Highlight).Inflate(5));
        if (Labels || Leaders)
            foreach (var label in state.Labels)
            {
                if (Leaders)
                    for(int i=2;i<label.Leader.Length;i+=2)
                    {
                        var a=label.Leader;
                        dc.DrawLine(new Pen(Brushes.SlateGray,2),Screen(a[i-2],a[i-1]),Screen(a[i],a[i+1]));
                    }
                Point p=Screen(label.X,label.Y);
                if (!Labels || !viewport.Contains(p)) continue;
                var text = new FormattedText(label.Text+(zoom>1 ? " · "+label.Source : ""),
                    CultureInfo.CurrentCulture, FlowDirection.LeftToRight,Typeface.Default,12,
                    label.Conflict ? Brushes.Purple : label.Uncertain ? Brushes.DarkOrange : Brushes.DarkGreen);
                dc.FillRectangle(Brushes.White,new Rect(p,new Size(text.Width,text.Height)));
                dc.DrawText(text,p);
            }
        if (snapped is Point snap)
            dc.DrawRectangle(Brushes.White,new Pen(Brushes.DeepSkyBlue,2),new Rect(snap.X-4,snap.Y-4,8,8));
        if(vertices.Count>0)
        {
            var pen=new Pen(Brushes.DodgerBlue,2);
            Point Project(Point p)=>Screen(p.X,p.Y);
            for(int i=1;i<vertices.Count;i++) dc.DrawLine(pen,Project(vertices[i-1]),Project(vertices[i]));
            dc.DrawLine(pen,Project(vertices[^1]),cursor);
            if(ToolMode==Tool.Area) dc.DrawLine(pen,cursor,Project(vertices[0]));
        }
        if ((dragging && !panning && ToolMode!=Tool.Select) || calibration != null)
        {
            var pen=new Pen(Brushes.DodgerBlue,2);
            var a=calibration is Point start ? Screen(start.X,start.Y) : down;
            if (ToolMode is Tool.Line or Tool.Area or Tool.Calibrate) dc.DrawLine(pen,a,cursor);
            else dc.DrawRectangle(null,pen,new Rect(a,cursor).Normalize());
        }
    }

    public void CancelDrag()
    {
        capturedPointer?.Capture(null);
        ResetSelection();
        vertices.Clear();
        snapped=null;
        calibration=null;
        dragging=false;
        InvalidateVisual();
    }

    static int Band(double y)=>(int)Math.Clamp(Math.Floor(y/32),-100000,100000);

    Point Target(Point raw,KeyModifiers keys,Point? anchor)
    {
        snapped=null;
        if (ToolMode is not (Tool.Line or Tool.Area or Tool.Calibrate or Tool.Select)) return raw;
        var p=Pdf(raw);
        bool locked=anchor.HasValue && keys.HasFlag(KeyModifiers.Shift);
        var start=anchor.GetValueOrDefault();
        bool horizontal=Math.Abs(p.X-start.X)>=Math.Abs(p.Y-start.Y);
        if (locked) p=horizontal ? new Point(p.X,start.Y) : new Point(start.X,p.Y);
        if (keys.HasFlag(KeyModifiers.Alt)) return Screen(p.X,p.Y);
        double radius=8/zoom, best=radius*radius;
        var result=p;
        var s=sheet!.Segments;
        void TryPoint(double x,double y,double weight)
        {
            if (x<0 || x>sheet.Width || y<0 || y>sheet.Height) return;
            double d=(x-p.X)*(x-p.X)+(y-p.Y)*(y-p.Y);
            if (d>radius*radius || d*weight>=best) return;
            best=d*weight;
            result=new Point(x,y);
            snapped=Screen(x,y);
        }
        void Segment(double x,double y,double r,double b)
        {
            if (p.X<Math.Min(x,r)-radius || p.X>Math.Max(x,r)+radius) return;
            double dx=r-x,dy=b-y;
            if (locked && (horizontal ? dy : dx)!=0)
            {
                double t=horizontal ? (p.Y-y)/dy : (p.X-x)/dx;
                if (t>=0 && t<=1) TryPoint(horizontal ? x+t*dx : p.X,horizontal ? p.Y : y+t*dy,1);
                return;
            }
            if (locked && Math.Abs(horizontal ? y-p.Y : x-p.X)>1e-7) return;
            double dot=(p.X-x)*dx+(p.Y-y)*dy;
            double u=Math.Clamp(dot/Math.Max(1e-12,dx*dx+dy*dy),0,1);
            TryPoint(x,y,.25);
            TryPoint(r,b,.25);
            if ((x-p.X)*(x-p.X)+(y-p.Y)*(y-p.Y)>radius*radius &&
                (r-p.X)*(r-p.X)+(b-p.Y)*(b-p.Y)>radius*radius)
                TryPoint(x+u*dx,y+u*dy,1);
        }
        void Edge(int i)=>Segment(s[i],s[i+1],s[i+2],s[i+3]);
        if(ToolMode==Tool.Select)
            for(int index=0;index<state.Marks.Length;index++)
            {
                if(chosen.Contains(index) && (moving==null || points.Any(h=>h.MarkIndex==index))) continue;
                var mark=state.Marks[index];
                if(!Box(mark.Coords).Inflate(8).Contains(raw)) continue;
                foreach(var (a,b) in Edges(mark))
                {
                    var u=Pdf(a); var v=Pdf(b);
                    Segment(u.X,u.Y,v.X,v.Y);
                }
            }
        for(int k=Band(p.Y-radius);k<=Band(p.Y+radius);k++)
            if (bands.TryGetValue(k,out var ids)) foreach(int i in ids) Edge(i);
        foreach(int i in longEdges) Edge(i);
        return Screen(result.X,result.Y);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        snapped=null;
        InvalidateVisual();
        base.OnPointerExited(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        capturedPointer=null;
        previews.Clear();
        marquee=false;
        dragging=false;
        InvalidateVisual();
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if(dragging && ToolMode==Tool.Select) return;
        Zoom(Math.Pow(1.2,e.Delta.Y),e.GetPosition(this));
        e.Handled=true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (sheet==null) return;
        Focus();
        var point=e.GetCurrentPoint(this);
        down=cursor=point.Position;
        if(ToolMode==Tool.Select && !point.Properties.IsMiddleButtonPressed)
        {
            panning=false;
            BeginSelection(e);
            return;
        }
        if (point.Properties.IsRightButtonPressed)
        {
            CancelDrag();
            int i=Hit(down);
            if (ToolMode is not (Tool.Calibrate or Tool.Select) && i>=0) Remove?.Invoke(i);
            return;
        }
        panStart=origin;
        panning=point.Properties.IsMiddleButtonPressed || ToolMode==Tool.Pan;
        if(!panning && ToolMode is Tool.Line or Tool.Area or Tool.Count)
        {
            cursor=Target(down,e.KeyModifiers,vertices.Count==0 ? null : vertices[^1]);
            var p=Pdf(cursor);
            if(!new Rect(0,0,sheet.Width,sheet.Height).Contains(p)) return;
            if(ToolMode==Tool.Count)
            {
                Drawn?.Invoke(Tool.Count,[p.X-4,p.Y-4,p.X+4,p.Y+4]);
                return;
            }
            if(vertices.Count==0 || ((Vector)(p-vertices[^1])).Length*zoom>2) vertices.Add(p);
            if(e.ClickCount>=2 && vertices.Count>=(ToolMode==Tool.Area ? 3 : 2))
            {
                if(ToolMode==Tool.Area)
                {
                    if(vertices[^1]==vertices[0]) vertices.RemoveAt(vertices.Count-1);
                    double cross=0;
                    for(int i=0;i<vertices.Count;i++)
                    {
                        var a=vertices[i];
                        var b=vertices[(i+1)%vertices.Count];
                        cross+=a.X*b.Y-a.Y*b.X;
                    }
                    if(Math.Abs(cross)<1e-8)
                    {
                        Error?.Invoke("Place at least three non-collinear area points.");
                        InvalidateVisual();
                        return;
                    }
                }
                var coords=vertices.SelectMany(v=>new[]{v.X,v.Y}).ToArray();
                vertices.Clear();
                Drawn?.Invoke(ToolMode,coords);
            }
            InvalidateVisual();
            e.Handled=true;
            return;
        }
        if (!panning) down=cursor=Target(down,e.KeyModifiers,calibration);
        dragging=true;
        capturedPointer=e.Pointer;
        e.Pointer.Capture(this);
        e.Handled=true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        cursor=e.GetPosition(this);
        if (dragging && panning)
        {
            fit=false;
            origin=panStart+(cursor-down);
            Refresh();
        }
        else if(dragging && ToolMode==Tool.Select)
        {
            PreviewSelection(cursor,e.KeyModifiers);
            InvalidateVisual();
        }
        else if(vertices.Count>0)
        {
            cursor=Target(cursor,e.KeyModifiers,vertices[^1]);
            Measuring?.Invoke(Pdf(cursor)-vertices[^1]);
            InvalidateVisual();
        }
        else if (dragging || calibration!=null)
        {
            cursor=Target(cursor,e.KeyModifiers,calibration ?? Pdf(down));
            if (ToolMode is Tool.Line or Tool.Area or Tool.Calibrate)
                Measuring?.Invoke(Pdf(cursor)-(calibration ?? Pdf(down)));
            InvalidateVisual();
        }
        else if (sheet!=null && ToolMode is Tool.Line or Tool.Area or Tool.Calibrate)
        {
            Target(cursor,e.KeyModifiers,null);
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (!dragging || sheet==null) return;
        dragging=false;
        if(!panning && ToolMode==Tool.Select) CommitSelection(e.GetPosition(this),e.KeyModifiers);
        e.Pointer.Capture(null);
        InvalidateVisual();
        if (panning || ToolMode==Tool.Select) return;
        var a=calibration ?? Pdf(down);
        cursor=Target(e.GetPosition(this),e.KeyModifiers,a);
        var b=Pdf(cursor);
        var bounds=new Rect(0,0,sheet.Width,sheet.Height);
        if (!bounds.Contains(a) || !bounds.Contains(b)) return;
        Vector delta=a-b;
        if (delta.Length*zoom<3)
        {
            if (ToolMode==Tool.Calibrate) calibration=a;
            return;
        }
        calibration=null;
        if (ToolMode==Tool.Symbols)
        {
            var r=new Rect(a,b).Normalize();
            if (Math.Min(r.Width,r.Height)<1) return;
            a=r.TopLeft; b=r.BottomRight;
        }
        Drawn?.Invoke(ToolMode,[a.X,a.Y,b.X,b.Y]);
    }
}
