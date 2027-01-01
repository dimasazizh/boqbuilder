using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace BOQBuilder;

sealed partial class Studio
{
    string? trainingFolder;

    record SymbolPreview(string Name,byte[] Image);
    record ModelLibrary(string Summary,string[] Subjects,string[] Pages,SymbolPreview[] Symbols);

    async Task ShowLibrary()
    {
        var data=await engine.Ask<ModelLibrary>(new {op="library"});
        var body=new StackPanel {Width=580,Spacing=6};
        var window=Dialog("MEP model library",body);
        var pointer=Path.Combine(Engine.ModelHome,"active.txt");
        var runs=Directory.Exists(Engine.ModelHome) ? new DirectoryInfo(Engine.ModelHome).EnumerateDirectories()
            .Where(d=>Guid.TryParseExact(d.Name,"N",out _) && File.Exists(Path.Combine(d.FullName,"model","mep.json")))
            .OrderByDescending(d=>d.CreationTimeUtc).ToArray() : Array.Empty<DirectoryInfo>();
        string active=File.Exists(pointer) ? File.ReadAllText(pointer).Trim() : "";
        var versions=new ComboBox {Width=340,ItemsSource=runs.Select(d=>$"{d.CreationTime:g} · {d.Name[..8]}").Append("Legacy tower model").ToArray()};
        int index=Array.FindIndex(runs,d=>d.Name==active);
        versions.SelectedIndex=index<0 ? runs.Length : index;
        bool reload=false;
        body.Children.Add(Row(versions,RedButton("Activate",()=>{
            if(versions.SelectedIndex<0) return;
            reload=true;
            window.Close();
        })));
        body.Children.Add(new TextBlock {Text=data.Summary,TextWrapping=TextWrapping.Wrap});
        var subjects=new ComboBox {Width=340,ItemsSource=data.Subjects,PlaceholderText="Choose a subject"};
        body.Children.Add(Row(subjects,Btn("Trace this subject only",()=>{
            if(subjects.SelectedItem is not string name) return;
            subject.Text=name;
            allSystems.IsChecked=false;
            window.Close();
        })));
        body.Children.Add(Text("Training sheets and validation counts"));
        body.Children.Add(new ListBox {Height=145,ItemsSource=data.Pages});
        body.Children.Add(Text("Symbol prototypes"));
        var previews=new List<Avalonia.Media.Imaging.Bitmap>();
        var list=new StackPanel {Spacing=2};
        body.Children.Add(new ScrollViewer {Height=156,Content=list});
        try
        {
            foreach(var symbol in data.Symbols)
            {
                using var stream=new MemoryStream(symbol.Image);
                var icon=new Avalonia.Media.Imaging.Bitmap(stream);
                previews.Add(icon);
                list.Children.Add(Row(new Image {Source=icon,Width=40,Height=40},Text(symbol.Name)));
            }
            await window.ShowDialog(this);
        }
        finally { foreach(var icon in previews) icon.Dispose(); }
        if(reload)
        {
            Directory.CreateDirectory(Engine.ModelHome);
            string pending=pointer+"."+Guid.NewGuid().ToString("N");
            File.WriteAllText(pending,versions.SelectedIndex==runs.Length ? "" : runs[versions.SelectedIndex].Name);
            File.Move(pending,pointer,true);
            Tell("Active model updated. Reopen the library to inspect it.");
        }
    }

    async Task LearnSelected()
    {
        var selection=rows.SelectedItems!.OfType<Entry>().Where(e=>e.Mark!=null).ToArray();
        if(selection.Length==0) { Tell("Select confirmed routes or symbol counts first."); return; }
        if(!await Confirm($"Teach the active model from {selection.Length} selected marks? Set status to Rejected for false detections.","Learn")) return;
        int learned=0;
        foreach(var group in selection.GroupBy(e=>e.PageIndex))
            learned+=await engine.Ask<int>(new {op="learn",page=group.Key,marks=group.Select(e=>e.Mark).ToArray()});
        Tell($"Learned {learned} examples · {selection.Length-learned} unsupported or empty · run AUTO TRACE to apply");
    }

    async Task PickTrainingFolder()
    {
        var picked=await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title="Select folder with MEP drawings and legends",AllowMultiple=false
        });
        if(picked.Count==0) return;
        trainingFolder=picked[0].TryGetLocalPath() ?? throw new IOException("Select a local training folder.");
        Tell("Training folder · "+trainingFolder);
    }

    async Task TrainModel()
    {
        if(trainingFolder==null) await PickTrainingFolder();
        if(trainingFolder==null) return;
        string folder=trainingFolder;
        var durationFile=Path.Combine(Engine.ModelHome,"last-duration.txt");
        string estimate=File.Exists(durationFile) ? $"Last successful run on this account took {File.ReadAllText(durationFile)}. " : "";
        var details=new TextBlock {TextWrapping=TextWrapping.Wrap,
            Text=folder+"\n\nIncludes PDFs in subfolders. Use annotated plans, legend sheets or mapped CAD layers. "+
            "The model and review files are private. A successful run becomes the active AUTO TRACE model on this account. "+estimate};
        if(!await Confirm("Train MEP recognition?","Start training",details)) return;

        string id=Guid.NewGuid().ToString("N");
        string output=Path.Combine(Engine.ModelHome,id);
        var info=Engine.StartInfo();
        info.ArgumentList.Add("--train");
        info.ArgumentList.Add(folder);
        info.ArgumentList.Add(output);
        using var worker=new Process {StartInfo=info};
        var stage=Text("Checking training PDFs…");
        var device=Text("PDF preparation · CPU");
        device.TextWrapping=TextWrapping.Wrap;
        var time=Text("Starting…");
        stage.TextWrapping=time.TextWrapping=TextWrapping.Wrap;
        var progress=new ProgressBar {Minimum=0,Maximum=100,Height=10,IsIndeterminate=true};
        BeginGpuOperation();
        var body=new StackPanel {Width=440,Spacing=9,Children={stage,device,FallbackNotice(),progress,time}};
        var dialog=Dialog("Train AUTO TRACE",body);
        bool finished=false,cancelled=false,started=false,activated=false;
        void Cancel()
        {
            if(finished || cancelled) return;
            cancelled=true;
            stage.Text="Cancelling…";
            try { if(started && !worker.HasExited) worker.Kill(entireProcessTree:true); }
            catch(InvalidOperationException) { }
            catch(System.ComponentModel.Win32Exception ex) { stage.Text=ex.Message; cancelled=false; }
        }
        body.Children.Add(RedButton("Cancel training",Cancel));
        dialog.Closing+=(_,e)=>{if(!finished) {e.Cancel=true; Cancel();}};
        var clock=Stopwatch.StartNew();
        var timer=new DispatcherTimer {Interval=TimeSpan.FromSeconds(1)};
        string current="";
        double expected=0;
        var devices=new HashSet<string>();
        static string Duration(double seconds)
        {
            var t=TimeSpan.FromSeconds(Math.Max(0,seconds));
            return $"{(long)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
        }
        void Tick()
        {
            double elapsed=clock.Elapsed.TotalSeconds;
            time.Text="Elapsed "+Duration(elapsed)+(expected>elapsed ?
                "   ·   Overall remaining ≈ "+Duration(expected-elapsed) : "   ·   Estimating total time…");
        }
        timer.Tick+=(_,_)=>Tick();
        var closed=dialog.ShowDialog(this);
        timer.Start();
        try
        {
            started=worker.Start();
            if(!started) throw new IOException("Could not start training.");
            var errors=worker.StandardError.ReadToEndAsync();
            while(await worker.StandardOutput.ReadLineAsync() is string line)
            {
                if(line.StartsWith("DEVICE|"))
                {
                    string label=line[7..];
                    int fallback=label.IndexOf("CPU fallback",StringComparison.Ordinal);
                    if(fallback>=0)
                    {
                        RecordFallback(label);
                        label=label[..fallback]+"CPU fallback";
                    }
                    device.Text=label;
                    if(label.Contains("GPU computation completed") || label.Contains("GPU selected") || fallback>=0)
                        devices.Add(label);
                    continue;
                }
                var parts=line.Split('|');
                if(cancelled || parts.Length!=4 || parts[0]!="PROGRESS" ||
                    !int.TryParse(parts[2],out int done) || !int.TryParse(parts[3],out int total) || total<=0) continue;
                current=parts[1];
                expected=done==0 ? 0 : clock.Elapsed.TotalSeconds*total/done;
                stage.Text=$"{current}   ·   {100.0*done/total:F0}%";
                progress.IsIndeterminate=false;
                progress.Value=100.0*done/total;
                Tick();
            }
            await worker.WaitForExitAsync();
            string error=await errors;
            if(cancelled) { Tell("Training cancelled. Previous model retained."); return; }
            if(worker.ExitCode!=0 || current!="Finished")
                throw new IOException(error.Trim().Split('\n').LastOrDefault(s=>s.Length>0) ?? "Training stopped unexpectedly.");
            string pending=Path.Combine(output,"active.tmp");
            await File.WriteAllTextAsync(pending,id);
            if(cancelled) { Tell("Training cancelled. Previous model retained."); return; }
            File.Move(pending,Path.Combine(Engine.ModelHome,"active.txt"),true);
            activated=true;
            try { File.WriteAllText(durationFile,Duration(clock.Elapsed.TotalSeconds)); }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
            string hardware=devices.Count==0 ? "CPU" : string.Join(" · ",devices);
            Tell($"Training completed in {Duration(clock.Elapsed.TotalSeconds)} · {hardware} · {output}");
        }
        finally
        {
            timer.Stop();
            fallbackNotice=null;
            finished=true;
            dialog.Close();
            await closed;
            if(!activated && started && worker.HasExited) DiscardIncompleteRun(output,id);
        }
    }

    static void DiscardIncompleteRun(string output,string id)
    {
        if(!Guid.TryParseExact(id,"N",out _) ||
            Path.GetFullPath(output)!=Path.Combine(Engine.ModelHome,id)) return;
        try
        {
            var root=new DirectoryInfo(output);
            if(!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            var model=new DirectoryInfo(Path.Combine(output,"model"));
            if(model.Exists && !model.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                foreach(var f in model.EnumerateFiles())
                    if(f.Extension is ".png" or ".json" or ".npy") f.Delete();
                model.Delete();
            }
            foreach(string file in new[]{"Duct-review.pdf","Pipe-review.pdf","comparison.csv","active.tmp"})
                File.Delete(Path.Combine(output,file));
            root.Delete();
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
    }
}
