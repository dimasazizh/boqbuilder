using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace BOQBuilder;

sealed partial class Studio
{
    async Task AutoTraceDialog(Func<int,Task<int>> processPage)
    {
        var sheetInfo=Text("Preparing drawing…");
        var stage=Text("Reading PDF");
        var device=Text("PDF preparation · CPU");
        var time=Text("Estimating remaining time…");
        var results=Text("Completed pages keep their results if you cancel.");
        foreach(var label in new[]{sheetInfo,stage,device,time,results})
            label.TextWrapping=TextWrapping.Wrap;
        var bar=new ProgressBar {Minimum=0,Maximum=100,Height=10,IsIndeterminate=true};
        var body=new StackPanel {Width=440,Spacing=9,Children={sheetInfo,stage,device,FallbackNotice(),bar,time,results}};
        var dialog=Dialog("AUTO TRACE",body);
        bool finished=false;
        int index=0,count=1,marks=0;
        double fraction=0;
        var clock=Stopwatch.StartNew();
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
            fraction=(index+(total>0 ? Math.Clamp((double)done/total,0,1) : 0))/count;
            bar.IsIndeterminate=total==0 && index==0;
            bar.Value=100*fraction;
            stage.Text=bar.IsIndeterminate ? message : $"{message}   ·   {bar.Value:F0}% overall";
            Tick();
        }
        void StartPage(int pageIndex,int ordinal,int total)
        {
            index=ordinal;
            count=total;
            sheetInfo.Text=$"Page {pageIndex+1}   ·   Sheet {index+1} of {count}   ·   {marks} results added";
            device.Text="PDF preparation · CPU";
            ShowProgress("Reading PDF",0,0);
        }
        void Cancel()
        {
            engine.Cancel=true;
            stage.Text="Cancelling after the current operation…";
            bar.IsIndeterminate=true;
            Tick();
        }
        var cancel=RedButton("Cancel AUTO TRACE",Cancel);
        body.Children.Add(cancel);
        cancel.Click+=(_,_)=>cancel.IsEnabled=false;
        dialog.Closing+=(_,e)=>{ if(!finished) { e.Cancel=true; Cancel(); cancel.IsEnabled=false; } };
        timer.Tick+=(_,_)=>Tick();
        var previous=engine.Provider;
        string? lastBackend=null;
        var closed=dialog.ShowDialog(this);
        try
        {
            engine.TraceProgress=ShowProgress;
            engine.Provider=label=>{
                previous?.Invoke(label);
                if(label.Contains("OpenCL GPU selected") || label.Contains("CPU fallback"))
                    lastBackend=label;
                if(!engine.Cancel) device.Text=label;
            };
            timer.Start();
            await Batch(async n=>{
                int added=await processPage(n);
                marks+=added;
                return added;
            },StartPage);
            if(engine.Cancel) provider.Text="MEP · Cancelled";
            else if(lastBackend!=null) provider.Text=lastBackend;
        }
        finally
        {
            engine.Provider=previous;
            engine.TraceProgress=null;
            fallbackNotice=null;
            timer.Stop();
            finished=true;
            dialog.Close();
            await closed;
        }
    }
}
