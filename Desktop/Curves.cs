using Avalonia;

namespace BOQBuilder;

// Controls are offsets from the anchor in unrotated PDF points.
readonly record struct Knot(Point At,Vector In=default,Vector Out=default,bool Smooth=false)
{
    public static Knot[] Of(Mark mark)
    {
        if(mark.Nodes!=null) return mark.Nodes;
        var c=mark.Coords;
        if(mark.Count) return [new(new(c[0],c[1])),new(new(c[2],c[1])),new(new(c[2],c[3])),new(new(c[0],c[3]))];
        return Enumerable.Range(0,c.Length/2).Select(i=>new Knot(new Point(c[2*i],c[2*i+1]))).ToArray();
    }

    public static Point Mix(Point a,Point b,double t)=>new(a.X+(b.X-a.X)*t,a.Y+(b.Y-a.Y)*t);

    public static (int Index,double Time) Nearest(Knot[] nodes,bool closed,Point target)
    {
        double best=double.MaxValue,time=0;
        int index=0;
        for(int i=0;i<nodes.Length-(closed ? 0 : 1);i++)
        {
            var a=nodes[i];
            var b=nodes[(i+1)%nodes.Length];
            Point prev=a.At;
            for(int j=1;j<=64;j++)
            {
                double t=j/64d;
                var p=Mix(a.At,a.At+a.Out,t);
                var q=Mix(a.At+a.Out,b.At+b.In,t);
                var r=Mix(b.At+b.In,b.At,t);
                var end=Mix(Mix(p,q,t),Mix(q,r,t),t);
                Vector edge=end-prev,delta=target-prev;
                double u=Math.Clamp((delta.X*edge.X+delta.Y*edge.Y)/Math.Max(1e-14,edge.SquaredLength),0,1);
                double distance=(delta-edge*u).Length;
                if(distance<best) { best=distance; index=i; time=(j-1+u)/64; }
                prev=end;
            }
        }
        return (index,time);
    }

    public static Knot[] Insert(Knot[] nodes,bool closed,Point target)
    {
        // Subdivide at the nearest parameter without changing the existing path.
        var (index,time)=Nearest(nodes,closed,target);
        int next=(index+1)%nodes.Length;
        var left=nodes[index];
        var right=nodes[next];
        time=Math.Clamp(time,.001,.999);
        var first=Mix(left.At,left.At+left.Out,time);
        var middle=Mix(left.At+left.Out,right.At+right.In,time);
        var last=Mix(right.At+right.In,right.At,time);
        var before=Mix(first,middle,time);
        var after=Mix(middle,last,time);
        var at=Mix(before,after,time);
        nodes[index]=left with {Out=first-left.At};
        nodes[next]=right with {In=last-right.At};
        var added=left.Out.Length+right.In.Length==0 ? new Knot(at) : new Knot(at,before-at,after-at,true);
        return [..nodes.Take(index+1),added,..nodes.Skip(index+1)];
    }

    public static Mark Shape(Mark mark,Knot[] nodes)
    {
        if(mark.Count)
            return mark with {Coords=[nodes[0].At.X,nodes[0].At.Y,nodes[2].At.X,nodes[2].At.Y]};
        var values=new List<double>();
        void Add(Point p) { values.Add(p.X); values.Add(p.Y); }
        void Flatten(Point a,Point b,Point c,Point d,int depth)
        {
            Vector chord=d-a,u=b-a,v=c-a;
            double Error(Vector w)
            {
                double t=Math.Clamp((w.X*chord.X+w.Y*chord.Y)/Math.Max(1e-14,chord.SquaredLength),0,1);
                return (w-chord*t).Length;
            }
            if(depth>=14 || Math.Max(Error(u),Error(v))<=.025) { Add(d); return; }
            var ab=Mix(a,b,.5); var bc=Mix(b,c,.5); var cd=Mix(c,d,.5);
            var l=Mix(ab,bc,.5); var r=Mix(bc,cd,.5); var mid=Mix(l,r,.5);
            Flatten(a,ab,l,mid,depth+1);
            Flatten(mid,r,cd,d,depth+1);
        }
        Add(nodes[0].At);
        for(int i=1;i<nodes.Length+(mark.Area ? 1 : 0);i++)
        {
            var a=nodes[i-1]; var b=nodes[i%nodes.Length];
            if(a.Out.Length+b.In.Length==0) Add(b.At);
            else Flatten(a.At,a.At+a.Out,b.At+b.In,b.At,0);
        }
        if(mark.Area) values.RemoveRange(values.Count-2,2);
        return mark with {Nodes=nodes,Coords=values.ToArray()};
    }
}
