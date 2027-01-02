using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace BOQBuilder;

sealed record DataFolders(string Settings,string Models,string Packages,string Cache)
{
    static readonly string UserRoot=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"BOQBuilder");
    static readonly string ProgramRoot=Path.Combine(AppContext.BaseDirectory,"BOQBuilderData");
    static readonly string PortableFile=Path.Combine(ProgramRoot,"portable.json");
    static readonly string LocalFile=Path.Combine(UserRoot,"folders.json");
    public static readonly DataFolders Default=new(UserRoot,Path.Combine(UserRoot,"training"),Path.Combine(UserRoot,"packages","ocr"),Path.Combine(UserRoot,"ocr"));
    public static readonly DataFolders Portable=new(Path.Combine(ProgramRoot,"settings"),Path.Combine(ProgramRoot,"training"),
        Path.Combine(ProgramRoot,"packages","ocr"),Path.Combine(ProgramRoot,"ocr"));
    public static DataFolders Current {get;private set;}=Load();
    static DataFolders Load()
    {
        try
        {
            bool portable=File.Exists(PortableFile);
            string path=portable ? PortableFile : LocalFile;
            if(File.Exists(path))
            {
                var data=JsonSerializer.Deserialize<DataFolders>(File.ReadAllText(path));
                if(data!=null)
                {
                    string Expand(string value)=>Path.GetFullPath(value,ProgramRoot);
                    return new(Expand(data.Settings),Expand(data.Models),Expand(data.Packages),Expand(data.Cache));
                }
            }
            var legacy=Path.Combine(Default.Models,"location.txt");
            if(File.Exists(legacy) && File.ReadAllText(legacy).Trim() is string folder && Path.IsPathFullyQualified(folder))
                return Default with {Models=folder};
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { Console.Error.WriteLine(ex.Message); }
        return Default;
    }

    static bool Inside(string path,string root)
    {
        string relative=Path.GetRelativePath(root,path);
        return !Path.IsPathRooted(relative) && relative!=".." && !relative.StartsWith(".."+Path.DirectorySeparatorChar);
    }

    public void Save()
    {
        bool portable=new[]{Settings,Models,Packages,Cache}.Any(p=>Inside(p,ProgramRoot));
        string Encode(string path)=>Inside(path,ProgramRoot) ? Path.GetRelativePath(ProgramRoot,path) : path;
        var data=new DataFolders(Encode(Settings),Encode(Models),Encode(Packages),Encode(Cache));
        string target=portable ? PortableFile : LocalFile;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string pending=target+"."+Guid.NewGuid().ToString("N");
        File.WriteAllText(pending,JsonSerializer.Serialize(data));
        File.Move(pending,target,true);
        if(!portable && File.Exists(PortableFile)) File.Delete(PortableFile);
        Current=this;
    }

    // Move only application-owned files. Never move an entire user-selected folder.
    public void Migrate()
    {
        var old=Current;
        var jobs=new List<(string Source,string Target)>();
        var destinations=new[]{Settings,Models,Packages,Cache};
        if(destinations.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=destinations.Length)
            throw new IOException("Choose distinct folders for each data type.");
        void Collect(string source,string target,Func<string,bool> include)
        {
            if(Path.GetRelativePath(source,target)==".") return;
            Directory.CreateDirectory(target);
            if(!Directory.Exists(source)) return;
            if(new DirectoryInfo(source).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
               new DirectoryInfo(target).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Choose physical data folders instead of links.");
            foreach(var entry in new DirectoryInfo(source).EnumerateFileSystemInfos().Where(x=>include(x.Name)))
            {
                if(entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Cannot move linked data: "+entry.FullName);
                if(entry is DirectoryInfo dir)
                {
                    if(source!=old.Models && source!=old.Packages) continue;
                    if(Inside(target,dir.FullName)) throw new IOException("Choose a folder outside the package or model being moved.");
                    if(source==old.Models && !File.Exists(Path.Combine(dir.FullName,"model","mep.json"))
                        && !File.Exists(Path.Combine(dir.FullName,"sources.json"))) continue;
                    if(source==old.Packages && !File.Exists(Path.Combine(dir.FullName,".installed"))) continue;
                    var options=new EnumerationOptions {RecurseSubdirectories=true,IgnoreInaccessible=false,AttributesToSkip=FileAttributes.ReparsePoint};
                    foreach(var file in dir.EnumerateFiles("*",options))
                    {
                        if(source==old.Models && file.Name is not ("mep.json" or "sources.json" or "name.txt")) continue;
                        jobs.Add((file.FullName,Path.Combine(target,Path.GetRelativePath(source,file.FullName))));
                    }
                }
                else jobs.Add((entry.FullName,Path.Combine(target,entry.Name)));
            }
        }
        Collect(old.Settings,Settings,n=>n is "view.json" or "desktop-error.log");
        Collect(old.Models,Models,n=>n is "active.txt" or "last-duration.txt" or ".boq-library" ||
            Guid.TryParseExact(n.StartsWith("removed-") ? n[8..] : n,"N",out _));
        Collect(old.Packages,Packages,n=>n.Length>=64 && n[..64].All(Uri.IsHexDigit) && n[64..] is "" or ".part" or ".lock");
        Collect(old.Cache,Cache,n=>n.StartsWith("onnx-") && n.EndsWith(".json") || n.EndsWith("-error.log"));
        foreach(var job in jobs)
            if(File.Exists(job.Target) || Directory.Exists(job.Target)) throw new IOException("Destination already contains "+job.Target);
        var moved=new Stack<(string Source,string Target)>();
        try
        {
            foreach(var job in jobs)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(job.Target)!);
                File.Move(job.Source,job.Target);
                moved.Push(job);
            }
            Save();
        }
        catch
        {
            var failures=new List<string>();
            foreach(var job in moved)
            {
                try { File.Move(job.Target,job.Source); }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { failures.Add(job.Target); }
            }
            if(failures.Count>0) throw new IOException("Move interrupted. Some files remain at the destination, including "+failures[0]);
            throw;
        }
        // An empty old package directory would prevent a later reinstall.
        foreach(var dir in moved.Select(j=>Path.GetDirectoryName(j.Source)!).Distinct()
            .Where(d=>Inside(d,old.Packages) && Path.GetRelativePath(old.Packages,d)!=".")
            .OrderByDescending(d=>d.Length))
        {
            try
            {
                var folder=new DirectoryInfo(dir);
                while(folder!=null && !destinations.Any(t=>Path.GetRelativePath(t,folder.FullName)==".") &&
                    Path.GetRelativePath(old.Packages,folder.FullName)!="." && !folder.EnumerateFileSystemInfos().Any())
                {
                    folder.Delete();
                    folder=folder.Parent;
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
        }
    }
}

sealed partial class Studio
{
    Control FolderOptions(Window owner)
    {
        var body=new StackPanel {Width=480,Spacing=6};
        var status=Text("Only BOQBuilder data moves. Original drawings stay in place.");
        status.TextWrapping=TextWrapping.Wrap;
        TextBox PathField(string title)
        {
            var input=Field("",358);
            var browse=Btn("Browse…");
            browse.Click+=async (_,_)=>{
                var paths=await owner.StorageProvider.OpenFolderPickerAsync(new(){Title=title,AllowMultiple=false});
                if(paths.FirstOrDefault()?.TryGetLocalPath() is string folder) input.Text=folder;
            };
            body.Children.Add(Text(title));
            body.Children.Add(Row(input,browse));
            return input;
        }
        var settings=PathField("Settings and logs");
        var training=PathField("Training models");
        var packages=PathField("OCR packages");
        var cacheFolder=PathField("OCR cache");
        void Fill(DataFolders paths)
        {
            settings.Text=paths.Settings;
            training.Text=paths.Models;
            packages.Text=paths.Packages;
            cacheFolder.Text=paths.Cache;
        }
        static string Read(TextBox field)
        {
            string path=field.Text?.Trim() ?? "";
            if(!Path.IsPathFullyQualified(path)) throw new IOException("Enter full folder paths.");
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        Fill(DataFolders.Current);
        var apply=Btn("Apply");
        body.Children.Add(Row(Btn("PORTABLE",()=>Fill(DataFolders.Portable)),Btn("DEFAULT",()=>Fill(DataFolders.Default)),apply));
        body.Children.Add(status);
        bool moving=false;
        owner.Closing+=(_,e)=>{ if(moving) e.Cancel=true; };
        apply.Click+=async (_,_)=>{
            try
            {
                var paths=new DataFolders(Read(settings),Read(training),Read(packages),Read(cacheFolder));
                if(paths==DataFolders.Current) { status.Text="Folders are already in use."; return; }
                if(!await ConfirmEscape(owner,"Move BOQBuilder data to these folders? Close other instances first.")) return;
                moving=true;
                if(owner.Content is Control host) host.IsEnabled=false;
                status.Text="Moving data…";
                SavePreferences();
                await Task.Run(paths.Migrate);
                await engine.SyncFolders();
                RefreshModels();
                status.Text="Data moved. New folders are in use.";
            }
            catch(Exception error) { status.Text=error.Message; }
            finally { moving=false; if(owner.Content is Control content) content.IsEnabled=true; }
        };
        return body;
    }
}
