using System.Diagnostics;
using System.Text.Json;
using Avalonia.Media.Imaging;

namespace BOQBuilder;

record Bookmark(int Level, string Title, int Page);
record Document(int Count, Bookmark[] Bookmarks, bool Ocr, bool Legacy);
record Sheet(double Width, double Height, int Angle, double Ratio, string Evidence, string[] Layers, double[] Segments);
record Search(int Page, double[][] Hits);
record Mark(string Subject, bool Line, double[] Coords, string Method = "", string Color = "#536578",
            string? Status = null, string? Code = null, string? Label=null, string? Layer=null, DateTimeOffset? Created=null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Knot[]? Nodes {get;init;}
    public bool Area => !Line && Coords.Length>4;
    public bool Count => !Line && !Area;
}
record Callout(double X, double Y, string Text, string Source, bool Conflict, bool Uncertain, double[] Leader);
record Trace(Mark[] Marks, Callout[]? Labels);
record Scale(double X, double Y, int Precision);
class PageState
{
    public int? Angle;
    public Scale? Manual, Automatic;
    public Scale? Effective => Manual ?? Automatic;
    public Mark[] Marks = [];
    public Stack<Mark[]> History = new();
    public Stack<Mark[]> Future = new();
    public Callout[] Labels = [];
    public bool Dirty;
    public void Replace(Mark[] items)
    {
        History.Push(Marks);
        Future.Clear();
        Marks = items;
        Dirty = true;
    }
}

// One request at a time. A progress message pauses the worker until acknowledged,
// so cancellation also runs the Python generator's tile cleanup.
sealed class Engine : IDisposable
{
    readonly SemaphoreSlim gate = new(1);
    readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    Process? process;
    string? lastError;
    bool closed;
    public bool Cancel;
    public Action<string>? Progress;
    public Action<string,int,int>? TraceProgress;
    public Action<string>? Provider;
    public Action<string>? Fallback;

    internal static ProcessStartInfo StartInfo()
    {
        bool win = OperatingSystem.IsWindows();
        string binary = Path.Combine(AppContext.BaseDirectory, win ? "boq-engine.exe" : "boq-engine");
        var info = new ProcessStartInfo
        {
            FileName = binary, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
            StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        if (!File.Exists(binary))
        {
            string root = Environment.GetEnvironmentVariable("BOQ_SOURCE")
                ?? throw new InvalidOperationException("Engine missing. Start with Launch.cmd or Launch.command.");
            info.FileName = Path.Combine(root, ".boq-env", win ? "Scripts/python.exe" : "bin/python");
            info.ArgumentList.Add("-B");
            info.ArgumentList.Add(Path.Combine(root,"engine.py"));
        }
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment.Remove("BOQ_OCR_HOME");
        if(OcrPackage.Current is { } package)
            info.Environment["BOQ_OCR_HOME"]=package.Location;
        info.Environment["BOQ_MODEL_HOME"] = ModelHome;
        info.Environment["BOQ_OCR_CACHE"] = DataFolders.Current.Cache;
        return info;
    }

    internal static string ModelHome=>DataFolders.Current.Models;
    internal async Task SyncFolders()
    {
        if(process!=null) await Ask<bool>(new {op="model_home",folder=ModelHome,
            cache=DataFolders.Current.Cache,ocrHome=OcrPackage.Current?.Location});
    }
    public async Task SetHome(string folder)
    {
        if(folder!=DataFolders.Default.Models && !File.Exists(Path.Combine(folder,".boq-library"))
           && Directory.EnumerateFileSystemEntries(folder).Any())
            folder=Path.Combine(folder,"BOQBuilder Models");
        Directory.CreateDirectory(folder);
        if(folder!=DataFolders.Default.Models && !File.Exists(Path.Combine(folder,".boq-library")))
        {
            if(Directory.EnumerateFileSystemEntries(folder).Any())
                throw new IOException("Choose an empty folder or an existing BOQBuilder library.");
            File.WriteAllText(Path.Combine(folder,".boq-library"),"BOQBuilder");
        }
        (DataFolders.Current with {Models=folder}).Save();
        await SyncFolders();
    }

    Process Start()
    {
        var info=StartInfo();
        var p = Process.Start(info) ?? throw new IOException("Unable to start the PDF engine.");
        p.ErrorDataReceived += (_,e) => { if (e.Data != null) lastError = e.Data; };
        p.BeginErrorReadLine();
        return p;
    }

    public async Task<T> Ask<T>(object request)
    {
        await gate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var p = process ??= Start();
            await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request,json));
            while (await p.StandardOutput.ReadLineAsync() is string line)
            {
                if (!line.StartsWith("BOQ:")) continue;
                using var response = JsonDocument.Parse(line.AsMemory(4));
                var root = response.RootElement;
                if(root.TryGetProperty("fallback",out var reason))
                {
                    Fallback?.Invoke(reason.GetString()!);
                    continue;
                }
                if (root.TryGetProperty("provider",out var provider))
                {
                    Provider?.Invoke(provider.GetString()!);
                    continue;
                }
                if (root.TryGetProperty("progress", out var message))
                {
                    Progress?.Invoke(message.GetString()!);
                    TraceProgress?.Invoke(message.GetString()!,
                        root.TryGetProperty("completed",out var completed) ? completed.GetInt32() : 0,
                        root.TryGetProperty("total",out var total) ? total.GetInt32() : 0);
                    await p.StandardInput.WriteLineAsync(Cancel ? "cancel" : "continue");
                    continue;
                }
                if (root.TryGetProperty("error", out var error))
                    throw new InvalidOperationException(error.GetString());
                return root.GetProperty("result").Deserialize<T>(json)!;
            }
            throw new IOException(lastError ?? "Drawing engine exited. Restart BOQBuilder.");
        }
        finally { gate.Release(); }
    }

    public async Task<Bitmap> Image(object request)
    {
        var data = await Ask<string>(request);
        return await Task.Run(() =>
        {
            using var stream = new MemoryStream(Convert.FromBase64String(data));
            return new Bitmap(stream);
        });
    }

    public void Dispose()
    {
        closed = true;
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(500)) process.Kill(entireProcessTree:true);
            }
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        finally { process.Dispose(); }
    }
}
