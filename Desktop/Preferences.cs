using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace BOQBuilder;

sealed partial class Studio
{
    sealed record Preferences(string[] Order,string[] Hidden,Dictionary<string,double> Widths,
        string Sort,bool Descending,bool Grouped,double SideWidth,double ListHeight,
        bool Sidebar,bool Markups,int Tab,string Theme);

    static readonly string settingsFile=Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"BOQBuilder","view.json");
    readonly ComboBox themeChoice=new(){ItemsSource=new[]{"System","Light","Dark"},Width=115,SelectedIndex=0};

    Preferences? ReadPreferences()
    {
        try
        {
            if(!File.Exists(settingsFile)) return null;
            var p=JsonSerializer.Deserialize<Preferences>(File.ReadAllText(settingsFile));
            if(p is not {Order:not null,Hidden:not null,Widths:not null}) return null;
            foreach(string name in p.Order.Concat(columns))
            {
                int id=Array.IndexOf(columns,name);
                if(id<0 || order.Contains(id)) continue;
                order.Add(id);
                if(p.Hidden.Contains(name)) hidden.Add(id);
                if(p.Widths.TryGetValue(name,out double w)) widths[id]=Math.Clamp(w,58,1600);
            }
            if(hidden.Count==columns.Length) hidden.Clear();
            sortColumn=Array.IndexOf(columns,p.Sort);
            if(sortColumn<0 || hidden.Contains(sortColumn)) sortColumn=order.First(i=>!hidden.Contains(i));
            descending=p.Descending;
            grouped.IsChecked=p.Grouped;
            themeChoice.SelectedIndex=p.Theme switch {"Light"=>1,"Dark"=>2,_=>0};
            return p;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    void RestorePanels(Preferences p)
    {
        workspace.ColumnDefinitions[0].Width=new GridLength(Math.Clamp(p.SideWidth,275,5000));
        workspace.RowDefinitions[2].Height=new GridLength(Math.Clamp(p.ListHeight,112,5000));
        sidebar.SelectedIndex=Math.Clamp(p.Tab,0,sidebar.Items.Count-1);
        if(!p.Sidebar) ToggleSide();
        if(!p.Markups) ToggleList();
    }

    void SavePreferences()
    {
        var p=new Preferences(order.Select(i=>columns[i]).ToArray(),hidden.Select(i=>columns[i]).ToArray(),
            order.ToDictionary(i=>columns[i],i=>widths[i]),columns[sortColumn],descending,grouped.IsChecked==true,
            sidebar.IsVisible ? workspace.ColumnDefinitions[0].Width.Value : sideWidth.Value,
            panel.IsVisible ? workspace.RowDefinitions[2].Height.Value : listHeight.Value,
            sidebar.IsVisible,panel.IsVisible,sidebar.SelectedIndex,themeChoice.SelectedItem as string ?? "System");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
            string temp=settingsFile+"."+Environment.ProcessId+".tmp";
            File.WriteAllText(temp,JsonSerializer.Serialize(p));
            File.Move(temp,settingsFile,true);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
        }
    }

    void SelectTheme()
    {
        Application.Current!.RequestedThemeVariant=themeChoice.SelectedIndex switch
        {
            1=>ThemeVariant.Light,2=>ThemeVariant.Dark,_=>ThemeVariant.Default
        };
    }

    // On Windows use a single Avalonia surface for the caption and its buttons.
    // macOS retains its native traffic lights and follows the window theme.
    static Control Frame(Window window,Control body)
    {
        if(!OperatingSystem.IsWindows()) return body;
        window.SystemDecorations=SystemDecorations.BorderOnly;
        var bar=new DockPanel {Height=26};
        var caption=Text("");
        caption.Margin=new Thickness(12,0);
        caption.TextTrimming=TextTrimming.CharacterEllipsis;
        caption[!TextBlock.TextProperty]=window[!Window.TitleProperty];
        var drag=new Border {Background=Brushes.Transparent,Child=caption};
        void Maximize()=>window.WindowState=window.WindowState==WindowState.Maximized
            ? WindowState.Normal : WindowState.Maximized;
        drag.PointerPressed+=(_,e)=>{
            if(!e.GetCurrentPoint(drag).Properties.IsLeftButtonPressed) return;
            if(window.CanResize && e.ClickCount==2) Maximize();
            else window.BeginMoveDrag(e);
        };
        Button ActionButton(string glyph,string name,Action action)
        {
            var b=Btn(glyph,action);
            b.Width=35;
            b.Height=26;
            b.Padding=new Thickness(0);
            b.CornerRadius=new CornerRadius(0);
            b.FontSize=12;
            ToolTip.SetTip(b,name);
            Avalonia.Automation.AutomationProperties.SetName(b,name);
            DockPanel.SetDock(b,Dock.Right);
            bar.Children.Add(b);
            return b;
        }
        ActionButton("×","Close",()=>window.Close());
        if(window.CanResize)
        {
            var maximize=ActionButton("□","Maximize or restore",Maximize);
            void Icon()=>maximize.Content=window.WindowState==WindowState.Maximized ? "❐" : "□";
            window.PropertyChanged+=(_,e)=>{ if(e.Property==Window.WindowStateProperty) Icon(); };
            Icon();
            ActionButton("−","Minimize",()=>window.WindowState=WindowState.Minimized);
        }
        bar.Children.Add(drag);
        void Paint()
        {
            bool night=window.ActualThemeVariant==ThemeVariant.Dark;
            bar.Background=Brush.Parse(night ? "#242528" : "#ffffff");
            caption.Foreground=night ? Brushes.WhiteSmoke : Brush.Parse("#233448");
            foreach(var b in bar.Children.OfType<Button>())
            {
                b.Foreground=caption.Foreground;
                b.Background=Brushes.Transparent;
            }
        }
        window.ActualThemeVariantChanged+=(_,_)=>Paint();
        Paint();
        DockPanel.SetDock(bar,Dock.Top);
        return new DockPanel {Children={bar,body}};
    }
}
