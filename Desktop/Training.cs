using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace BOQBuilder;

sealed partial class Studio
{
    record SymbolPreview(string Name,byte[] Image);
    record ModelLibrary(string Summary,string[] Subjects,string[] Pages,SymbolPreview[] Symbols,string Folder,string[] Files);

    async Task LearnSelected()
    {
        var selection=rows.SelectedItems!.OfType<Entry>().Where(e=>e.Mark!=null).ToArray();
        if(selection.Length==0) { Tell("Select confirmed routes or symbol counts first."); return; }
        if(!await Confirm($"Teach the active model from {selection.Length} selected marks? Set status to Rejected for false detections.","Learn")) return;
        int learned=0;
        foreach(var group in selection.GroupBy(e=>e.PageIndex))
        {
            if(engine.Cancel) { Tell($"Learning stopped · {learned} examples saved."); return; }
            learned+=await engine.Ask<int>(new {op="learn",page=group.Key,marks=group.Select(e=>e.Mark).ToArray()});
        }
        Tell($"Learned {learned} examples · {selection.Length-learned} unsupported or empty · run AUTO TRACE to apply");
    }

    async Task<bool> TrainModel(Window owner,ModelItem target,string folder,string[] files,bool retainReviews)
    {
        var durationFile=Path.Combine(Engine.ModelHome,"last-duration.txt");
        string estimate=File.Exists(durationFile) ? $"Last successful run on this account took {File.ReadAllText(durationFile)}. " : "";
        var details=new TextBlock {TextWrapping=TextWrapping.Wrap,
            Text=$"{target.Name} · {files.Length} source files\n{folder}\n\n"+
            (target.Trained ? "Successful training replaces this model. " : "")+
            (target.Trained && !retainReviews ? "Changing the training folder clears prior feedback. " : "")+
            "Select the trained model in AUTO TRACE or CAD layers. Source files stay unchanged. "+estimate};
        var prompt=new StackPanel {Width=440,Spacing=12,Children={details}};
        var confirm=Dialog("Train MEP recognition?",prompt);
        prompt.Children.Add(Row(Btn("Cancel",()=>confirm.Close(false)),Btn("Start training",()=>confirm.Close(true))));
        if(!await confirm.ShowDialog<bool>(owner)) return false;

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
        bool finished=false,cancelled=false,started=false;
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
        var closed=dialog.ShowDialog(owner);
        timer.Start();
        try
        {
            Directory.CreateDirectory(output);
            await File.WriteAllTextAsync(Path.Combine(output,"input.json"),System.Text.Json.JsonSerializer.Serialize(new {
                files,previous=target.Trained && retainReviews ? target.Id : null
            }));
            if(cancelled) return false;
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
            if(cancelled) { Tell("Training cancelled. Previous model retained."); return false; }
            if(worker.ExitCode!=0 || current!="Finished")
                throw new IOException(error.Trim().Split('\n').LastOrDefault(s=>s.Length>0) ?? "Training stopped unexpectedly.");
            if(cancelled) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(target.Data)!);
            File.Move(Path.Combine(output,"model","mep.json"),target.Data,true);
            try { File.WriteAllText(durationFile,Duration(clock.Elapsed.TotalSeconds)); }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
            string hardware=devices.Count==0 ? "CPU" : string.Join(" · ",devices);
            Tell($"Training completed in {Duration(clock.Elapsed.TotalSeconds)} · {hardware} · {target.Name}");
            return true;
        }
        finally
        {
            timer.Stop();
            fallbackNotice=null;
            finished=true;
            dialog.Close();
            await closed;
            if(!started || worker.HasExited) DiscardIncompleteRun(output,id);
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
            foreach(string file in new[]{"Duct-review.pdf","Pipe-review.pdf","comparison.csv","active.tmp","input.json"})
                File.Delete(Path.Combine(output,file));
            root.Delete();
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
    }
}
