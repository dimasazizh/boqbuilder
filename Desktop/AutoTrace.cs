using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace BOQBuilder;

sealed partial class Studio
{
    bool useTraceGpu=true;
    int traceRange;
    async Task AutoTraceDialog()
    {
        var options=new StackPanel {Spacing=8};
        var models=new StackPanel {Spacing=3};
        var items=TracingModels();
        string active=ActiveId;
        if(active=="" && items.Any(m=>m.Id=="legacy")) active="legacy";
        if(items.Count>0 && !items.Any(m=>m.Id==active)) active=items[0].Id;
        var primary=new ComboBox {Width=340,ItemsSource=items,PlaceholderText="Select a tracing model"};
        primary.SelectedItem=items.FirstOrDefault(m=>m.Id==active);
        var choices=new List<(ModelItem Model,CheckBox Box)>();
        foreach(var item in items)
        {
            var box=Check(item.Name);
            box.IsChecked=false;
            box.IsVisible=item.Id!=active;
            choices.Add((item,box));
            models.Children.Add(box);
        }
        if(items.Count==0) models.Children.Add(Text("Train a model in Tracing Model Manager to begin."));
        var gpu=Check("Use GPU acceleration");
        gpu.IsChecked=useTraceGpu;
        ToolTip.SetTip(gpu,"Use OpenCL for symbol matching and supported OCR providers for legacy tracing. CAD geometry runs on CPU. Device failures retry on CPU.");
        var range=new ComboBox {ItemsSource=new[]{"Current page","Entire document"},SelectedIndex=traceRange,Width=170};
        var systems=Check("Trace all MEP subjects");
        systems.IsChecked=allSystems.IsChecked;
        var trade=Field(subject.Text ?? "",200);
        trade.IsEnabled=systems.IsChecked!=true;
        systems.IsCheckedChanged+=(_,_)=>trade.IsEnabled=systems.IsChecked!=true;
        primary.SelectionChanged+=(_,_)=>{
            if(primary.SelectedItem is not ModelItem item) return;
            try
            {
                ActivateModel(item.Id=="legacy" ? "" : item.Id);
                RefreshModels();
                foreach(var choice in choices)
                {
                    choice.Box.IsVisible=choice.Model!=item;
                    if(!choice.Box.IsVisible) choice.Box.IsChecked=false;
                }
            }
            catch(Exception ex) { Tell(ex.Message); }
        };
        options.Children.Add(Row(Text("Active model"),primary));
        if(items.Count>1) options.Children.Add(Text("Additional models for this run"));
        options.Children.Add(new ScrollViewer {Content=models,MaxHeight=105});
        options.Children.Add(Row(range,gpu));
        options.Children.Add(Row(systems,trade));
        var sheetInfo=Text("Preparing drawing…");
        var stage=Text("Reading PDF");
        var device=Text("PDF preparation · CPU");
        var time=Text("Estimating remaining time…");
        var results=Text("Completed pages keep their results if you cancel.");
        foreach(var label in new[]{sheetInfo,stage,device,time,results})
            label.TextWrapping=TextWrapping.Wrap;
        var bar=new ProgressBar {Minimum=0,Maximum=100,Height=10,IsIndeterminate=true};
        var log=new ListBox {Height=130,FontSize=12};
        void Log(string line)
        {
            if(log.Items.Count>=400) log.Items.RemoveAt(0);
            log.Items.Add($"{DateTime.Now:HH:mm:ss}  {line}");
            log.ScrollIntoView(log.Items.Count-1);
        }
        var body=new StackPanel {Width=555,Spacing=8,Children={options,sheetInfo,stage,device,FallbackNotice(),time,results,bar,log}};
        var dialog=Dialog("AUTO TRACE",body);
        bool running=false;
        int modelIndex=0,modelCount=1;
        int index=0,count=1,marks=0;
        double fraction=0;
        var clock=new Stopwatch();
        var timer=new DispatcherTimer {Interval=TimeSpan.FromSeconds(1)};
        static string Duration(double seconds)
        {
            var span=TimeSpan.FromSeconds(seconds);
            return $"{(long)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}";
        }
        void Tick()
        {
            double elapsed=clock.Elapsed.TotalSeconds;
            time.Text="Elapsed "+Duration(elapsed)+(fraction>0 && fraction<1 && !engine.Cancel
                ? "   ·   Remaining ≈ "+Duration(elapsed*(1-fraction)/fraction)
                : engine.Cancel || fraction>=1 ? "" : "   ·   Estimating remaining time…");
        }
        void ShowProgress(string message,int done,int total)
        {
            if(engine.Cancel) return;
            double part=total>0 ? Math.Clamp((double)done/total,0,1) : 0;
            fraction=(index+(modelIndex+part)/modelCount)/count;
            Log(message);
            bar.IsIndeterminate=total==0 && fraction==0;
            bar.Value=100*fraction;
            stage.Text=bar.IsIndeterminate ? message : $"{message}   ·   {bar.Value:F0}% overall";
            Tick();
        }
        void StartPage(int pageIndex,int ordinal,int total)
        {
            modelIndex=0;
            index=ordinal;
            Log($"Page {pageIndex+1} · {ordinal+1} of {total}");
            count=total;
            sheetInfo.Text=$"Page {pageIndex+1}   ·   Sheet {index+1} of {count}   ·   {marks} results added";
            device.Text="PDF preparation · CPU";
            ShowProgress("Reading PDF",0,0);
        }
        var start=Btn("START");
        var stop=RedButton("STOP",()=>{
            engine.Cancel=true;
            stage.Text="Stopping after the current operation…";
            Log(stage.Text!);
            bar.IsIndeterminate=true;
        });
        stop.IsEnabled=false;
        start.IsEnabled=items.Count>0;
        body.Children.Add(Row(start,stop));
        dialog.Closing+=(_,e)=>{
            if(!running) return;
            e.Cancel=true;
            engine.Cancel=true;
            stage.Text="Stopping after the current operation…";
        };
        timer.Tick+=(_,_)=>Tick();
        sheetInfo.Text="Choose models and page range";
        stage.Text="Ready";
        device.Text=time.Text="";
        bar.IsIndeterminate=false;
        start.Click+=async (_,_)=>{
            if(running) return;
            var chosen=choices.Where(v=>v.Box.IsChecked==true || ReferenceEquals(v.Model,primary.SelectedItem))
                .OrderByDescending(v=>ReferenceEquals(v.Model,primary.SelectedItem)).Select(v=>v.Model).ToArray();
            if(chosen.Length==0) { Log("Select at least one model."); return; }
            string name=trade.Text?.Trim() ?? "";
            bool traceAll=systems.IsChecked==true;
            if(!traceAll && (name.Length==0 || "=+-@".Contains(name[0])))
            { Log("Enter a valid subject."); return; }
            if(chosen.Any(m=>m.Id=="legacy") && name is not ("Duct" or "Pipe"))
            { Log("The legacy model requires Duct or Pipe as the subject."); return; }
            traceRange=range.SelectedIndex;
            useTraceGpu=gpu.IsChecked==true;
            modelCount=chosen.Length;
            marks=0;
            fraction=0;
            engine.Cancel=false;
            BeginGpuOperation();
            if(fallbackNotice!=null) fallbackNotice.IsVisible=false;
            running=stop.IsEnabled=true;
            options.IsEnabled=start.IsEnabled=false;
            var previous=engine.Provider;
            var previousFailure=engine.Fallback;
            try
            {
                string id=chosen[0].Id=="legacy" ? "" : chosen[0].Id;
                if(ActiveId!=id) { ActivateModel(id); RefreshModels(); }
                Log($"Starting {modelCount} model(s) · "+(useTraceGpu ? "GPU requested" : "CPU only"));
                engine.TraceProgress=ShowProgress;
                engine.Fallback=reason=>{ previousFailure?.Invoke(reason); Log(reason); };
                engine.Provider=label=>{
                    previous?.Invoke(label);
                    if(!engine.Cancel) device.Text=label;
                    Log(label);
                };
                clock.Restart();
                timer.Start();
                await Batch(async n=>{
                    var pending=new List<Mark>();
                    Callout[]? callouts=null;
                    for(modelIndex=0;modelIndex<modelCount;modelIndex++)
                    {
                        var model=chosen[modelIndex];
                        Log($"Tracing with {model.Name}");
                        var result=await engine.Ask<Trace>(new {op="trace",page=n,mode="auto",
                            modelId=model.Id,useGpu=useTraceGpu,allSystems=traceAll,subject=name,
                            layer=layer.SelectedItem as string,ocr=ocr.IsChecked==true,full=full.IsChecked==true});
                        if(engine.Cancel) return 0;
                        pending.AddRange(result.Marks);
                        callouts=result.Labels ?? callouts;
                    }
                    if(callouts!=null) Page(n).Labels=callouts;
                    int added=Add(n,pending);
                    marks+=added;
                    Log($"Page {n+1} · {added} new marks");
                    return added;
                },StartPage,Log,traceRange==1);
                if(!engine.Cancel) bar.Value=100;
                stage.Text=engine.Cancel ? "Stopped" : "Finished · see log for page results";
            }
            catch(Exception ex)
            {
                stage.Text=engine.Cancel ? "Stopped" : "Trace failed";
                Log(ex.Message);
            }
            finally
            {
                timer.Stop();
                clock.Stop();
                bar.IsIndeterminate=false;
                time.Text="Elapsed "+Duration(clock.Elapsed.TotalSeconds);
                sheetInfo.Text=$"{marks} results added";
                if(engine.Cancel) provider.Text="MEP · Cancelled";
                engine.Provider=previous;
                engine.Fallback=previousFailure;
                engine.TraceProgress=null;
                running=stop.IsEnabled=false;
                options.IsEnabled=start.IsEnabled=true;
            }
        };
        try { await dialog.ShowDialog(this); }
        finally { fallbackNotice=null; }
    }
}
