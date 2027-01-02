using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace BOQBuilder;

sealed partial class Studio : Window
{
    readonly Engine engine = new();
    readonly DrawingView view;
    readonly Dictionary<int,PageState> pages = new();
    readonly TextBox number = Field("1",54), find = Field("",165), subject = Field("Duct",135), score = Field("85",48);
    readonly TextBlock total = Text("/ 0"), zoom = Text("100%"), status = Text("Open a PDF to start"),
        notice = Text(""), scaleText = Text("Scale"), provider = Text("OCR · Idle");
    readonly ComboBox layer = new() { Width=208, PlaceholderText="CAD layer" };
    readonly CheckBox allSystems=new(){Content="Trace all MEP subjects",MinHeight=24,IsChecked=true};
    readonly CheckBox ocr = Check("OCR"), full = Check("Full OCR"), labels = Check("Labels"), leaders = Check("Leaders");
    readonly StackPanel thumbs = new(), bookmarks = new();
    readonly ScrollViewer thumbScroll = new();
    readonly DockPanel sidebar=new();
    readonly ContentControl sideBody=new(){HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
    readonly List<(Button Button,Control Body)> sideTabs=new();
    int sideIndex;
    void OpenSide(int index)
    {
        if(!sideBody.IsVisible) ToggleSide();
        sideIndex=index;
        sideBody.Content=sideTabs[index].Body;
        foreach(var tab in sideTabs)
            tab.Button.Background=tab.Body==sideBody.Content ? Brush.Parse("#555097da") : Brushes.Transparent;
        QueueThumbs();
    }
    bool AllPages {get;set;}
    readonly TextBlock dimensions=Text(""), searchInfo=Text(""),measureInfo=Text("");
    readonly TextBox markLabel=Field("",160);
    readonly WrapPanel matching=new();
    readonly Border header = new(), footer = new();
    readonly Dictionary<Tool,Button> tools = new();
    readonly List<ShapePath> icons = new();
    readonly Dictionary<int,Bitmap> cache = new();
    readonly TextBlock welcome = Text("Open a drawing");
    readonly DispatcherTimer thumbTimer = new() { Interval=TimeSpan.FromMilliseconds(130) };
    Document? doc;
    Sheet? sheet;
    int page, hit, generation;
    string file="", query="";
    Search? search;
    bool busy, closing, loadingThumbs, dark;
    PageState State => Page(page);
    PageState Page(int index) => pages.TryGetValue(index,out var state) ? state : pages[index]=new();
    Scale? Current => State.Effective;

    public Studio()
    {
        var prefs=ReadPreferences();
        SelectTheme();
        Title="BOQBuilder";
        Width=1380; Height=900; MinWidth=900; MinHeight=610;
        WindowState=WindowState.Maximized;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        view = new(engine);
        view.Error = Tell;
        view.Changed = ()=>zoom.Text=view.Percent;
        view.Measuring = delta =>
        {
            if (Current is Scale s && view.ToolMode==Tool.Line)
            {
                double metres=Math.Sqrt(Math.Pow(delta.X*s.X,2)+Math.Pow(delta.Y*s.Y,2))*.0254/72;
                Tell($"Length   {metres.ToString("F"+s.Precision)} m");
            }
            else Tell($"Paper length   {delta.Length*25.4/72:0.###} mm");
        };
        view.Drawn = (mode,c) => Run(()=>Draw(mode,c));
        view.CanEdit=()=>!busy;
        view.Edited=()=>Update();
        view.Remove = i => { if (!busy) { State.Replace(State.Marks.Where((_,n)=>n!=i).ToArray()); Update(); } };
        engine.Progress = Tell;
        engine.Fallback = RecordFallback;
        engine.Provider = name=>provider.Text=name.StartsWith("MEP") ? name : "OCR · "+name;
        labels.IsCheckedChanged += (_,_) => { view.Labels=labels.IsChecked==true; view.InvalidateVisual(); };
        leaders.IsCheckedChanged += (_,_) => { view.Leaders=leaders.IsChecked==true; view.InvalidateVisual(); };
        find.Watermark="Find in PDF";
        find.TextChanged+=(_,_)=>{ search=null; searchInfo.Text=""; results.ItemsSource=null; view.Highlight=null; view.InvalidateVisual(); };
        var annotations=Check("PDF marks");
        annotations.IsCheckedChanged+=(_,_)=>view.ShowAnnotations(annotations.IsChecked==true);
        find.KeyDown += (_,e) => { if(e.Key==Key.Enter) Run(Find); };
        number.KeyDown += (_,e) => {
            if(e.Key==Key.Enter) Run(()=>Go(int.TryParse(number.Text,out int n) ? n-1 : -1));
        };

        var top = Row(
            ToolButton("Pages and bookmarks","M2 3H20V19H2Z M8 3V19",ToggleSide),
            ToolButton("Markups list","M2 3H20V19H2Z M2 13H20",ToggleList),
            ToolButton("Open PDF","M2 18V4H9L11 7H20V18Z M2 10H20",()=>Run(Open)),
            ToolButton("Print original PDF","M6 8V2H16V8 M6 16H2V8H20V16H16 M6 13H16V20H6Z M16 10H18",()=>Run(Print)),
            Divider(),
            Btn("Tracing Model Manager",()=>Run(ManageModels)),Btn("Options",()=>Run(ShowOptions)));
        if(OcrPackage.Current is { } package)
        {
            SetOcrAvailability(package.Installed);
        }
        var properties=new Grid {ColumnDefinitions=new ColumnDefinitions("62,*"),RowDefinitions=new RowDefinitions("Auto,Auto")};
        void Property(int row,string name,TextBox field)
        {
            var caption=Text(name);
            field.Width=double.NaN;
            field.HorizontalAlignment=HorizontalAlignment.Stretch;
            field.Margin=new Thickness(0,2);
            Grid.SetRow(caption,row);
            Grid.SetRow(field,row);
            Grid.SetColumn(field,1);
            properties.Children.Add(caption);
            properties.Children.Add(field);
        }
        Property(0,"Subject",subject);
        Property(1,"Label",markLabel);
        var auto=Btn("AUTO TRACE",()=>Run(()=>TracePage("auto")));
        auto.Background=Brush.Parse("#006da8"); auto.Foreground=Brushes.White; auto.FontWeight=FontWeight.Bold;
        var export=Btn("Export",()=>Run(Export));
        export.Background=Brush.Parse("#087644");
        export.Foreground=Brushes.White;
        export.FontWeight=FontWeight.Bold;
        var drawing=Row(
            Mode(Tool.Pan,"Pan","M6 12V5Q8 3 9 5V11V3Q11 1 12 3V11V5Q14 3 15 5V12V8Q17 6 18 8V15L15 20H8L2 12Q2 9 6 12Z"),
            Mode(Tool.Select,"Select and edit markups","M4 2L19 13L12 13L16 20L13 21L9 14L4 19Z"),
            Btn("Undo",Undo),Btn("Redo",Redo),auto,export,
            Btn("Review unresolved",()=>Run(Review)),Divider(),ocr,full,
            Btn("Detect text",()=>Run(()=>TracePage("labels"))),Btn("Cancel",()=>engine.Cancel=true),Divider(),annotations,labels,leaders);
        var modes=Row(
            Mode(Tool.Symbols,"Find symbols","M2 7V2H7 M15 2H20V7 M2 15V20H7 M15 20H20V15 M15 11A4 4 0 1 1 7 11A4 4 0 1 1 15 11"),
            Mode(Tool.Count,"Count","M11 2L20 19H2Z M8 13H14 M11 10V16"),
            Mode(Tool.Line,"Polylength","M2 18L8 5L15 13L20 2"),
            Mode(Tool.Area,"Area","M2 8L12 2L20 9V19H2Z"));
        matching.Children.Add(Text("Match %   "));
        matching.Children.Add(score);
        markLabel.Watermark="Optional label";
        header.Child = new StackPanel { Children={top,drawing} };
        header.Padding=new Thickness(7,3);
        status.FontSize=12;
        notice.FontSize=12;
        notice.TextTrimming=TextTrimming.CharacterEllipsis;
        var legend=Row();
        foreach(var (color,title) in new[]{("#009765","Confirmed"),("#2476d1","Connected"),
            ("#8044bd","Conflict"),("#ed790b","Unresolved"),("#dc2447","Check connection")})
        {
            legend.Children.Add(new Border {Width=8,Height=8,CornerRadius=new CornerRadius(4),
                Background=Brush.Parse(color),Margin=new Thickness(10,0,5,0)});
            legend.Children.Add(new TextBlock {Text=title,FontSize=12});
        }
        DockPanel.SetDock(legend,Dock.Right);
        provider.FontWeight=FontWeight.SemiBold;
        provider.MaxWidth=380;
        provider.TextTrimming=TextTrimming.CharacterEllipsis;
        provider.PropertyChanged+=(_,e)=>{
            if(e.Property==TextBlock.TextProperty) ToolTip.SetTip(provider,provider.Text);
        };
        provider.Margin=new Thickness(12,0,0,0);
        DockPanel.SetDock(provider,Dock.Right);
        status.TextTrimming=TextTrimming.CharacterEllipsis;
        fallbackButton=Btn("GPU fallback details",ShowFallbacks);
        fallbackButton.IsVisible=false;
        DockPanel.SetDock(fallbackButton,Dock.Right);
        footer.Child=new StackPanel { Spacing=1,Children={new DockPanel {Children={fallbackButton,provider,status}},new DockPanel {Children={legend,notice}}} };
        footer.Padding=new Thickness(10,2);
        thumbScroll.Content=thumbs;
        thumbScroll.ScrollChanged += (_,_)=>QueueThumbs();
        thumbTimer.Tick += async (_,_)=>{ thumbTimer.Stop(); await LoadThumbs(); };
        var rail=new StackPanel {Spacing=3,Margin=new Thickness(1,4)};
        var strip=new Border {Width=34,BorderThickness=new Thickness(0,0,1,0),BorderBrush=Brushes.Gray,Child=rail};
        DockPanel.SetDock(strip,Dock.Left);
        sidebar.Children.Add(strip);
        sidebar.Children.Add(sideBody);
        void Tab(string title,string path,Control content)
        {
            var icon=new ShapePath {Data=Geometry.Parse(path),Width=13.2,Height=13.2,Stretch=Stretch.Uniform,StrokeThickness=1.2};
            icons.Add(icon);
            int index=sideTabs.Count;
            var tab=Btn("",()=>OpenSide(index));
            tab.Content=icon;
            tab.Width=30;
            tab.Height=26;
            tab.Padding=new Thickness(0);
            tab.VerticalContentAlignment=VerticalAlignment.Center;
            ToolTip.SetTip(tab,title);
            Avalonia.Automation.AutomationProperties.SetName(tab,title);
            sideTabs.Add((tab,content));
            rail.Children.Add(tab);
        }
        ScrollViewer Section(string title,params Control[] controls)
        {
            var stack=new StackPanel {Spacing=5,Margin=new Thickness(6)};
            var heading=Text(title);
            heading.FontWeight=FontWeight.Bold;
            stack.Children.Add(heading);
            foreach(var control in controls) stack.Children.Add(control);
            return new ScrollViewer {Content=stack};
        }
        Tab("Thumbnails","M2 2H9V9H2Z M13 2H20V9H13Z M2 13H9V20H2Z M13 13H20V20H13Z",ThumbnailPanel());
        Tab("Bookmarks","M5 2H17V20L11 15L5 20Z",Section("Bookmarks",bookmarks));
        Tab("Layers","M1 7L11 2L21 7L11 12Z M1 11L11 16L21 11 M1 15L11 20L21 15",Section("CAD layers",Text("Active tracing model"),ModelPicker(),layer,
            Btn("Trace lines",()=>Run(()=>TracePage("lines"))),Btn("Pair edges",()=>Run(()=>TracePage("pair"))),
            Btn("Pipe network",()=>Run(()=>TracePage("network")))));
        Tab("Measurements","M1 6H21V16H1Z M5 6V12 M9 6V10 M13 6V12 M17 6V10",
            Section("Measurements",modes,matching,measureInfo,properties,allSystems,
                Text("Length   m     Area   m²")));
        Tab("Set scale","M2 16L16 2L20 6L6 20Z M6 12L9 15 M10 8L13 11 M14 4L17 7",
            Section("Set scale",scaleText,scaleEditor));
        Tab("Find in PDF","M16 9A7 7 0 1 1 2 9A7 7 0 1 1 16 9 M14 14L20 20",
            Section("Find in PDF",find,Row(Btn("Find next",()=>Run(Find)),Btn("Find all",()=>Run(FindAll))),
                searchMarks,searchLabels,searchLeaders,searchInfo,results));
        ConfigureResults();
        results.SelectionChanged+=(_,_)=>{
            if(results.SelectedItem is Found item) Run(async ()=>{
                if(page!=item.Index) await Go(item.Index);
                view.Reveal(item.Coords);
            });
        };
        OpenSide(0);
        var start=new StackPanel { HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Center,
            Spacing=12, Children={welcome,Btn("Open PDF…",()=>Run(Open))} };
        welcome.FontSize=22;
        welcome.FontWeight=FontWeight.SemiBold;
        var center=new Grid { Children={view,start} };
        welcomePanel=start;
        DockPanel.SetDock(header,Dock.Top);
        DockPanel.SetDock(footer,Dock.Bottom);
        var fitButtons=Row(
            ToolButton("Fit width","M2 3V19 M20 3V19 M3 11H19 M7 7L3 11L7 15 M15 7L19 11L15 15",()=>view.Fit(true)),
            ToolButton("Fit page","M5 2H17V20H5Z M8 5H14 M8 17H14",()=>view.Fit(false)),
            ToolButton("Rotate left","M3 10C3 0 19 0 19 11C19 16 15 19 11 19 M2 4L3 10L9 9",()=>Rotate(-90)),
            ToolButton("Rotate right","M19 10C19 0 3 0 3 11C3 16 7 19 11 19 M20 4L19 10L13 9",()=>Rotate(90)),dimensions);
        var zoomButtons=Row(
            ToolButton("Zoom out","M16 9A7 7 0 1 1 2 9A7 7 0 1 1 16 9 M5 9H13 M14 14L20 20",()=>view.Zoom(.8)),
            zoom,
            ToolButton("Zoom in","M16 9A7 7 0 1 1 2 9A7 7 0 1 1 16 9 M5 9H13 M9 5V13 M14 14L20 20",()=>view.Zoom(1.25)));
        var pageButtons=Row(
            Btn("First",()=>Run(()=>Go(0))),
            ToolButton("Previous page","M19 11H3 M10 4L3 11L10 18",()=>Run(()=>Go(page-1))),
            Text("Page"),number,total,
            ToolButton("Next page","M3 11H19 M12 4L19 11L12 18",()=>Run(()=>Go(page+1))),
            Btn("Last",()=>Run(()=>Go((doc?.Count ?? 1)-1))));
        fitButtons.HorizontalAlignment=HorizontalAlignment.Left;
        pageButtons.HorizontalAlignment=HorizontalAlignment.Center;
        DockPanel.SetDock(zoomButtons,Dock.Right);
        var viewControls=new DockPanel {Children={zoomButtons,fitButtons}};
        var navigation=new Grid {RowDefinitions=new RowDefinitions("Auto,Auto"),
            Children={viewControls,pageButtons}};
        void ArrangeNavigation()
        {
            double sideWidth=Math.Max(fitButtons.Bounds.Width,zoomButtons.Bounds.Width);
            Grid.SetRow(pageButtons,navigation.Bounds.Width<2*sideWidth+pageButtons.Bounds.Width ? 1 : 0);
        }
        foreach(var group in new Control[]{navigation,fitButtons,zoomButtons,pageButtons})
            group.SizeChanged+=(_,_)=>ArrangeNavigation();
        DockPanel.SetDock(navigation,Dock.Bottom);
        var viewer=new DockPanel {Children={navigation,center}};
        Content=new DockPanel { Children={header,footer,Workspace(viewer)} };
        if(prefs!=null) RestorePanels(prefs);
        workspace.SizeChanged+=(_,_)=>{
            if(workspace.Bounds.Width<650 || workspace.Bounds.Height<260) return;
            workspace.ColumnDefinitions[0].MaxWidth=Math.Max(275,workspace.Bounds.Width-355);
            workspace.RowDefinitions[2].MaxHeight=Math.Max(112,workspace.Bounds.Height-145);
        };
        themeChoice.SelectionChanged+=(_,_)=>SelectTheme();
        ActualThemeVariantChanged+=(_,_)=>SetTheme(ActualThemeVariant==ThemeVariant.Dark);
        SetTheme(ActualThemeVariant==ThemeVariant.Dark);
        Choose(Tool.Pan);
        ToolTip.SetTip(labels,"Show detected system codes and sizes on the drawing");
        ToolTip.SetTip(leaders,"Show the detected lines connecting callouts to drawing objects");
        KeyDown+=(_,e)=>{
            if (e.Key==Key.Escape)
            {
                e.Handled=true;
                if(busy) { RequestStop(); return; }
                if(view.ToolMode==Tool.Select) view.Deselect(); else Choose(Tool.Pan);
                view.Highlight=null;
                view.InvalidateVisual();
            }
            if ((e.KeyModifiers & (KeyModifiers.Control|KeyModifiers.Meta))==0) return;
            switch(e.Key)
            {
                case Key.O: Run(Open); break;
                case Key.F: OpenSide(5); find.Focus(); find.SelectAll(); break;
                case Key.P: Run(Print); break;
                case Key.Z when e.Source is not TextBox: Traverse(e.KeyModifiers.HasFlag(KeyModifiers.Shift)); break;
                case Key.Y when e.Source is not TextBox: Redo(); break;
                default: return;
            }
            e.Handled=true;
        };
        Closing+=async (_,e)=>{
            if (closing) return;
            if (busy) { e.Cancel=true; Tell("Wait for the operation to finish or cancel OCR."); return; }
            if (!pages.Values.Any(p=>p.Dirty)) return;
            e.Cancel=true;
            if (await Confirm("Discard unsaved takeoff changes?","Discard and close")) { closing=true; Close(); }
        };
        Closed+=(_,_)=>{ SavePreferences(); closing=true; generation++; thumbTimer.Stop(); ClearThumbs(); view.Reset(); engine.Dispose(); };
    }

    readonly StackPanel welcomePanel;
    static TextBlock Text(string s)=>new(){Text=s,VerticalAlignment=VerticalAlignment.Center};
    static TextBox Field(string s,double w)=>new(){Text=s,Width=w,MinHeight=26,Padding=new Thickness(6,2),VerticalContentAlignment=VerticalAlignment.Center};
    static CheckBox Check(string s)=>new(){Content=s,MinHeight=24,VerticalAlignment=VerticalAlignment.Center};
    static Border Divider()=>new(){Width=1,Height=21,Margin=new Thickness(5,0),Background=Brushes.Gray};
    static WrapPanel Row(params Control[] controls)
    {
        var panel=new WrapPanel();
        foreach(var c in controls) { c.Margin=new Thickness(2,1); panel.Children.Add(c); }
        return panel;
    }
    static Button Btn(string title,Action? action=null)
    {
        var b=new Button {Content=title,HorizontalContentAlignment=HorizontalAlignment.Center,MinHeight=24,MinWidth=0,Padding=new Thickness(7,2)};
        if(action!=null) b.Click+=(_,_)=>action();
        return b;
    }
    Button ToolButton(string title,string data,Action action)
    {
        var icon=new ShapePath {Data=Geometry.Parse(data),Width=16.5,Height=16.5,Stretch=Stretch.Uniform,StrokeThickness=1.2};
        icons.Add(icon);
        var b=Btn("",action);
        b.Content=icon;
        b.Padding=new Thickness(3.75);
        ToolTip.SetTip(b,title);
        Avalonia.Automation.AutomationProperties.SetName(b,title);
        return b;
    }
    Button Mode(Tool tool,string title,string path)=>tools[tool]=ToolButton(title,path,()=>Choose(tool));

    void SetTheme(bool night)
    {
        dark=view.Dark=night;
        Background=Brush.Parse(night ? "#1b1c1f" : "#f5f7fa");
        header.Background=footer.Background=Brush.Parse(night ? "#242528" : "#ffffff");
        foreach(var icon in icons) icon.Stroke=night ? Brushes.WhiteSmoke : Brush.Parse("#233448");
        foreach(var (key,b) in tools)
            b.Background=key==view.ToolMode ? Brush.Parse(night ? "#11557a" : "#c4e6ff") : Brushes.Transparent;
        view.InvalidateVisual();
    }
    void Choose(Tool tool)
    {
        view.CancelDrag();
        view.ToolMode=tool;
        matching.IsVisible=tool==Tool.Symbols;
        measureInfo.IsVisible=tool!=Tool.Pan;
        measureInfo.Text=tool==Tool.Line ? "Polylength" : tool==Tool.Symbols ? "Find symbols" : tool.ToString();
        foreach(var (key,b) in tools)
            b.Background=key==tool ? Brush.Parse(dark ? "#11557a" : "#c4e6ff") : Brushes.Transparent;
        view.Cursor=new Cursor(tool switch {Tool.Pan=>StandardCursorType.Hand,Tool.Select=>StandardCursorType.Arrow,_=>StandardCursorType.Cross});
        if (tool==Tool.Calibrate) Tell("Click two points or drag along a known length. Esc cancels.");
        else Tell(tool switch { Tool.Pan=>"Drag to pan", Tool.Select=>"Drag to add · Ctrl-drag to subtract · Shift+left/right for points · Right-click to edit · Esc clears", Tool.Symbols=>"Drag around a symbol to find similar copies",
            Tool.Count=>"Click to add a count", _=>"Click to place vertices · Double-click to finish · Esc cancels" });
    }

    async void Run(Func<Task> action)
    {
        if (busy) return;
        busy=true;
        engine.Cancel=false;
        try { await action(); }
        catch(Exception e) { Tell(e.Message); }
        finally { busy=false; QueueThumbs(); }
    }
    void Tell(string message)
    {
        notice.Text=message.ReplaceLineEndings(" ");
        ToolTip.SetTip(notice,message);
    }
    void Update(bool refresh=true)
    {
        if (sheet==null) return;
        if(refresh) RefreshList();
        zoom.Text=view.Percent;
        int lines=State.Marks.Count(m=>m.Line);
        var s=Current;
        scaleText.Text=s==null ? "Set scale…" : (State.Manual==null ? "Auto " : "Manual ")+
            (s.X==s.Y ? $"1:{s.X:0.####}" : $"X 1:{s.X:0.###}  Y 1:{s.Y:0.###}");
        dimensions.Text=$"{sheet.Width*2.54/72:F2} × {sheet.Height*2.54/72:F2} cm   ·   {scaleText.Text}";
        status.Text=$"Page {page+1} / {doc!.Count}     •     {lines} lines     {State.Marks.Count(m=>m.Area)} areas     {State.Marks.Count(m=>m.Count)} counts     •     "+
            (State.Manual==null ? sheet.Evidence : "Manual scale") + "     •     Wheel zoom   /   Middle drag pan   /   Select tool + right-click to edit";
        view.InvalidateVisual();
    }
}
