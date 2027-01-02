using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace BOQBuilder;

// The release URL and digest ship inside the desktop assembly, never in the download.
sealed record OcrPackage(string Url,string Sha256,long Bytes,long InstalledBytes)
{
    public static readonly OcrPackage? Current=ReadManifest();
    static readonly HttpClient Client=new(){Timeout=TimeSpan.FromMinutes(2)};
    static string Root=>DataFolders.Current.Packages;
    public string Location=>Path.Combine(Root,Sha256);
    string Partial=>Location+".part";
    public bool Installed=>File.Exists(Path.Combine(Location,".installed"));
    public bool CanResume=>File.Exists(Partial);

    static OcrPackage? ReadManifest()
    {
        using var resource=typeof(OcrPackage).Assembly.GetManifestResourceStream("BOQBuilder.ocr.json");
        if(resource==null) return null;
        using var reader=new StreamReader(resource);
        return JsonSerializer.Deserialize<OcrPackage>(reader.ReadToEnd())
            ?? throw new InvalidDataException("Missing OCR package metadata.");
    }

    FileStream Lock()
    {
        Directory.CreateDirectory(Root);
        return File.Open(Location+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
    }

    public void Remove()
    {
        using var lease=Lock();
        if(Directory.Exists(Location))
        {
            if(!Installed) throw new IOException("Unrecognized OCR folder. No files removed.");
            Directory.Delete(Location,true);
        }
        File.Delete(Partial);
    }

    async Task Download(IProgress<(string,double)> progress,CancellationToken token)
    {
        long offset=CanResume ? new FileInfo(Partial).Length : 0;
        if(offset==Bytes) return;
        if(offset>Bytes) offset=0;
        using var request=new HttpRequestMessage(HttpMethod.Get,Url);
        if(offset>0) request.Headers.Range=new RangeHeaderValue(offset,null);
        using var response=await Client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
        if(response.StatusCode==HttpStatusCode.NotFound)
            throw new IOException("This build’s OCR package is unavailable on the server. Install the matching ZIP offline.");
        response.EnsureSuccessStatusCode();
        if(response.StatusCode==HttpStatusCode.PartialContent)
        {
            if(response.Content.Headers.ContentRange?.From!=offset)
                throw new IOException("Server returned an unexpected download range.");
        }
        else offset=0;
        await using var source=await response.Content.ReadAsStreamAsync(token);
        await using var target=File.Open(Partial,offset==0 ? FileMode.Create : FileMode.Append,FileAccess.Write,FileShare.None);
        var buffer=new byte[131072];
        var clock=Stopwatch.StartNew();
        long received=0;
        while(true)
        {
            int n=await source.ReadAsync(buffer,token).AsTask().WaitAsync(TimeSpan.FromSeconds(60),token);
            if(n==0) break;
            received+=n;
            if(received+offset>Bytes) throw new InvalidDataException("Download exceeds the release size.");
            await target.WriteAsync(buffer.AsMemory(0,n),token);
            double speed=received/Math.Max(clock.Elapsed.TotalSeconds,.1)/1e6;
            progress.Report(($"Downloading OCR · {(offset+received)/1e6:F1} / {Bytes/1e6:F1} MB · {speed:F1} MB/s",
                             (offset+received)*90d/Bytes));
        }
        if(offset+received!=Bytes) throw new IOException("Download interrupted. Resume to finish installing OCR.");
    }

    static async Task CheckWorker(string folder,CancellationToken token)
    {
        var info=Engine.StartInfo();
        info.Environment["BOQ_OCR_HOME"]=folder;
        info.ArgumentList.Add("--check-ocr");
        using var worker=Process.Start(info) ?? throw new IOException("Unable to start the OCR check.");
        var errors=worker.StandardError.ReadToEndAsync();
        var output=worker.StandardOutput.ReadToEndAsync();
        try
        {
            await worker.WaitForExitAsync(token).WaitAsync(TimeSpan.FromMinutes(2),token);
        }
        finally
        {
            if(!worker.HasExited) worker.Kill(entireProcessTree:true);
            await worker.WaitForExitAsync();
        }
        await output;
        string message=await errors;
        if(worker.ExitCode!=0)
            throw new IOException("OCR model check failed. "+message.Trim().Split('\n').LastOrDefault());
    }

    public async Task Install(string? offline,IProgress<(string,double)> progress,CancellationToken token)
    {
        using var lease=Lock();
        if(offline==null) await Download(progress,token);
        string stage=Location+".new-"+Guid.NewGuid().ToString("N");
        string previous=stage+".previous";
        try
        {
            progress.Report(("Verifying package…",91));
            using(var stream=File.OpenRead(offline ?? Partial))
            {
                if(stream.Length!=Bytes || Convert.ToHexString(await SHA256.HashDataAsync(stream,token))!=Sha256)
                    throw new InvalidDataException("The OCR ZIP does not match this build. Use the exact release asset.");
                stream.Position=0;
                using var zip=new ZipArchive(stream,ZipArchiveMode.Read);
                if(zip.Entries.Sum(entry=>entry.Length)!=InstalledBytes)
                    throw new InvalidDataException("Unexpected OCR installation size.");
                progress.Report(("Installing OCR models and runtime dependencies…",94));
                Directory.CreateDirectory(stage);
                zip.ExtractToDirectory(stage);
            }
            token.ThrowIfCancellationRequested();
            progress.Report(("Checking both OCR models on CPU…",98));
            await CheckWorker(stage,token);
            token.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(stage,".installed"),Sha256);
            if(Directory.Exists(Location))
            {
                if(!Installed) throw new IOException("Unrecognized OCR folder. No files replaced.");
                Directory.Move(Location,previous);
            }
            try { Directory.Move(stage,Location); }
            catch
            {
                if(Directory.Exists(previous)) Directory.Move(previous,Location);
                throw;
            }
            if(Directory.Exists(previous)) Directory.Delete(previous,true);
            File.Delete(Partial);
            progress.Report(("OCR installed and verified.",100));
        }
        catch(InvalidDataException)
        {
            if(offline==null) File.Delete(Partial);
            throw;
        }
        finally
        {
            if(Directory.Exists(stage)) Directory.Delete(stage,true);
        }
    }
}
