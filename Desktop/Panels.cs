using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace BOQBuilder;

sealed partial class Studio
{
    readonly Grid workspace=new()
    {
        ColumnDefinitions=new ColumnDefinitions("320,5,*"),
        RowDefinitions=new RowDefinitions("*,5,180")
    };
    readonly GridSplitter vertical=new() { ResizeDirection=GridResizeDirection.Columns,
        ResizeBehavior=GridResizeBehavior.PreviousAndNext, HorizontalAlignment=HorizontalAlignment.Stretch,
        VerticalAlignment=VerticalAlignment.Stretch,Background=Brush.Parse("#60838b96") };
    readonly GridSplitter horizontal=new() { ResizeDirection=GridResizeDirection.Rows,
        ResizeBehavior=GridResizeBehavior.PreviousAndNext, HorizontalAlignment=HorizontalAlignment.Stretch,
        VerticalAlignment=VerticalAlignment.Stretch,Background=Brush.Parse("#60838b96") };
    readonly DockPanel panel=new();
    readonly ListBox rows=new();
    readonly TextBox filter=Field("",190);
    readonly TextBlock count=Text("");
    readonly ComboBox kind=new(){ItemsSource=new[]{"All types","Polylength","Counts","Flagged","Area"},SelectedIndex=0,Width=118};
    GridLength sideWidth=new(320),listHeight=new(180);


    void ToggleSide()
    {
        var col=workspace.ColumnDefinitions[0];
        if (sideBody.IsVisible) sideWidth=col.Width;
        bool show=sideBody.IsVisible=!sideBody.IsVisible;
        col.MinWidth=show ? 275 : 34;
        col.Width=show ? sideWidth : new GridLength(34);
        workspace.ColumnDefinitions[1].Width=new GridLength(5);
        QueueThumbs();
    }

    void ToggleList()
    {
        var row=workspace.RowDefinitions[2];
        if (panel.IsVisible) listHeight=row.Height;
        bool show=panel.IsVisible=!panel.IsVisible;
        row.MinHeight=show ? 112 : 0;
        row.Height=show ? listHeight : new GridLength(0);
        workspace.RowDefinitions[1].Height=new GridLength(5);
        RefreshList();
    }

    Grid Workspace(Control drawing)
    {
        workspace.ColumnDefinitions[0].MinWidth=275;
        workspace.ColumnDefinitions[2].MinWidth=350;
        workspace.RowDefinitions[0].MinHeight=140;
        workspace.RowDefinitions[2].MinHeight=112;
        static void HandleBorder(GridSplitter grip,Control content,Action toggle)
        {
            grip.AddHandler(InputElement.PointerPressedEvent,(_,e)=>{
                if(!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
                if(e.ClickCount==2) { e.Handled=true; toggle(); }
                else if(!content.IsVisible) e.Handled=true;
            },Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }
        HandleBorder(vertical,sideBody,ToggleSide);
        HandleBorder(horizontal,panel,ToggleList);
        Grid.SetColumn(vertical,1);
        Grid.SetColumn(drawing,2);
        Grid.SetRow(horizontal,1);
        Grid.SetRow(panel,2);
        Grid.SetColumnSpan(horizontal,3);
        Grid.SetColumnSpan(panel,3);
        foreach(var c in new Control[]{sidebar,vertical,drawing,horizontal,panel}) workspace.Children.Add(c);

        filter.Watermark="Search markups";
        filter.TextChanged+=(_,_)=>RefreshList();
        kind.SelectionChanged+=(_,_)=>RefreshList();
        var title=Text("Markups list");
        title.FontWeight=FontWeight.SemiBold;
        title.FontSize=12;
        var bar=Row(title,filter,kind,ColumnPicker(),RedButton("Edit selected",()=>Run(()=>EditMarks(null))),RedButton("Learn selected",()=>Run(LearnSelected)),count,grouped,fold);
        rows.SelectionMode=SelectionMode.Multiple;
        grouped.IsCheckedChanged+=(_,_)=>RefreshList();
        fold.Click+=(_,_)=>{
            bool collapse=visibleGroups.Any(s=>!collapsed.Contains(s));
            foreach(var s in visibleGroups)
                if(collapse) collapsed.Add(s); else collapsed.Remove(s);
            RefreshList();
        };
        DockPanel.SetDock(bar,Dock.Top);
        panel.Children.Add(bar);
        tableScroll.Content=headings;
        DockPanel.SetDock(tableScroll,Dock.Top);
        panel.Children.Add(tableScroll);
        panel.Children.Add(rows);
        rows.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty,ScrollBarVisibility.Auto);
        rows.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty,ScrollBarVisibility.Visible);
        rows.SetValue(ScrollViewer.AllowAutoHideProperty,false);
        rows.Loaded+=(_,_)=>{
            var scroll=rows.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            if(scroll==null || scroll==rowScroll) return;
            rowScroll=scroll;
            scroll.ScrollChanged+=(_,_)=>{
                tableScroll.Margin=new Thickness(0,0,Math.Max(0,scroll.Bounds.Width-scroll.Viewport.Width),0);
                tableScroll.Offset=new Vector(scroll.Offset.X,0);
            };
        };
        BuildHeaders();
        rows.Padding=new Thickness(0);
        rows.BorderThickness=new Thickness(0);
        rows.Styles.Add(new Style(x=>x.OfType<ListBoxItem>())
        {
            Setters={new Setter(ListBoxItem.HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch),
                new Setter(ListBoxItem.PaddingProperty,new Thickness(0)),
                new Setter(ListBoxItem.MarginProperty,new Thickness(0)),
                new Setter(ListBoxItem.MinHeightProperty,22d)}
        });
        rows.ItemTemplate=new FuncDataTemplate<Entry>((item,_)=>item==null ? null : BuildRow(item));
        bool selectingFromDrawing=false;
        view.SelectionChanged=marks=>{
            if(!panel.IsVisible) return;
            selectingFromDrawing=true;
            try
            {
                rows.SelectedItems!.Clear();
                foreach(var entry in rows.Items.OfType<Entry>())
                    if(entry.Mark!=null && marks.Contains(entry.Mark)) rows.SelectedItems.Add(entry);
                if(rows.SelectedIndex>=0) rows.ScrollIntoView(rows.SelectedIndex);
            }
            finally { selectingFromDrawing=false; }
        };
        rows.SelectionChanged+=(_,_)=>{
            if(selectingFromDrawing) return;
            if (sheet!=null && rows.SelectedItems?.Count==1 && rows.SelectedItem is Entry {Mark: Mark mark} entry)
                Run(async ()=>{
                    if(entry.PageIndex!=page) await Go(entry.PageIndex,fromList:true);
                    view.Reveal(mark.Coords);
                });
        };
        return workspace;
    }

    record Entry(Mark? Mark,string[] Cells,double? Measurement=null,int PageIndex=-1);
    readonly CheckBox grouped=new(){FontSize=12,MinHeight=24,Content="Group by subject",IsChecked=true};
    readonly Button fold=new(){Content="Collapse all"};
    readonly HashSet<string> collapsed=new(StringComparer.OrdinalIgnoreCase);
    string[] visibleGroups=[];
    readonly string[] columns=["Subject","Page","Type","Measurement","Status","Source","Label","Author","Date","Color","Layer"];
    readonly Grid headings=new();
    ScrollViewer? rowScroll;
    readonly ScrollViewer tableScroll=new(){HorizontalScrollBarVisibility=ScrollBarVisibility.Hidden,
        VerticalScrollBarVisibility=ScrollBarVisibility.Disabled};
    readonly double[] widths=[240,80,115,185,135,165,140,120,165,95,205];
    readonly List<int> order=[];
    readonly HashSet<int> hidden=[];
    int[] visible=[];
    readonly Dictionary<int,Button> sortButtons=new();
    static readonly IBrush separator=Brush.Parse("#607f8993");
    int sortColumn;
    bool descending;

    static void Place(Grid grid,Control control,int column)
    {
        Grid.SetColumn(control,column);
        grid.Children.Add(control);
    }

    Button ColumnPicker()
    {
        var menu=new StackPanel();
        var checks=new List<CheckBox>();
        for(int i=0;i<columns.Length;i++)
        {
            int id=i;
            if(!order.Contains(id)) order.Add(id);
            var check=Check(columns[id]);
            check.IsChecked=!hidden.Contains(id);
            check.IsEnabled=hidden.Contains(id) || hidden.Count<columns.Length-1;
            checks.Add(check);
            check.IsCheckedChanged+=(_,_)=>{
                if(check.IsChecked==true) hidden.Remove(id); else hidden.Add(id);
                foreach(var option in checks)
                    option.IsEnabled=option.IsChecked!=true || hidden.Count<columns.Length-1;
                BuildHeaders();
            };
            menu.Children.Add(check);
        }
        return new Button {Content="Columns ▾",Flyout=new Flyout {Content=menu}};
    }

    void BuildHeaders()
    {
        visible=order.Where(id=>!hidden.Contains(id)).ToArray();
        if(hidden.Contains(sortColumn))
        {
            collapsed.Clear();
            sortColumn=visible[0];
            descending=false;
        }
        headings.Children.Clear();
        headings.ColumnDefinitions.Clear();
        sortButtons.Clear();
        for(int i=0;i<visible.Length;i++)
        {
            int index=visible[i];
            headings.ColumnDefinitions.Add(new ColumnDefinition {Width=new GridLength(widths[index])});
            var button=Btn(columns[index],()=>{
                if(sortColumn!=index) collapsed.Clear();
                descending=sortColumn==index && !descending;
                sortColumn=index;
                SortIndicators();
                RefreshList();
            });
            EnableReorder(button,index);
            button.HorizontalAlignment=HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment=HorizontalAlignment.Left;
            button.Padding=new Thickness(6,2);
            button.CornerRadius=new CornerRadius(0);
            button.FontSize=12;
            button.FontWeight=FontWeight.SemiBold;
            sortButtons[index]=button;
            Place(headings,button,i);

            var grip=new Border {Width=8,HorizontalAlignment=HorizontalAlignment.Right,
                Background=Brushes.Transparent,BorderThickness=new Thickness(0,0,1,0),
                BorderBrush=separator,Cursor=new Cursor(StandardCursorType.SizeWestEast)};
            var column=headings.ColumnDefinitions[i];
            double origin=0;
            grip.PointerPressed+=(_,e)=>{
                if(!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
                origin=e.GetPosition(workspace).X-column.Width.Value;
                e.Pointer.Capture(grip);
                e.Handled=true;
            };
            grip.PointerMoved+=(_,e)=>{
                if(e.Pointer.Captured==grip)
                    column.Width=new GridLength(widths[index]=Math.Clamp(e.GetPosition(workspace).X-origin,58,1600));
            };
            grip.PointerReleased+=(_,e)=>e.Pointer.Capture(null);
            Place(headings,grip,i);
        }
        SortIndicators();
        RefreshList();
    }

    void EnableReorder(Button button,int id)
    {
        double? start=null;
        int slot=-1;
        var line=new Border {Background=Brushes.DodgerBlue,Width=3,IsHitTestVisible=false};
        void Clear()
        {
            start=null;
            slot=-1;
            if(headings.Children.Contains(line)) headings.Children.Remove(line);
        }
        button.AddHandler(InputElement.PointerPressedEvent,(_,e)=>{
            if(e.GetCurrentPoint(button).Properties.IsLeftButtonPressed)
                start=e.GetPosition(workspace).X;
        },Avalonia.Interactivity.RoutingStrategies.Tunnel);
        button.AddHandler(InputElement.PointerMovedEvent,(_,e)=>{
            if(start==null || !e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            if(slot<0 && Math.Abs(e.GetPosition(workspace).X-start.Value)<5) return;
            var x=e.GetPosition(tableScroll).X;
            if(rowScroll!=null && (x<20 || x>tableScroll.Bounds.Width-20))
                rowScroll.Offset=new Vector(Math.Max(0,rowScroll.Offset.X+(x<20 ? -24 : 24)),rowScroll.Offset.Y);
            double remaining=e.GetPosition(headings).X;
            slot=0;
            while(slot<visible.Length && remaining>=widths[visible[slot]]/2)
                remaining-=widths[visible[slot++]];
            line.HorizontalAlignment=slot==visible.Length ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            Grid.SetColumn(line,Math.Min(slot,visible.Length-1));
            if(!headings.Children.Contains(line)) headings.Children.Add(line);
        },Avalonia.Interactivity.RoutingStrategies.Tunnel);
        button.AddHandler(InputElement.PointerReleasedEvent,(_,e)=>{
            int target=slot;
            Clear();
            if(target<0) return;
            e.Handled=true;
            e.Pointer.Capture(null);
            int from=Array.IndexOf(visible,id);
            if(target==from || target==from+1) return;
            order.Remove(id);
            order.Insert(target==visible.Length ? order.Count : order.IndexOf(visible[target]),id);
            BuildHeaders();
        },Avalonia.Interactivity.RoutingStrategies.Tunnel);
        button.PointerCaptureLost+=(_,_)=>Clear();
    }

    void SortIndicators()
    {
        grouped.Content="Group by "+columns[sortColumn];
        foreach(int i in visible)
        {
            sortButtons[i].BorderBrush=i==sortColumn ? Brushes.DodgerBlue : Brushes.Transparent;
            sortButtons[i].BorderThickness=new Thickness(0,0,0,2);
            sortButtons[i].Content=columns[i]+(sortColumn==i ? descending ? "  ▼" : "  ▲" : "");
        }
    }

    Control BuildRow(Entry entry)
    {
        var grid=new Grid {Height=22};
        if(entry.Mark==null)
        {
            string key=entry.Cells[0];
            string summary=$"{key} ({entry.Cells[2]})    ·    {entry.Cells[3]}    ·    {entry.Cells[4]}    ·    {entry.Cells[5]}";
            void Toggle()
            {
                if(!collapsed.Add(key)) collapsed.Remove(key);
                RefreshList();
            }
            var toggle=Btn((collapsed.Contains(key) ? "▶  " : "▼  ")+summary,Toggle);
            toggle.AddHandler(InputElement.PointerPressedEvent,(_,e)=>{
                if(!e.GetCurrentPoint(toggle).Properties.IsLeftButtonPressed) return;
                e.Handled=true;
                Toggle();
            },Avalonia.Interactivity.RoutingStrategies.Tunnel);
            toggle.MinWidth=visible.Sum(i=>widths[i]);
            ToolTip.SetTip(toggle,summary);
            toggle.FontSize=12;
            toggle.FontWeight=FontWeight.SemiBold;
            toggle.HorizontalAlignment=HorizontalAlignment.Stretch;
            toggle.HorizontalContentAlignment=HorizontalAlignment.Left;
            toggle.Background=Brush.Parse("#20828d97");
            toggle.Padding=new Thickness(6,0);
            toggle.MinHeight=0;
            toggle.Height=22;
            return toggle;
        }
        for(int i=0;i<visible.Length;i++)
        {
            int id=visible[i];
            var col=new ColumnDefinition();
            col[!ColumnDefinition.WidthProperty]=headings.ColumnDefinitions[i][!ColumnDefinition.WidthProperty];
            grid.ColumnDefinitions.Add(col);
            var cell=new Border {BorderBrush=separator,BorderThickness=new Thickness(0,0,1,0)};
            var label=Text(entry.Cells[id]);
            label.FontSize=12;
            label.TextTrimming=TextTrimming.CharacterEllipsis;
            label.Margin=new Thickness(i==0 ? 18 : 8,0,5,0);
            if(id==9) cell.Child=new Border {Child=label,BorderBrush=Brush.Parse(entry.Mark.Color),
                BorderThickness=new Thickness(6,0,0,0)};
            else cell.Child=label;
            if(id is 0 or 4 or 6 or 9)
            {
                cell.Background=Brushes.Transparent;
                ToolTip.SetTip(cell,"Double-click to edit "+columns[id]);
                cell.DoubleTapped+=(_,e)=>{
                    e.Handled=true;
                    Run(()=>EditMarks(entry,id));
                };
            }
            Place(grid,cell,i);
        }
        return grid;
    }

    void RefreshList()
    {
        if (!panel.IsVisible) return;
        if (sheet==null) { rows.ItemsSource=null; count.Text=""; visibleGroups=[]; return; }
        Entry Describe(int index,Mark m)
        {
            var scale=Page(index).Effective;
            double? value=m.Count ? 1 : null;
            string display=m.Count ? "1" : "Set scale";
            if(!m.Count && scale!=null)
            {
                double length=0,cross=0;
                var c=m.Coords;
                for(int i=0;i<c.Length;i+=2)
                {
                    int j=(i+2)%c.Length;
                    if(j!=0) length+=Math.Sqrt(Math.Pow((c[j]-c[i])*scale.X,2)+Math.Pow((c[j+1]-c[i+1])*scale.Y,2));
                    cross+=c[i]*c[j+1]-c[i+1]*c[j];
                }
                value=m.Area ? Math.Abs(cross)*scale.X*scale.Y*Math.Pow(.0254/72,2)/2 : length*.0254/72;
                display=value.Value.ToString("F"+scale.Precision)+(m.Area ? " m²" : " m");
            }
            return new Entry(m,[m.Subject,(index+1).ToString(),m.Line ? "Polylength" : m.Area ? "Area" : "Count",display,
                m.Status ?? "—",string.IsNullOrEmpty(m.Method) ? "Manual" : m.Method,m.Label ?? "","BOQBuilder",
                m.Created?.ToString("yyyy-MM-dd HH:mm") ?? "",m.Color,m.Layer ?? ""],value,index);
        }
        string query=filter.Text?.Trim() ?? "";
        var entries=pages.OrderBy(p=>p.Key).SelectMany(p=>p.Value.Marks.Where(m=>kind.SelectedIndex switch {
                1=>m.Line,2=>m.Count,3=>Flagged(m),4=>m.Area,_=>true }).Select(m=>Describe(p.Key,m)))
            .Where(e=>query.Length==0 || e.Cells.Any(v=>v.Contains(query,StringComparison.OrdinalIgnoreCase))).ToArray();
        count.Text=$"{entries.Length} of {pages.Values.Sum(p=>p.Marks.Length)} · All pages";
        var comparer=Comparer<Entry>.Create((a,b)=>{
            int result=sortColumn==1 ? a.PageIndex.CompareTo(b.PageIndex) : sortColumn==3 ? Nullable.Compare(a.Measurement,b.Measurement)
                : StringComparer.OrdinalIgnoreCase.Compare(a.Cells[sortColumn],b.Cells[sortColumn]);
            return descending ? -result : result;
        });
        var sorted=entries.OrderBy(e=>e,comparer);
        fold.IsVisible=grouped.IsChecked==true;
        if (!fold.IsVisible) { rows.ItemsSource=sorted.ToArray(); return; }
        var groups=sorted.GroupBy(e=>string.IsNullOrWhiteSpace(e.Cells[sortColumn]) ? "—" : e.Cells[sortColumn],StringComparer.OrdinalIgnoreCase).ToArray();
        visibleGroups=groups.Select(g=>g.Key).ToArray();
        fold.Content=visibleGroups.Any(s=>!collapsed.Contains(s)) ? "Collapse all" : "Expand all";
        var items=new List<Entry>();
        foreach(var group in groups)
        {
            string Sum(bool area)
            {
                var matches=group.Where(e=>area ? e.Mark!.Area : e.Mark!.Line).ToArray();
                return matches.Any(e=>e.Measurement==null) ? "Scale missing" :
                    matches.Sum(e=>e.Measurement.GetValueOrDefault()).ToString("0.####")+(area ? " m²" : " m");
            }
            items.Add(new Entry(null,[group.Key,"",group.Count().ToString(),Sum(false),
                group.Count(e=>e.Mark!.Count)+" counts",Sum(true),"","","","",""]));
            if(!collapsed.Contains(group.Key)) items.AddRange(group);
        }
        rows.ItemsSource=items;
    }
}
