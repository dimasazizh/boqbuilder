using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace BOQBuilder;

sealed partial class Studio
{
    void SetOcrAvailability(bool installed)
    {
        ocr.IsEnabled=full.IsEnabled=installed;
        ocr.IsChecked=installed;
        if(!installed) full.IsChecked=false;
        if(doc!=null) doc=doc with {Ocr=installed};
        provider.Text=installed ? "OCR · Idle" : OcrPackage.Current!=null
            ? "OCR · Options → Features" : "OCR · Not installed";
    }

    async Task ShowOptions()
    {
        var body=new StackPanel {Width=470,Spacing=10};
        var themes=new ComboBox {ItemsSource=themeChoice.ItemsSource,SelectedIndex=themeChoice.SelectedIndex,Width=180};
        themes.SelectionChanged+=(_,_)=>themeChoice.SelectedIndex=themes.SelectedIndex;
        var tabs=new TabControl {TabStripPlacement=Dock.Left,MinHeight=370,MinWidth=685};
        var window=Dialog("Options",tabs);
        void Option(string name,string path,Control content)
        {
            var icon=new Avalonia.Controls.Shapes.Path {Data=Geometry.Parse(path),Stretch=Stretch.Uniform,
                StrokeThickness=1.5,Width=17,Height=17};
            var title=Text(name);
            title.FontSize=14;
            icon[!Avalonia.Controls.Shapes.Shape.StrokeProperty]=title[!TextBlock.ForegroundProperty];
            var label=new StackPanel {Orientation=Orientation.Horizontal,Spacing=10,Width=141,Children={icon,title}};
            tabs.Items.Add(new TabItem {Header=label,FontSize=14,Height=39,Padding=new Avalonia.Thickness(8,4),
                Content=new Border {BorderBrush=Brushes.Gray,BorderThickness=new Avalonia.Thickness(1,0,0,0),
                    Padding=new Avalonia.Thickness(16,4,0,4),MinHeight=355,Child=content}});
        }
        Option("Features","M2 2H9V9H2Z M13 2H20V9H13Z M2 13H9V20H2Z M13 13H20V20H13Z",body);
        Option("Themes","M11 1A10 10 0 1 0 21 11A10 10 0 0 1 11 1Z",new StackPanel {Spacing=12,Children={Text("Application theme"),themes}});
        Option("System folders","M1 4H9L12 7H21V19H1Z M1 10H21",FolderOptions(window));
        tabs.SelectedIndex=0;
        TextBlock Line(string value,bool bold=false)
        {
            var line=Text(value);
            line.TextWrapping=TextWrapping.Wrap;
            if(bold) line.FontWeight=FontWeight.SemiBold;
            body.Children.Add(line);
            return line;
        }
        Line("Core and Computer Vision   ·   Included",true);
        Line("PDF tools, measurements, symbol search, model training and AUTO TRACE work offline.");
        var entire=Check("Use all pages for search, OCR, review and drawing tools");
        entire.IsChecked=AllPages;
        entire.IsCheckedChanged+=(_,_)=>{
            AllPages=entire.IsChecked==true;
            SetScale(null);
            search=null;
            searchInfo.Text="";
            results.ItemsSource=null;
        };
        body.Children.Add(entire);
        if(OcrPackage.Current is not { } package)
        {
            Line(await engine.Ask<bool>(new {op="ocr_status"}) ? "OCR   ·   Installed" : "OCR   ·   Unavailable in this build",true);
            body.Children.Add(Btn("Close",window.Close));
            await window.ShowDialog(this);
            return;
        }
        var title=Line("",true);
        Line("Text recognition includes both PP-OCRv4 models, ONNX Runtime, DirectML and Windows ML bindings.");
        Line($"{package.Bytes/1e6:F1} MB download   ·   {package.InstalledBytes/1e6:F1} MB installed");
        var status=Line("");
        var bar=new ProgressBar {Height=10,Minimum=0,Maximum=100,IsVisible=false};
        body.Children.Add(bar);
        CancellationTokenSource? active=null;
        var install=Btn("");
        var offline=Btn("Install from ZIP…");
        var remove=Btn("Uninstall OCR");
        var stop=Btn("Cancel",()=>active?.Cancel());
        var close=Btn("Close",window.Close);
        install.Click+=(_,_)=>Change(false,false);
        offline.Click+=(_,_)=>Change(true,false);
        remove.Click+=(_,_)=>Change(false,true);
        body.Children.Add(Row(install,offline,remove,stop,close));

        void Refresh()
        {
            bool installed=package.Installed;
            title.Text=installed ? "OCR   ·   Installed" : "OCR   ·   Optional";
            install.Content=package.CanResume ? "Resume download" : installed ? "Repair OCR" : "Download OCR";
            install.IsEnabled=offline.IsEnabled=remove.IsEnabled=close.IsEnabled=active==null;
            remove.IsVisible=installed;
            stop.IsVisible=bar.IsVisible=active!=null;
        }
        async void Change(bool local,bool uninstall)
        {
            if(active!=null) return;
            using var cancellation=new CancellationTokenSource();
            active=cancellation;
            tabs.Items.OfType<TabItem>().Last().IsEnabled=false;
            bar.Value=0;
            Refresh();
            try
            {
                if(uninstall)
                {
                    var question=new StackPanel {Spacing=10};
                    var confirm=Dialog("Uninstall OCR",question);
                    question.Children.Add(Text("Remove OCR models and dependencies? Drawings and training data will stay."));
                    question.Children.Add(Row(Btn("Keep OCR",()=>confirm.Close(false)),RedButton("Uninstall",()=>confirm.Close(true))));
                    if(!await confirm.ShowDialog<bool>(window)) return;
                    stop.IsVisible=false;
                    await Task.Run(package.Remove);
                    SetOcrAvailability(false);
                    status.Text="OCR uninstalled.";
                    return;
                }
                string? file=null;
                if(local)
                {
                    var files=await window.StorageProvider.OpenFilePickerAsync(new(){
                        Title="Choose the matching BOQBuilder OCR package",
                        FileTypeFilter=[new FilePickerFileType("OCR package"){Patterns=["*.zip"]}]});
                    file=files.FirstOrDefault()?.TryGetLocalPath();
                    if(file==null) return;
                }
                status.Text=local ? "Opening package…" : "Connecting to "+new Uri(package.Url).Host+"…";
                var progress=new Progress<(string message,double value)>(update=>{
                    if(active!=cancellation) return;
                    status.Text=update.message;
                    bar.Value=update.value;
                });
                await Task.Run(()=>package.Install(file,progress,cancellation.Token));
                SetOcrAvailability(true);
                status.Text="OCR installed and verified. You can use Detect text now.";
            }
            catch(OperationCanceledException) when(cancellation.IsCancellationRequested)
            {
                status.Text=package.CanResume ? "Download paused. Resume when ready." : "Installation cancelled.";
            }
            catch(Exception error)
            {
                status.Text=error.Message;
            }
            finally
            {
                active=null;
                tabs.Items.OfType<TabItem>().Last().IsEnabled=true;
                Refresh();
            }
        }
        window.Closing+=(_,e)=>{
            if(active==null) return;
            e.Cancel=true;
            active.Cancel();
        };
        Refresh();
        await window.ShowDialog(this);
    }
}
