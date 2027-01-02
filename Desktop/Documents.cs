using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Diagnostics;
using Avalonia.Input;
using Avalonia.Styling;

namespace BOQBuilder;

sealed partial class Studio
{
    static readonly FilePickerFileType Pdf = new("PDF drawing") { Patterns=["*.pdf"], AppleUniformTypeIdentifiers=["com.adobe.pdf"] };

    async Task Open()
    {
        if (pages.Values.Any(p=>p.Dirty) && !await Confirm("Opening another file discards unsaved marks on all pages.","Continue")) return;
        var files=await StorageProvider.OpenFilePickerAsync(new(){Title="Open PDF",FileTypeFilter=[Pdf]});
        if (files.Count==0 || files[0].TryGetLocalPath() is not string path) return;
        Tell("Opening drawing…");
        doc=await engine.Ask<Document>(new {op="open",path});
        generation++;
        view.Reset();
        sheet=null;
        RefreshList();
        pages.Clear();
        results.ItemsSource=null;
        searchInfo.Text="";
        collapsed.Clear();
        ClearThumbs();
        file=path;
        Title=$"{Path.GetFileName(file)}  —  BOQBuilder";
        welcomePanel.IsVisible=false;
        total.Text=$"/ {doc.Count}";
        SetOcrAvailability(doc.Ocr);
        legacyAvailable=doc.Legacy;
        RefreshModels();
        for (int i=0;i<doc.Count;i++)
        {
            int n=i;
            var item=Btn("",()=>Run(()=>Go(n)));
            item.Height=ThumbHeight;
            item.Width=156*thumbFactor+20;
            var image=new Image {Width=156*thumbFactor,Height=110*thumbFactor,Stretch=Stretch.Uniform};
            var label=Text((i+1).ToString());
            label.HorizontalAlignment=HorizontalAlignment.Center;
            item.Content=new StackPanel {Children={image,label}};
            thumbs.Children.Add(item);
        }
        foreach(var b in doc.Bookmarks)
        {
            var item=Btn(b.Title,()=>Run(()=>Go(b.Page)));
            item.Margin=new Thickness(Math.Min(65,10*Math.Max(0,b.Level-1)),2,0,2);
            item.HorizontalContentAlignment=HorizontalAlignment.Left;
            item.HorizontalAlignment=HorizontalAlignment.Stretch;
            ToolTip.SetTip(item,b.Title+" · "+(b.Page+1));
            bookmarks.Children.Add(item);
        }
        if(doc.Bookmarks.Length==0) bookmarks.Children.Add(Text("No PDF bookmarks"));
        await Go(0);
    }

    async Task Go(int n,bool keepSearch=false,bool fromList=false)
    {
        if (doc==null) return;
        if (n<0 || n>=doc.Count) { number.Text=(page+1).ToString(); Tell("Page outside the document."); return; }
        Tell("Reading sheet…");
        var info=await engine.Ask<Sheet>(new {op="sheet",page=n});
        if (sheet!=null) ((Button)thumbs.Children[page]).ClearValue(BackgroundProperty);
        if (!keepSearch) search=null;
        sheet=info;
        page=n;
        State.Automatic=info.Ratio>0 ? new Scale(info.Ratio,info.Ratio,2) : null;
        SetScale(null);
        number.Text=(n+1).ToString();
        layer.ItemsSource=info.Layers;
        layer.SelectedItem=info.Layers.FirstOrDefault(s=>s.Contains("DUCT SA")) ?? info.Layers.FirstOrDefault();
        ((Button)thumbs.Children[n]).Background=Brush.Parse("#5545a6ec");
        thumbScroll.Offset=new Vector(0,Math.Max(0,ThumbHeight*n-30));
        view.Load(n,info,State);
        Choose(Tool.Pan);
        Update(!fromList);
    }

    void Rotate(int amount)
    {
        if (sheet==null || busy) return;
        State.Angle=((State.Angle ?? sheet.Angle)+amount+360)%360;
        view.Load(page,sheet,State);
    }

    double thumbFactor=1;
    double ThumbHeight=>110*thumbFactor+34;
    Control ThumbnailPanel()
    {
        var slider=new Slider {Minimum=.5,Maximum=2.5,Value=1,Margin=new Thickness(8,2)};
        ToolTip.SetTip(slider,"Thumbnail size · Scroll over the sidebar to resize");
        DockPanel.SetDock(slider,Dock.Top);
        var panel=new DockPanel {Children={slider,thumbScroll}};
        thumbScroll.HorizontalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        slider.PropertyChanged+=(_,e)=>{
            if(e.Property!=Slider.ValueProperty || slider.Value==thumbFactor) return;
            double index=thumbScroll.Offset.Y/ThumbHeight;
            thumbFactor=slider.Value;
            generation++;
            for(int i=0;i<thumbs.Children.Count;i++)
            {
                var image=Thumbnail(i);
                image.Source=null;
                image.Width=156*thumbFactor;
                image.Height=110*thumbFactor;
                thumbs.Children[i].Height=ThumbHeight;
                thumbs.Children[i].Width=image.Width+20;
            }
            foreach(var image in cache.Values) image.Dispose();
            cache.Clear();
            Avalonia.Threading.Dispatcher.UIThread.Post(()=>{
                thumbScroll.Offset=new Vector(0,index*ThumbHeight);
                QueueThumbs();
            },Avalonia.Threading.DispatcherPriority.Loaded);
        };
        panel.AddHandler(InputElement.PointerWheelChangedEvent,(_,e)=>{
            if(e.Delta.Y==0 || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
            slider.Value=Math.Clamp(slider.Value+Math.Sign(e.Delta.Y)*.1,slider.Minimum,slider.Maximum);
            e.Handled=true;
        },Avalonia.Interactivity.RoutingStrategies.Tunnel);
        return panel;
    }

    void QueueThumbs()
    {
        if(closing || doc==null || loadingThumbs || !sideBody.IsVisible || sideIndex!=0) return;
        thumbTimer.Stop();
        thumbTimer.Start();
    }
    Image Thumbnail(int n) => (Image)((StackPanel)((Button)thumbs.Children[n]).Content!).Children[0];
    void ClearThumbs()
    {
        foreach(var b in cache.Values) b.Dispose();
        cache.Clear();
        thumbs.Children.Clear();
        bookmarks.Children.Clear();
    }
    async Task LoadThumbs()
    {
        if (doc==null || busy || loadingThumbs) return;
        loadingThumbs=true;
        int id=generation;
        try
        {
            while(!busy && sideBody.IsVisible && sideIndex==0 && generation==id)
            {
                int start=Math.Max(0,(int)(thumbScroll.Offset.Y/ThumbHeight)-1);
                int end=Math.Min(doc.Count,start+4+(int)(thumbScroll.Bounds.Height/ThumbHeight));
                foreach(var n in cache.Keys.Where(n=>n<start-6 || n>=end+6).ToArray())
                {
                    Thumbnail(n).Source=null;
                    cache[n].Dispose();
                    cache.Remove(n);
                }
                int next=start;
                while(next<end && cache.ContainsKey(next)) next++;
                if (next>=end) break;
                var image=await engine.Image(new {op="thumb",page=next,factor=thumbFactor});
                if(id!=generation) { image.Dispose(); break; }
                Thumbnail(next).Source=cache[next]=image;
            }
        }
        catch(Exception e) { Tell(e.Message); }
        finally { loadingThumbs=false; if(id!=generation) QueueThumbs(); }
    }

    readonly CheckBox searchMarks=Check("Include markups");
    readonly CheckBox searchLabels=Check("Include Labels"),searchLeaders=Check("Include Leaders");
    void ConfigureResults()
    {
        results.Styles.Add(new Style(s=>s.OfType<ListBoxItem>()){
            Setters={new Setter(ListBoxItem.MinHeightProperty,22d),
                new Setter(ListBoxItem.PaddingProperty,new Thickness(5,1)),
                new Setter(ListBoxItem.MarginProperty,new Thickness(0))}});
        foreach(var box in new[]{searchMarks,searchLabels,searchLeaders})
            box.IsCheckedChanged+=(_,_)=>{ search=null; results.ItemsSource=null; searchInfo.Text=""; };
    }
    readonly ListBox results=new(){MaxHeight=410};
    record Found(int Index,double[] Coords,string Title)
    {
        public override string ToString()=>$"Page {Index+1} · {Title}";
    }

    async Task FindAll()
    {
        if(sheet==null || string.IsNullOrWhiteSpace(find.Text)) return;
        string text=find.Text.Trim();
        bool include=searchMarks.IsChecked==true;
        var matches=new List<Found>();
        foreach(int n in Targets())
        {
            if(engine.Cancel) break;
            searchInfo.Text=$"Searching page {n+1}…";
            var result=await engine.Ask<Search>(new {op="find",page=n,text,all=false});
            matches.AddRange(result.Hits.Select((rect,i)=>new Found(n,rect,$"Match {i+1}")));
            if(!pages.TryGetValue(n,out var state)) continue;
            if(include)
                matches.AddRange(state.Marks.Where(m=>$"{m.Subject} {m.Label}".Contains(text,StringComparison.OrdinalIgnoreCase))
                    .Select(m=>new Found(n,m.Coords,m.Subject)));
            foreach(var label in state.Labels)
            {
                if(searchLabels.IsChecked==true && label.Text.Contains(text,StringComparison.OrdinalIgnoreCase))
                    matches.Add(new Found(n,[label.X-5,label.Y-5,label.X+5,label.Y+5],"Label · "+label.Text));
                if(searchLeaders.IsChecked==true && label.Leader.Length>=4 &&
                    $"{label.Text} {label.Source}".Contains(text,StringComparison.OrdinalIgnoreCase))
                    matches.Add(new Found(n,label.Leader,"Leader · "+label.Text));
            }
        }
        results.ItemsSource=matches;
        searchInfo.Text=$"{matches.Count} results"+(engine.Cancel ? " · Cancelled" : "");
    }

    async Task Find()
    {
        if (sheet==null || string.IsNullOrWhiteSpace(find.Text)) return;
        string text=find.Text.Trim();
        if(searchLabels.IsChecked==true || searchLeaders.IsChecked==true || searchMarks.IsChecked==true)
        {
            if(results.ItemsSource==null) await FindAll();
            if(results.Items.Count==0) return;
            int index=(results.SelectedIndex+1)%results.Items.Count;
            results.SelectedIndex=index;
            results.ScrollIntoView(index);
            if(results.SelectedItem is Found found)
            {
                if(page!=found.Index) await Go(found.Index,true);
                view.Reveal(found.Coords);
            }
            return;
        }
        if (search==null || text!=query || hit+1>=search.Hits.Length)
        {
            int start=!AllPages || search==null || text!=query ? page : (page+1)%doc!.Count;
            Tell("Searching PDF text…");
            var result=await engine.Ask<Search>(new {op="find",page=start,text,all=AllPages});
            if (result.Page<0) { view.Highlight=null; view.InvalidateVisual(); searchInfo.Text="No matches"; Tell("No matching PDF text."); return; }
            if (result.Page!=page) await Go(result.Page,true);
            search=result; query=text; hit=0;
        }
        else hit++;
        view.Reveal(search.Hits[hit]);
        searchInfo.Text=$"Page {page+1} · {hit+1} / {search.Hits.Length}";
        Tell($"Match {hit+1} of {search.Hits.Length} on page {page+1}");
    }

    async Task Print()
    {
        if (sheet==null || !await Confirm("Print the entire original PDF to the default printer? Export first to print new marks.","Print")) return;
        if (OperatingSystem.IsMacOS())
        {
            var info=new ProcessStartInfo("/usr/bin/lp") {ArgumentList={file},UseShellExecute=false,RedirectStandardError=true};
            using var p=Process.Start(info)!;
            var error=await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            if (p.ExitCode!=0) throw new IOException(error);
        }
        else
        {
            var info=new ProcessStartInfo(file){UseShellExecute=true,Verb="print"};
            if(!info.Verbs.Any(v=>v.Equals("print",StringComparison.OrdinalIgnoreCase)))
            {
                if(await Confirm("Your PDF reader has no Windows Print action. Open the original there and use Ctrl+P?","Open reader"))
                    Process.Start(new ProcessStartInfo(file){UseShellExecute=true})?.Dispose();
                return;
            }
            Process.Start(info)?.Dispose();
        }
        Tell("Print request sent.");
    }

    async Task Export()
    {
        if(sheet==null || doc==null) return;
        var pdf=Check("PDF");
        var csv=Check("CSV");
        var combined=Check("Keep all pages together in one file per format");
        var summary=Check("Include BOQ summary CSV");
        pdf.IsChecked=csv.IsChecked=combined.IsChecked=summary.IsChecked=true;
        combined.IsVisible=doc.Count>1;
        var range=new ComboBox {ItemsSource=new[]{"Entire document","Current page"},SelectedIndex=0,Width=200,IsVisible=doc.Count>1};
        var body=new StackPanel {Width=390,Spacing=10,Children={Row(pdf,csv),range,combined,summary}};
        var dialog=Dialog("Export",body);
        var save=Btn("Export",()=>dialog.Close(true));
        save.Background=Brush.Parse("#087644");
        save.Foreground=Brushes.White;
        body.Children.Add(Row(Btn("Cancel",()=>dialog.Close(false)),save));
        void RefreshExport()
        {
            save.IsEnabled=pdf.IsChecked==true || csv.IsChecked==true;
            summary.IsEnabled=csv.IsChecked==true;
            combined.IsEnabled=range.SelectedIndex==0;
        }
        pdf.IsCheckedChanged+=(_,_)=>RefreshExport();
        csv.IsCheckedChanged+=(_,_)=>RefreshExport();
        range.SelectionChanged+=(_,_)=>RefreshExport();
        if(!await dialog.ShowDialog<bool>(this)) return;

        bool all=range.SelectedIndex==0, split=all && combined.IsChecked!=true;
        bool writePdf=pdf.IsChecked==true,writeCsv=csv.IsChecked==true;
        int[] selected=all ? Enumerable.Range(0,doc.Count).ToArray() : [page];
        if(!selected.Any(n=>pages.TryGetValue(n,out var p) && p.Marks.Length>0))
        { Tell("Add marks before exporting."); return; }
        var data=selected.Select(n=>{
            var state=pages.GetValueOrDefault(n);
            var scale=state?.Effective;
            Mark[] marks=state?.Marks ?? [];
            if(scale==null && marks.Any(m=>!m.Count))
                throw new ArgumentException($"Set the scale on page {n+1} before exporting.");
            return new {page=n,marks,scale=scale==null ? null : new[]{scale.X,scale.Y},precision=scale?.Precision ?? 2};
        }).ToArray();
        var csvType=new FilePickerFileType("CSV"){Patterns=["*.csv"]};
        string ext=writePdf ? "pdf" : "csv";
        var target=await StorageProvider.SaveFilePickerAsync(new(){Title=split ? "Choose a base name for numbered files" : "Export takeoff",
            DefaultExtension=ext,FileTypeChoices=[writePdf ? Pdf : csvType],SuggestedFileName=$"{Path.GetFileNameWithoutExtension(file)}-takeoff.{ext}"});
        if(target?.TryGetLocalPath() is not string path) return;
        string stem=Path.Combine(Path.GetDirectoryName(path)!,Path.GetFileNameWithoutExtension(path));
        string? report=writeCsv && summary.IsChecked==true ? stem+"-BOQ.csv" : null;
        var jobs=data.Chunk(split ? 1 : data.Length).Select(batch=>{
            string output=split ? $"{stem}-p{batch[0].page+1}" : stem;
            return new {op="export",pages=batch,whole=all && !split,
                pdfPath=writePdf ? output+".pdf" : null,csvPath=writeCsv ? output+".csv" : null};
        }).ToArray();
        foreach(string? output in jobs.SelectMany(j=>new[]{j.pdfPath,j.csvPath}).Append(report))
            if(File.Exists(output)) throw new IOException($"Choose a new name. Already exists: {output}");
        foreach(var job in jobs)
        {
            if(engine.Cancel) { Tell("Export stopped. Completed files were kept."); return; }
            await engine.Ask<bool>(job);
        }
        if(engine.Cancel) { Tell("Export stopped. Completed files were kept."); return; }
        if(report!=null) await engine.Ask<bool>(new {op="boq",target=report,compare=all,pages=data});
        if(writePdf) foreach(int n in selected) if(pages.TryGetValue(n,out var state)) state.Dirty=false;
        Tell($"Exported {selected.Length} page(s) · {stem}");
    }

    string Subject()
    {
        var name=subject.Text?.Trim();
        if (string.IsNullOrEmpty(name) || "=+-@".Contains(name[0])) throw new ArgumentException("Enter a valid subject.");
        return name;
    }
    IEnumerable<int> Targets()=>AllPages ? Enumerable.Range(0,doc!.Count) : new[]{page};

    int Add(int n,IEnumerable<Mark> marks,string? sourceLayer=null)
    {
        var state=Page(n);
        static string Key(Mark m)=>m.Subject+"|"+m.Line+"|"+string.Join(";",m.Coords);
        var keys=state.Marks.Select(Key).ToHashSet();
        var batch=marks.Where(m=>keys.Add(Key(m))).Select(m=>m with {
            Created=DateTimeOffset.Now,Layer=sourceLayer ?? m.Layer,Label=m.Label ?? (string.IsNullOrWhiteSpace(markLabel.Text) ? null : markLabel.Text.Trim())}).ToArray();
        if(batch.Length!=0) state.Replace([..state.Marks,..batch]);
        return batch.Length;
    }

    async Task Batch(Func<int,Task<int>> operation,Action<int,int,int>? onPage=null,Action<string>? log=null,bool? entire=null)
    {
        int[] targets=(entire ?? AllPages) ? Enumerable.Range(0,doc!.Count).ToArray() : [page];
        int added=0,done=0;
        var errors=new List<string>();
        try
        {
            for(int index=0;index<targets.Length;index++)
            {
                if(engine.Cancel) break;
                int n=targets[index];
                onPage?.Invoke(n,index,targets.Length);
                Tell($"Processing page {n+1} …");
                try
                {
                    if(n!=page && Page(n).Automatic==null)
                    {
                        double ratio=await engine.Ask<double>(new {op="ratio",page=n});
                        if(ratio>0) Page(n).Automatic=new Scale(ratio,ratio,2);
                    }
                    if(engine.Cancel) break;
                    added+=await operation(n);
                    if(engine.Cancel) break;
                    done++;
                }
                catch(InvalidOperationException) when(engine.Cancel) { break; }
                catch(InvalidOperationException ex) when(targets.Length>1)
                {
                    errors.Add($"Page {n+1} · {ex.Message}");
                    log?.Invoke(errors[^1]);
                }
            }
            Tell($"{(engine.Cancel ? "Cancelled · " : "")}{done}/{targets.Length} pages · {added} results  "+string.Join("  ",errors.Take(3)));
            log?.Invoke(notice.Text ?? "");
        }
        finally { Update(); }
    }

    async Task Draw(Tool tool,double[] c)
    {
        if (tool==Tool.Calibrate)
        {
            Choose(Tool.Pan);
            SetScale(Math.Sqrt(Math.Pow(c[2]-c[0],2)+Math.Pow(c[3]-c[1],2))*.0254/72);
            return;
        }
        string name=Subject();
        if(tool==Tool.Symbols)
        {
            if(!int.TryParse(score.Text,out int value) || value is <50 or >100)
                throw new ArgumentException("Match must be between 50 and 100%.");
            await engine.Ask<bool>(new {op="template",page,box=c});
            await Batch(async n=>Add(n,await engine.Ask<Mark[]>(new {op="symbols",page=n,subject=name,threshold=value/100.0})));
        }
        else
        {
            Add(page,[new Mark(name,tool==Tool.Line,c,Color:tool==Tool.Line ? "#536578" : tool==Tool.Area ? "#0073bf" : "#ff451e")]);
            Update();
        }
    }
    void Undo() => Traverse(false);
    void Redo() => Traverse(true);
    void Traverse(bool redo)
    {
        if(busy || sheet==null) return;
        var source=redo ? State.Future : State.History;
        if (!source.TryPop(out var marks)) return;
        (redo ? State.History : State.Future).Push(State.Marks);
        State.Marks=marks;
        State.Dirty=true;
        view.Highlight=null;
        Update();
    }
    async Task TracePage(string mode)
    {
        if(sheet==null) return;
        if(mode=="auto") { await AutoTraceDialog(); return; }
        string name=Subject();
        var selected=layer.SelectedItem as string;
        bool use=ocr.IsChecked==true, scanAll=full.IsChecked==true;
        if(mode=="labels") labels.IsChecked=true;
        if(mode=="labels" || use) BeginGpuOperation();
        async Task<int> ProcessPage(int n)
        {
            var result=await engine.Ask<Trace>(new {op="trace",page=n,mode,subject=name,layer=selected,ocr=use,full=scanAll});
            if(engine.Cancel) return 0;
            if(result.Labels!=null) Page(n).Labels=result.Labels;
            return mode=="labels" ? Page(n).Labels.Length : Add(n,result.Marks,mode is "lines" or "pair" ? selected : null);
        }
        try
        {
            await Batch(ProcessPage);
        }
        catch { provider.Text=engine.Cancel ? "Cancelled" : "Trace failed"; throw; }
    }

    static bool Flagged(Mark m)=>m.Status is "unresolved" or "conflict" or "connection";
    async Task Review()
    {
        if (sheet==null) return;
        var list=pages.Where(p=>AllPages || p.Key==page).OrderBy(p=>p.Key)
            .SelectMany(p=>p.Value.Marks.Where(Flagged).Select(m=>(p.Key,Mark:m))).ToArray();
        if (list.Length==0) { Tell("No flagged routes."); return; }
        var pending=list.ToList();
        int index=0;
        var heading=Text("");
        var details=Text("");
        var diameter=Field("",100);
        var apply=Btn("Set size");
        var sizing=Row(Text("Diameter (mm)"),diameter,apply);
        var back=Btn("Previous");
        var next=Btn("Next");
        var body=new StackPanel {Width=350,Spacing=10,Children={heading,details,sizing}};
        var window=Dialog("Review unresolved",body);
        var close=Btn("Close",window.Close);
        body.Children.Add(Row(back,next,close));
        async Task ShowItem()
        {
            if(pending.Count==0) { window.Close(); Tell("All items reviewed."); return; }
            body.IsEnabled=false;
            try
            {
                index=(index+pending.Count)%pending.Count;
                var (number,m)=pending[index];
                if(number!=page) await Go(number);
                view.Reveal(m.Coords);
                heading.Text=$"Item {index+1} of {pending.Count} · Page {number+1}";
                details.Text=$"{m.Subject} · {m.Status}";
                details.TextWrapping=TextWrapping.Wrap;
                sizing.IsVisible=m.Status!="connection" && m.Code is "DR" or "CHWS/R";
                diameter.Text="";
                next.IsEnabled=back.IsEnabled=pending.Count>1;
            }
            finally { body.IsEnabled=true; }
        }
        async void Navigate(int direction)
        {
            index+=direction;
            try { await ShowItem(); }
            catch(Exception error) { details.Text=error.Message; sizing.IsVisible=false; }
        }
        back.Click+=(_,_)=>Navigate(-1);
        next.Click+=(_,_)=>Navigate(1);
        apply.Click+=(_,_)=>{
            if(!int.TryParse(diameter.Text,out int size) || size is <10 or >999)
            { details.Text="Enter a diameter from 10 to 999 mm."; return; }
            var m=pending[index].Mark;
            var replacement=m with {Subject=$"{m.Code} {size}",Method="manual",Status=null,Color="#536578"};
            State.Replace(State.Marks.Select(x=>x==m ? replacement : x).ToArray());
            pending.RemoveAt(index);
            Update();
            Navigate(0);
        };
        await ShowItem();
        await window.ShowDialog(this);
    }
}
