using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using System.Globalization;

namespace BOQBuilder;

sealed partial class Studio
{
    bool askingEscape;
    async Task<bool> ConfirmEscape(Window owner,string prompt)
    {
        if(askingEscape) return false;
        askingEscape=true;
        try
        {
            var content=new StackPanel {Spacing=12,Children={Text(prompt)}};
            var confirm=Dialog("Confirm",content,false);
            content.Children.Add(Row(Btn("Keep open",()=>confirm.Close(false)),Btn("Confirm",()=>confirm.Close(true))));
            return await confirm.ShowDialog<bool>(owner);
        }
        finally { askingEscape=false; }
    }
    async void RequestStop()
    {
        if(await ConfirmEscape(this,"Stop the current operation?") && busy) engine.Cancel=true;
    }
    Window Dialog(string title, Control body,bool askEscape=true)
    {
        var window=new Window
        {
            Title=title,
            SizeToContent=SizeToContent.WidthAndHeight,CanResize=false,
            ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner
        };
        window.Content=new Border {Padding=new Thickness(22),Child=body};
        window.KeyDown+=async (_,e)=>{
            if(e.Key!=Key.Escape || e.Handled) return;
            e.Handled=true;
            if(!askEscape) { window.Close(false); return; }
            if(await ConfirmEscape(window,"Close this window or stop its current operation?") && window.IsVisible)
                window.Close();
        };
        return window;
    }

    Task<bool> Confirm(string prompt,string action,Control? field=null)
    {
        var body=new StackPanel {Spacing=10,MaxWidth=450,Children={new TextBlock {Text=prompt,TextWrapping=TextWrapping.Wrap}}};
        var win=Dialog("BOQBuilder",body);
        if(field!=null) body.Children.Add(field);
        var actions=Row(Btn("Cancel",()=>win.Close(false)),Btn(action,()=>win.Close(true)));
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        body.Children.Add(actions);
        return win.ShowDialog<bool>(this);
    }

    readonly List<double> presets=[20,25,50,75,100,150,200,250,500];
    string? calibrationRange;
    int calibrationPrecision=2;
    readonly ContentControl scaleEditor=new();

    static IEnumerable<int> SelectedPages(string? range,int current,int count)
    {
        string value=range?.Trim().ToLowerInvariant() ?? "";
        if (value=="all") return Enumerable.Range(0,count);
        if (value=="current") return [current];
        var pages=new SortedSet<int>();
        foreach(string part in value.Split(','))
        {
            var bounds=part.Split('-');
            if(bounds.Length>2 || !int.TryParse(bounds[0],out int first) ||
                !int.TryParse(bounds[^1],out int last) || first<1 || last<first || last>count)
                throw new ArgumentException($"Enter pages 1–{count}, e.g. 1,3-5.");
            for(int n=first;n<=last;n++) pages.Add(n-1);
        }
        return pages;
    }

    void SetScale(double? measured)
    {
        if (sheet==null) return;
        var body=new StackPanel {Spacing=5};
        scaleEditor.Content=body;
        var current=Current;
        string defaultRange=AllPages ? "All" : "Current";
        var range=Field(measured==null ? defaultRange : calibrationRange ?? defaultRange,142);
        body.Children.Add(Row(Text("Pages"),range,Btn($"Current ({page+1})",()=>range.Text="Current"),
            Btn("All",()=>range.Text="All"),Text("e.g. 1,3-5")));
        body.Children.Add(Text($"Grid    {(sheet.Ratio>0 ? $"1:{sheet.Ratio:0.####}   ·   " : "")}{sheet.Evidence}"));
        var preset=new RadioButton{Content="Preset",GroupName="kind"};
        var custom=new RadioButton{Content="Custom",GroupName="kind",IsChecked=true};
        var list=new ComboBox{Width=105};
        void RefreshPresets(double value)
        {
            list.ItemsSource=presets.Select(r=>$"1:{r:0.#####}").ToArray();
            list.SelectedIndex=Math.Max(0,presets.IndexOf(value));
        }
        RefreshPresets(current?.X ?? 100);
        list.SelectionChanged+=(_,_)=>preset.IsChecked=true;
        string[] units=["mm","cm","m","in","ft"];
        double[] metres=[.001,.01,1,.0254,.3048];
        ComboBox Unit(int index)=>new() {Width=80,ItemsSource=units,SelectedIndex=index};
        var paper=Field(measured.HasValue ? (measured.Value*100).ToString("G12") : "1",134);
        var paperUnit=Unit(1);
        var real=Field(measured.HasValue ? "" : ((current?.X ?? 100)/100).ToString("G12"),125);
        real.Watermark="Actual length";
        var realUnit=Unit(2);
        var separate=Check("Separate Y scale");
        var yPaper=Field("1",134);
        var yPaperUnit=Unit(1);
        var yReal=Field(((current?.Y ?? 100)/100).ToString("G12"),125);
        var yUnit=Unit(2);
        static StackPanel LengthGroup(string prefix,TextBox amount,ComboBox unit)
        {
            amount.Width=108;
            amount.Height=unit.Height=32;
            var axis=Text(prefix);
            axis.Width=17;
            return new StackPanel {Orientation=Orientation.Horizontal,Spacing=4,Children={axis,amount,unit}};
        }
        var xGroup=LengthGroup("X:",paper,paperUnit);
        var xRow=Row(xGroup,LengthGroup("=",real,realUnit));
        var yRow=Row(LengthGroup("Y:",yPaper,yPaperUnit),LengthGroup("=",yReal,yUnit));
        separate.IsChecked=measured==null && current!=null && current.X!=current.Y;
        void Axes()
        {
            yRow.IsVisible=separate.IsChecked==true;
            xGroup.Children[0].Opacity=yRow.IsVisible ? 1 : 0;
        }
        separate.IsCheckedChanged+=(_,_)=>Axes();
        Axes();
        void Sync()
        {
            bool editing=custom.IsChecked==true;
            xRow.IsEnabled=separate.IsEnabled=yRow.IsEnabled=editing;
            paper.IsReadOnly=measured!=null;
            paperUnit.IsEnabled=measured==null;
        }
        custom.IsCheckedChanged+=(_,_)=>Sync();
        Sync();
        var precision=new ComboBox {ItemsSource=new[]{"1","0.1","0.01","0.001","0.0001"},
            Width=124, SelectedIndex=measured==null ? current?.Precision ?? 2 : calibrationPrecision};
        var error=Text("");
        error.Foreground=Brushes.IndianRed;
        error.TextWrapping=TextWrapping.Wrap;
        double Ratio(TextBox a,ComboBox u,TextBox b,ComboBox v)
        {
            static double Number(TextBox input)
            {
                string text=(input.Text ?? "").Trim().Replace(',','.');
                if(!double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,out double n) || !double.IsFinite(n) || n<=0)
                    throw new ArgumentException("Enter positive paper and real lengths.");
                return n;
            }
            double r=Number(b)*metres[v.SelectedIndex]/(Number(a)*metres[u.SelectedIndex]);
            if (!(r>0 && r<100000)) throw new ArgumentException("Scale must be greater than 0 and below 100000.");
            return r;
        }
        void Guard(Action action)
        {
            try { action(); } catch(ArgumentException ex) { error.Text=ex.Message; }
        }
        void Apply(bool reset)
        {
            var targets=SelectedPages(range.Text,page,doc!.Count);
            Scale? value=null;
            if(!reset)
            {
                double x=preset.IsChecked==true ? presets[list.SelectedIndex] : Ratio(paper,paperUnit,real,realUnit);
                double y=custom.IsChecked==true && separate.IsChecked==true ? Ratio(yPaper,yPaperUnit,yReal,yUnit) : x;
                value=new(x,y,precision.SelectedIndex);
            }
            foreach(int index in targets)
            {
                var state=Page(index);
                state.Manual=value;
                if(state.Marks.Any(m=>!m.Count)) state.Dirty=true;
            }
            Update();
            Tell(reset ? "Automatic grid scale restored." : "Manual scale applied. Verify against a known dimension.");
            SetScale(null);
        }
        var calibrate=Btn("Calibrate",()=>Guard(()=>{
            SelectedPages(range.Text,page,doc!.Count);
            calibrationRange=range.Text;
            calibrationPrecision=precision.SelectedIndex;
            Choose(Tool.Calibrate);
        }));
        var save=Btn("+ Add preset",()=>Guard(()=>{
            double ratio=Ratio(paper,paperUnit,real,realUnit);
            if(!presets.Contains(ratio)) presets.Add(ratio);
            RefreshPresets(ratio);
            preset.IsChecked=true;
        }));
        body.Children.Add(Row(preset,list,custom,calibrate,save));
        body.Children.Add(Text("Paper length = real length"));
        body.Children.Add(xRow);
        body.Children.Add(separate);
        body.Children.Add(yRow);
        body.Children.Add(Row(Text("Precision (m)"),precision));
        body.Children.Add(error);
        foreach(var field in new Control[]{range,paper,real,yPaper,yReal,list,paperUnit,realUnit,yPaperUnit,yUnit,precision,preset,custom})
        {
            field.KeyDown+=(_,e)=>{
                if(e.Key!=Key.Enter || field is ComboBox {IsDropDownOpen:true}) return;
                e.Handled=true;
                Guard(()=>Apply(false));
            };
        }
        var actions=Row(Btn("Auto Scale",()=>Guard(()=>Apply(true))));
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        body.Children.Add(actions);
        if(measured!=null) OpenSide(4);
    }
}
