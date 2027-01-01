using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Diagnostics;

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
        ocr.IsEnabled=full.IsEnabled=doc.Ocr;
        ocr.IsChecked=doc.Ocr;
        provider.Text=doc.Ocr ? "OCR · Idle" : "OCR · Not installed";
        for (int i=0;i<doc.Count;i++)
        {
            int n=i;
            var item=Btn("",()=>Run(()=>Go(n)));
            item.Height=144;
            item.Width=176;
            var image=new Image {Width=156,Height=110,Stretch=Stretch.Uniform};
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
        review=0;
        number.Text=(n+1).ToString();
        layer.ItemsSource=info.Layers;
        layer.SelectedItem=info.Layers.FirstOrDefault(s=>s.Contains("DUCT SA")) ?? info.Layers.FirstOrDefault();
        ((Button)thumbs.Children[n]).Background=Brush.Parse("#5545a6ec");
        thumbScroll.Offset=new Vector(0,Math.Max(0,144*n-30));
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

    void QueueThumbs()
    {
        if(closing || doc==null || loadingThumbs || !sidebar.IsVisible || sidebar.SelectedIndex!=0) return;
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
            while(!busy && sidebar.IsVisible && sidebar.SelectedIndex==0 && generation==id)
            {
                int start=Math.Max(0,(int)(thumbScroll.Offset.Y/144)-1);
                int end=Math.Min(doc.Count,start+4+(int)(thumbScroll.Bounds.Height/144));
                foreach(var n in cache.Keys.Where(n=>n<start-6 || n>=end+6).ToArray())
                {
                    Thumbnail(n).Source=null;
                    cache[n].Dispose();
                    cache.Remove(n);
                }
                int next=start;
                while(next<end && cache.ContainsKey(next)) next++;
                if (next>=end) break;
                var image=await engine.Image(new {op="thumb",page=next});
                if(id!=generation) { image.Dispose(); break; }
                Thumbnail(next).Source=cache[next]=image;
            }
        }
        catch(Exception e) { Tell(e.Message); }
        finally { loadingThumbs=false; if(id!=generation) QueueThumbs(); }
    }

    readonly CheckBox searchMarks=Check("Include markups in Find all");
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
            if(include && pages.TryGetValue(n,out var state))
                matches.AddRange(state.Marks.Where(m=>$"{m.Subject} {m.Label}".Contains(text,StringComparison.OrdinalIgnoreCase))
                    .Select(m=>new Found(n,m.Coords,m.Subject)));
        }
        results.ItemsSource=matches;
        searchInfo.Text=$"{matches.Count} results"+(engine.Cancel ? " · Cancelled" : "");
    }

    async Task Find()
    {
        if (sheet==null || string.IsNullOrWhiteSpace(find.Text)) return;
        string text=find.Text.Trim();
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
        if(sheet==null) return;
        bool all=AllPages;
        var selected=Targets().Where(n=>pages.TryGetValue(n,out var p) && p.Marks.Length>0).ToArray();
        if(selected.Length==0) { Tell("Add marks before exporting."); return; }
        foreach(int n in selected)
            if(Page(n).Effective==null && Page(n).Marks.Any(m=>!m.Count))
                throw new ArgumentException($"Set the scale on page {n+1} before exporting.");
        var target=await StorageProvider.SaveFilePickerAsync(new(){Title=all ? "Name the per-page PDF and CSV files" : "Export current sheet and CSV",
            DefaultExtension="pdf",FileTypeChoices=[Pdf],SuggestedFileName=$"{Path.GetFileNameWithoutExtension(file)}-takeoff.pdf"});
        if(target?.TryGetLocalPath() is not string path) return;
        string Output(int n)=>all ? Path.Combine(Path.GetDirectoryName(path)!,$"{Path.GetFileNameWithoutExtension(path)}-p{n+1}.pdf") : Path.ChangeExtension(path,".pdf");
        string summary=Path.Combine(Path.GetDirectoryName(path)!,Path.GetFileNameWithoutExtension(path)+"-BOQ.csv");
        if(File.Exists(summary)) throw new IOException("Choose a new name for the BOQ summary.");
        foreach(int n in selected)
            if(File.Exists(Output(n)) || File.Exists(Path.ChangeExtension(Output(n),".csv")))
                throw new IOException($"Choose a new name. Output exists for page {n+1}.");
        foreach(int n in selected)
        {
            var scale=Page(n).Effective;
            await engine.Ask<string>(new {op="export",page=n,target=Output(n),marks=Page(n).Marks,
                scale=scale==null ? null : new[]{scale.X,scale.Y},precision=scale?.Precision ?? 2});
            Page(n).Dirty=false;
        }
        await engine.Ask<bool>(new {op="boq",target=summary,compare=all,pages=selected.Select(n=>{
            var scale=Page(n).Effective;
            return new {marks=Page(n).Marks,scale=scale==null ? null : new[]{scale.X,scale.Y}};
        }).ToArray()});
        Tell($"Saved {selected.Length} PDF and CSV pairs · {summary}");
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

    async Task Batch(Func<int,Task<int>> operation,Action<int,int,int>? onPage=null)
    {
        var targets=Targets().ToArray();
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
                }
            }
            Tell($"{(engine.Cancel ? "Cancelled · " : "")}{done}/{targets.Length} pages · {added} results  "+string.Join("  ",errors.Take(3)));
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
        bool traceAll=allSystems.IsChecked==true && mode=="auto";
        string name=traceAll && string.IsNullOrWhiteSpace(subject.Text) ? "Duct" : Subject();
        var selected=layer.SelectedItem as string;
        bool use=ocr.IsChecked==true, scanAll=full.IsChecked==true;
        if(mode=="labels") labels.IsChecked=true;
        if(mode is "labels" or "auto" || use) BeginGpuOperation();
        async Task<int> ProcessPage(int n)
        {
            var result=await engine.Ask<Trace>(new {op="trace",page=n,mode,allSystems=traceAll,subject=name,layer=selected,ocr=use,full=scanAll});
            if(engine.Cancel) return 0;
            if(result.Labels!=null) Page(n).Labels=result.Labels;
            return mode=="labels" ? Page(n).Labels.Length : Add(n,result.Marks,mode is "lines" or "pair" ? selected : null);
        }
        try
        {
            if(mode=="auto") await AutoTraceDialog(ProcessPage);
            else await Batch(ProcessPage);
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
        var (index,m)=list[review++%list.Length];
        if(index!=page)
        {
            int next=review;
            await Go(index);
            review=next;
        }
        view.Reveal(m.Coords);
        Tell($"{list.Length} flagged · {m.Subject} · {m.Status}");
        if (m.Status=="connection" || m.Code is not ("DR" or "CHWS/R")) return;
        var diameter=Field("",100);
        if(!await Confirm($"{m.Subject} · {m.Status} — diameter in mm","Set size",diameter)) return;
        if(!int.TryParse(diameter.Text,out int size) || size is <10 or >999)
            throw new ArgumentException("Enter a diameter from 10 to 999 mm.");
        var replacement=m with {Subject=$"{m.Code} {size}",Method="manual",Status=null,Color="#536578"};
        State.Replace(State.Marks.Select(x=>x==m ? replacement : x).ToArray());
        review--;
        Update();
    }
}
