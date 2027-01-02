using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace BOQBuilder;

sealed partial class DrawingView
{
    readonly record struct Handle(int MarkIndex,int Node,int Side=0);
    readonly HashSet<int> chosen=new();
    readonly HashSet<Handle> points=new();
    readonly Dictionary<int,Mark> previews=new();
    Mark[]? selectionState;
    Handle? moving;
    bool marquee,subtract;
    public Action? Edited;
    public Action<HashSet<Mark>>? SelectionChanged;
    public Func<bool>? CanEdit;

    void ResetSelection()
    {
        chosen.Clear();
        points.Clear();
        previews.Clear();
        moving=null;
        marquee=false;
        selectionState=state.Marks;
    }
    void NotifySelection()
    {
        SelectionChanged?.Invoke(chosen.Select(i=>state.Marks[i]).ToHashSet());
        InvalidateVisual();
    }
    public void Deselect()
    {
        CancelDrag();
        NotifySelection();
    }
    Point Project(Point p)=>Screen(p.X,p.Y);
    static Point Position(Knot k,int side)=>side<0 ? k.At+k.In : side>0 ? k.At+k.Out : k.At;

    void DrawSelection(DrawingContext dc)
    {
        var pen=new Pen(Brushes.DodgerBlue,2);
        foreach(int i in chosen)
        {
            var mark=previews.GetValueOrDefault(i,state.Marks[i]);
            foreach(var (a,b) in Edges(mark)) dc.DrawLine(pen,a,b);
            var nodes=Knot.Of(mark);
            for(int n=0;n<nodes.Length;n++)
            {
                var k=nodes[n];
                var anchor=Project(k.At);
                for(int side=-1;side<=1;side++)
                {
                    var p=Project(Position(k,side));
                    var fill=points.Contains(new Handle(i,n,side)) ? Brushes.Gold : Brushes.White;
                    if(side==0) dc.DrawRectangle(fill,pen,new Rect(p.X-4,p.Y-4,8,8));
                    else if(p!=anchor)
                    {
                        dc.DrawLine(pen,anchor,p);
                        dc.DrawEllipse(fill,pen,p,4,4);
                    }
                }
            }
        }
        if(marquee && dragging)
            dc.DrawRectangle(Brush.Parse("#285ba7ff"),new Pen(subtract ? Brushes.OrangeRed : Brushes.DodgerBlue,1),
                new Rect(down,cursor).Normalize());
    }

    Handle? HandleAt(Point query,IEnumerable<int> owners)
    {
        Handle? hit=null;
        double nearest=7;
        foreach(int i in owners)
        {
            var nodes=Knot.Of(state.Marks[i]);
            for(int n=0;n<nodes.Length;n++)
                for(int side=-1;side<=1;side++)
                {
                    Point p=Position(nodes[n],side);
                    if(side!=0 && p==nodes[n].At) continue;
                    double distance=((Vector)(Project(p)-query)).Length;
                    if(distance<nearest) { hit=new Handle(i,n,side); nearest=distance; }
                }
        }
        return hit;
    }

    void BeginSelection(PointerPressedEventArgs e)
    {
        if(CanEdit?.Invoke()!=true) return;
        if(selectionState!=state.Marks) ResetSelection();
        Highlight=null;
        snapped=null;
        e.Handled=true;
        bool right=e.GetCurrentPoint(this).Properties.IsRightButtonPressed;
        bool shift=e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        subtract=e.KeyModifiers.HasFlag(KeyModifiers.Control);
        moving=HandleAt(down,chosen);
        int index=moving?.MarkIndex ?? Hit(down);
        if((right || shift) && moving==null && index>=0) moving=HandleAt(down,new[]{index});
        if(right && shift)
        {
            if(moving is Handle h) points.Remove(h);
            NotifySelection();
            return;
        }
        marquee=!right && (index<0 || subtract);
        if(!marquee && index>=0)
        {
            if(!chosen.Contains(index) && !shift && (!right || points.Count==0)) { chosen.Clear(); points.Clear(); }
            chosen.Add(index);
            if(moving is Handle h)
            {
                if(!shift && !right && !points.Contains(h)) points.Clear();
                points.Add(h);
            }
            else if(!right && !shift) points.Clear();
            NotifySelection();
        }
        if(right)
        {
            if(index>=0) SelectionMenu(index,Pdf(down));
            return;
        }
        dragging=true;
        capturedPointer=e.Pointer;
        e.Pointer.Capture(this);
    }

    void SelectionMenu(int index,Point target)
    {
        var menu=new ContextMenu();
        void Item(string text,Action action,bool enabled=true)
        {
            var option=new MenuItem {Header=text,IsEnabled=enabled};
            option.Click+=(_,_)=>{
                if(selectionState==state.Marks && CanEdit?.Invoke()==true) action();
            };
            menu.Items.Add(option);
        }
        var mark=state.Marks[index];
        if(!mark.Count)
        {
            void Edge(bool curved)
            {
                var nodes=Knot.Of(mark).ToArray();
                var (a,_)=Knot.Nearest(nodes,mark.Area,target);
                int b=(a+1)%nodes.Length;
                Vector direction=nodes[b].At-nodes[a].At;
                nodes[a]=nodes[a] with {Out=curved ? direction/3 : default,Smooth=false};
                nodes[b]=nodes[b] with {In=curved ? direction/(-3) : default,Smooth=false};
                previews[index]=Knot.Shape(mark,nodes);
                ApplyChanges();
            }
            Item("Add point",()=>{
                var nodes=Knot.Insert(Knot.Of(mark).ToArray(),mark.Area,target);
                var old=Knot.Of(mark);
                int inserted=0;
                while(inserted<old.Length && old[inserted].At==nodes[inserted].At) inserted++;
                var remapped=points.Select(p=>p.MarkIndex==index && p.Node>=inserted ? p with {Node=p.Node+1} : p).ToArray();
                previews[index]=Knot.Shape(mark,nodes);
                ApplyChanges(remapped.Append(new Handle(index,inserted)));
            });
            Item("Remove selected points",()=>ChangePoints("remove"),points.Count>0);
            Item("Smooth curve",()=>ChangePoints("smooth"),points.Count>0);
            Item("Sharp curve · incoming",()=>ChangePoints("in"),points.Count>0);
            Item("Sharp curve · outgoing",()=>ChangePoints("out"),points.Count>0);
            Item("Hard corner",()=>ChangePoints("corner"),points.Count>0);
            Item("Curve segment",()=>Edge(true));
            Item("Straighten segment",()=>Edge(false));
        }
        Item("Delete selected markups",DeleteChosen);
        menu.Open(this);
    }

    void ChangePoints(string mode)
    {
        var next=new HashSet<Handle>();
        foreach(var group in points.GroupBy(p=>p.MarkIndex))
        {
            int i=group.Key;
            var mark=state.Marks[i];
            if(mark.Count) { next.UnionWith(group); continue; }
            var nodes=Knot.Of(mark).ToArray();
            var removed=new HashSet<int>();
            foreach(var set in group.GroupBy(p=>p.Node))
            {
                int n=set.Key;
                var k=nodes[n];
                if(mode=="remove")
                {
                    if(set.Any(p=>p.Side==0)) removed.Add(n);
                    else foreach(var h in set)
                        k=h.Side<0 ? k with {In=default,Smooth=false} : k with {Out=default,Smooth=false};
                }
                else
                {
                    bool first=mark.Line && n==0,last=mark.Line && n==nodes.Length-1;
                    Vector prev=first ? default : nodes[(n+nodes.Length-1)%nodes.Length].At-k.At;
                    Vector after=last ? default : nodes[(n+1)%nodes.Length].At-k.At;
                    Vector axis=after-prev;
                    if(axis.Length<1e-8) axis=after;
                    axis/=Math.Max(1e-8,axis.Length);
                    k=k with {
                        In=mode=="smooth" ? axis*(-prev.Length/3) : mode=="in" ? prev/3 : default,
                        Out=mode=="smooth" ? axis*(after.Length/3) : mode=="out" ? after/3 : default,
                        Smooth=mode=="smooth"};
                    next.Add(new Handle(i,n));
                }
                nodes[n]=k;
            }
            if(nodes.Length-removed.Count<(mark.Area ? 3 : 2))
            {
                Error?.Invoke("Keep two points on a line or three on an area.");
                previews.Clear();
                return;
            }
            previews[i]=Knot.Shape(mark,nodes.Where((_,n)=>!removed.Contains(n)).ToArray());
        }
        ApplyChanges(next);
    }

    void DeleteChosen()
    {
        if(chosen.Count==0 || selectionState!=state.Marks) return;
        state.Replace(state.Marks.Where((_,i)=>!chosen.Contains(i)).ToArray());
        ResetSelection();
        Edited?.Invoke();
        NotifySelection();
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if(e.Key==Key.Delete && ToolMode==Tool.Select && !dragging && CanEdit?.Invoke()==true && selectionState==state.Marks)
        {
            if(points.Count>0) ChangePoints("remove"); else DeleteChosen();
            e.Handled=true;
            return;
        }
        base.OnKeyDown(e);
    }

    static bool Crosses(Rect box,Point a,Point b)
    {
        double lo=0,hi=1;
        bool Axis(double x,double dx,double min,double max)
        {
            if(Math.Abs(dx)<1e-12) return x>=min && x<=max;
            double u=(min-x)/dx,v=(max-x)/dx;
            lo=Math.Max(lo,Math.Min(u,v));
            hi=Math.Min(hi,Math.Max(u,v));
            return hi>=lo;
        }
        return Axis(a.X,b.X-a.X,box.Left,box.Right) && Axis(a.Y,b.Y-a.Y,box.Top,box.Bottom);
    }

    void PreviewSelection(Point position,KeyModifiers keys)
    {
        previews.Clear();
        snapped=null;
        if(marquee || sheet==null || selectionState!=state.Marks || ((Vector)(position-down)).Length<2) return;
        Vector delta=Pdf(position)-Pdf(down);
        if(moving is Handle drag)
        {
            var anchor=Position(Knot.Of(state.Marks[drag.MarkIndex])[drag.Node],drag.Side);
            delta=Pdf(Target(Project(anchor+delta),keys,null))-anchor;
        }
        var owners=moving==null ? chosen : points.Select(h=>h.MarkIndex).ToHashSet();
        foreach(int i in owners)
        {
            var mark=state.Marks[i];
            var nodes=Knot.Of(mark).ToArray();
            bool Has(int n,int side=0)=>points.Contains(new Handle(i,n,side));
            if(mark.Count)
            {
                var c=mark.Coords.ToArray();
                if(moving==null || Has(0) || Has(3)) c[0]+=delta.X;
                if(moving==null || Has(0) || Has(1)) c[1]+=delta.Y;
                if(moving==null || Has(1) || Has(2)) c[2]+=delta.X;
                if(moving==null || Has(2) || Has(3)) c[3]+=delta.Y;
                if(c[2]<=c[0] || c[3]<=c[1]) { previews.Clear(); return; }
                previews[i]=mark with {Coords=c};
                continue;
            }
            for(int n=0;n<nodes.Length;n++)
            {
                var k=nodes[n];
                if(moving==null || Has(n)) k=k with {At=k.At+delta};
                else if(Has(n,-1) && Has(n,1))
                    k=k with {In=k.In+delta,Out=k.Out+delta,Smooth=false};
                else if(Has(n,-1) || Has(n,1))
                {
                    bool incoming=Has(n,-1);
                    Vector v=(incoming ? k.In : k.Out)+delta;
                    Vector other=incoming ? k.Out : k.In;
                    if(k.Smooth) other=v*(-other.Length/Math.Max(v.Length,1e-8));
                    k=incoming ? k with {In=v,Out=other} : k with {In=other,Out=v};
                }
                nodes[n]=k;
            }
            previews[i]=Knot.Shape(mark,nodes);
        }
        if(previews.Values.Any(m=>!Valid(m))) previews.Clear();
    }

    bool Valid(Mark mark)
    {
        var c=mark.Coords;
        double area=0;
        for(int i=0;i<c.Length;i+=2)
        {
            if(sheet==null || c[i]<0 || c[i]>sheet.Width || c[i+1]<0 || c[i+1]>sheet.Height) return false;
            int j=(i+2)%c.Length;
            if((j!=0 || mark.Area) && c[i]==c[j] && c[i+1]==c[j+1]) return false;
            area+=c[i]*c[j+1]-c[j]*c[i+1];
        }
        return !mark.Area || Math.Abs(area)>1e-8;
    }

    void ApplyChanges(IEnumerable<Handle>? newPoints=null)
    {
        if(previews.Count==0 || selectionState!=state.Marks || CanEdit?.Invoke()!=true) return;
        if(previews.Values.Any(m=>!Valid(m)))
        {
            previews.Clear();
            Error?.Invoke("Keep the geometry inside the sheet and avoid collapsed edges.");
            InvalidateVisual();
            return;
        }
        var marks=state.Marks.ToArray();
        foreach(var (index,mark) in previews) marks[index]=mark;
        if(newPoints!=null)
        {
            points.Clear();
            points.UnionWith(newPoints);
        }
        points.RemoveWhere(h=>h.Side!=0 && previews.TryGetValue(h.MarkIndex,out var changed) &&
            changed.Nodes is { } nodes && Position(nodes[h.Node],h.Side)==nodes[h.Node].At);
        previews.Clear();
        state.Replace(marks);
        selectionState=marks;
        Edited?.Invoke();
        NotifySelection();
    }

    void CommitSelection(Point position,KeyModifiers keys)
    {
        if(selectionState!=state.Marks) return;
        if(marquee)
        {
            var box=new Rect(down,position).Normalize();
            if(box.Width+box.Height<4)
            {
                int hit=Hit(position);
                if(subtract && hit>=0) chosen.Remove(hit);
            }
            else for(int i=0;i<state.Marks.Length;i++)
                if(Edges(state.Marks[i]).Any(edge=>Crosses(box,edge.Item1,edge.Item2)))
                {
                    if(subtract) chosen.Remove(i); else chosen.Add(i);
                }
            points.RemoveWhere(p=>!chosen.Contains(p.MarkIndex));
            marquee=false;
            NotifySelection();
        }
        else
        {
            PreviewSelection(position,keys);
            ApplyChanges();
        }
        snapped=null;
    }
}
