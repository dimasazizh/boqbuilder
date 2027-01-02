using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Bitmap = Avalonia.Media.Imaging.Bitmap;

namespace BOQBuilder;

sealed partial class Studio
{
    sealed record ModelItem(string Id,string Name)
    {
        public string Root=>Path.Combine(Engine.ModelHome,Id);
        public string Data=>Path.Combine(Root,"model","mep.json");
        public string Draft=>Path.Combine(Root,"sources.json");
        public bool Trained=>File.Exists(Data);
        public override string ToString()=>Name+(Id=="legacy" || Trained ? "" : " (untrained)");
    }
    sealed record Sources(string Folder,string[] Files);
    static string PointerFile=>Path.Combine(Engine.ModelHome,"active.txt");
    static string ActiveId=>File.Exists(PointerFile) ? File.ReadAllText(PointerFile).Trim() : "";
    static void ActivateModel(string id)
    {
        if(ActiveId==id) return;
        if(ActiveId.Length>0 && !Guid.TryParseExact(ActiveId,"N",out _))
            throw new IOException("This folder contains an unrelated active.txt file. Choose a separate library folder.");
        string pending=PointerFile+"."+Guid.NewGuid().ToString("N");
        File.WriteAllText(pending,id);
        File.Move(pending,PointerFile,true);
    }
    static IEnumerable<ModelItem> Models()
    {
        if(!Directory.Exists(Engine.ModelHome)) yield break;
        foreach(var dir in new DirectoryInfo(Engine.ModelHome).EnumerateDirectories().OrderByDescending(d=>d.CreationTimeUtc))
        {
            if(!Guid.TryParseExact(dir.Name,"N",out _) || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            string label=Path.Combine(dir.FullName,"name.txt");
            var model=new ModelItem(dir.Name,File.Exists(label) ? File.ReadAllText(label).Trim() : $"{dir.CreationTime:g} · {dir.Name[..8]}");
            if(model.Trained || File.Exists(model.Draft)) yield return model;
        }
    }

    readonly ComboBox cadModels=new(){Width=206,PlaceholderText="Select a model"};
    bool refreshingModels,legacyAvailable;
    List<ModelItem> TracingModels()
    {
        var available=Models().Where(m=>m.Trained).ToList();
        if(legacyAvailable) available.Add(new ModelItem("legacy","Legacy tower model"));
        return available;
    }
    void RefreshModels()
    {
        refreshingModels=true;
        try
        {
            var available=TracingModels();
            string id=ActiveId;
            if(id=="" && legacyAvailable) id="legacy";
            cadModels.ItemsSource=available;
            cadModels.SelectedItem=available.FirstOrDefault(m=>m.Id==id);
        }
        catch(Exception error) { Tell(error.Message); }
        finally { refreshingModels=false; }
    }
    ComboBox ModelPicker()
    {
        RefreshModels();
        cadModels.SelectionChanged+=(_,_)=>{
            if(refreshingModels || cadModels.SelectedItem is not ModelItem selected) return;
            try { ActivateModel(selected.Id=="legacy" ? "" : selected.Id); Tell("Active model · "+selected.Name); }
            catch(Exception error) { Tell(error.Message); RefreshModels(); }
        };
        return cadModels;
    }

    async Task ManageModels()
    {
        var body=new StackPanel {Width=700,Spacing=9};
        var window=Dialog("Tracing Model Manager",body);
        var location=Text("");
        location.TextTrimming=TextTrimming.CharacterEllipsis;
        location.Width=440;
        var models=new ComboBox {Width=273,PlaceholderText="Add a model to start"};
        var tree=new TreeView {Height=220,SelectionMode=SelectionMode.Multiple};
        var summary=Text("");
        var message=Text("");
        foreach(var label in new[]{summary,message}) { label.TextWrapping=TextWrapping.Wrap; label.MaxHeight=68; }
        var inspect=new StackPanel {Spacing=6};
        var tabs=new TabControl {Height=285};
        tabs.Items.Add(new TabItem {Header="Source files",Content=tree});
        tabs.Items.Add(new TabItem {Header="Training and validation",Content=new ScrollViewer {Content=inspect}});
        tabs.SelectedIndex=0;
        var previews=new List<Bitmap>();
        ModelItem? current=null;
        Sources? sources=null;
        bool working=false;
        var undo=new Stack<Sources>();
        var redo=new Stack<Sources>();
        Sources? baseline=null;
        var warning=Text("");
        warning.Foreground=Brushes.DarkOrange;
        warning.FontWeight=FontWeight.SemiBold;
        warning.TextWrapping=TextWrapping.Wrap;
        var apply=Btn("Apply");
        var cancelChanges=Btn("Revert");
        var undoButton=Btn("Undo");
        var redoButton=Btn("Redo");
        var train=Btn("Train model");
        var close=Btn("Close",window.Close);
        var locationBar=new WrapPanel();
        var modelBar=new WrapPanel();
        bool Dirty()=>sources!=null && baseline!=null &&
            (sources.Folder!=baseline.Folder || !sources.Files.SequenceEqual(baseline.Files));
        void UpdateButtons()
        {
            bool dirty=Dirty();
            apply.IsEnabled=cancelChanges.IsEnabled=warning.IsVisible=dirty;
            modelBar.IsEnabled=locationBar.IsEnabled=close.IsEnabled=!dirty;
            train.IsEnabled=!dirty && sources!=null;
            undoButton.IsEnabled=undo.Count>0;
            redoButton.IsEnabled=redo.Count>0;
            warning.Text="⚠  CAUTION: Source files changed. Apply to retrain, or revert before closing.";
        }
        void Stage(Sources input)
        {
            if(sources==null) return;
            undo.Push(sources);
            redo.Clear();
            sources=input;
            DrawTree();
        }
        void Exclude(IEnumerable<string> paths)
        {
            if(sources==null) return;
            var exclude=paths.ToHashSet();
            if(exclude.Count==0) { message.Text="Select files first. Shift-click to select a range."; return; }
            Stage(sources with {Files=sources.Files.Where(f=>!exclude.Contains(f)).ToArray()});
        }
        void ClearDetails()
        {
            tree.Items.Clear();
            inspect.Children.Clear();
            foreach(var icon in previews) icon.Dispose();
            previews.Clear();
            sources=baseline=null;
            undo.Clear();
            redo.Clear();
            UpdateButtons();
            summary.Text="";
        }
        async Task ShowSelected()
        {
            ClearDetails();
            current=models.SelectedItem as ModelItem;
            if(current==null) { message.Text="Choose Add model to select a training folder."; return; }
            if(current.Trained)
            {
                var data=await engine.Ask<ModelLibrary>(new {op="library",modelId=current.Id});
                sources=new Sources(data.Folder,data.Files);
                summary.Text=data.Summary;
                var names=new ComboBox {Width=280,ItemsSource=data.Subjects,PlaceholderText="Choose a subject"};
                inspect.Children.Add(Row(names,Btn("Use this subject",()=>{
                    if(names.SelectedItem is not string name) return;
                    subject.Text=name;
                    allSystems.IsChecked=false;
                    message.Text="Trace subject set to "+name;
                })));
                foreach(var row in data.Pages) inspect.Children.Add(Text(row));
                foreach(var symbol in data.Symbols)
                {
                    using var stream=new MemoryStream(symbol.Image);
                    var icon=new Bitmap(stream);
                    previews.Add(icon);
                    inspect.Children.Add(Row(new Image {Source=icon,Width=40,Height=40},Text(symbol.Name)));
                }
            }
            else
            {
                sources=JsonSerializer.Deserialize<Sources>(await File.ReadAllTextAsync(current.Draft))
                    ?? throw new IOException("Cannot read the training folder.");
                summary.Text=sources.Folder;
            }
            baseline=sources;
            DrawTree();
        }
        void DrawTree()
        {
            if(current==null || sources==null) return;
            tree.Items.Clear();
            UpdateButtons();
            var root=new TreeViewItem {Header=current.Name,IsExpanded=true};
            tree.Items.Add(root);
            var folders=new Dictionary<string,TreeViewItem>();
            var leaves=new List<TreeViewItem>();
            int anchor=-1;
            foreach(string path in sources.Files)
            {
                var node=root;
                string prefix="";
                var parts=path.Split(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
                foreach(string part in parts.SkipLast(1))
                {
                    prefix=Path.Combine(prefix,part);
                    if(!folders.TryGetValue(prefix,out var branch))
                    {
                        folders[prefix]=branch=new TreeViewItem {Header=part,IsExpanded=true};
                        node.Items.Add(branch);
                    }
                    node=branch;
                }
                var remove=Btn("×",()=>Exclude([path]));
                remove.MinHeight=20;
                remove.Padding=new Avalonia.Thickness(5,0);
                ToolTip.SetTip(remove,"Exclude "+path);
                var label=Text(parts[^1]);
                var entry=new TreeViewItem {Header=new StackPanel {Orientation=Orientation.Horizontal,Spacing=7,
                    Children={remove,label}},Tag=path};
                int index=leaves.Count;
                leaves.Add(entry);
                label.AddHandler(InputElement.PointerPressedEvent,(_,e)=>{
                    if(!e.GetCurrentPoint(label).Properties.IsLeftButtonPressed) return;
                    if(anchor<0 || !e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { anchor=index; return; }
                    e.Handled=true;
                    var selected=tree.SelectedItems!;
                    selected.Clear();
                    for(int j=Math.Min(index,anchor);j<=Math.Max(index,anchor);j++) selected.Add(leaves[j]);
                },Avalonia.Interactivity.RoutingStrategies.Tunnel);
                ToolTip.SetTip(entry,path);
                node.Items.Add(entry);
            }
            message.Text=$"{sources.Files.Length} source files · "+(current.Id==ActiveId ? "Active model" : current.Trained ? "Trained" : "Ready to train");
        }
        async Task Reload(string? id=null)
        {
            location.Text=Engine.ModelHome;
            ToolTip.SetTip(location,location.Text);
            var items=Models().ToArray();
            models.ItemsSource=items;
            models.SelectedItem=items.FirstOrDefault(m=>m.Id==(id ?? ActiveId)) ?? items.FirstOrDefault();
            await ShowSelected();
        }
        async void Perform(Func<Task> action)
        {
            if(working) return;
            working=true;
            body.IsEnabled=false;
            try { await action(); }
            catch(Exception ex) { message.Text=ex.Message; ToolTip.SetTip(message,ex.Message); }
            finally { working=false; body.IsEnabled=true; }
        }
        async Task<string?> PickFolder(string title)
        {
            var picked=await window.StorageProvider.OpenFolderPickerAsync(new(){Title=title,AllowMultiple=false});
            return picked.FirstOrDefault()?.TryGetLocalPath();
        }
        async Task<string?> Name(string value)
        {
            var name=Field(value,330);
            var prompt=new StackPanel {Spacing=10,Children={name}};
            var dialog=Dialog("Model name",prompt);
            prompt.Children.Add(Row(Btn("Cancel",()=>dialog.Close(false)),Btn("Save",()=>dialog.Close(true))));
            if(!await dialog.ShowDialog<bool>(window)) return null;
            var result=name.Text?.Trim();
            if(string.IsNullOrWhiteSpace(result)) throw new ArgumentException("Enter a model name.");
            return result;
        }
        async Task SaveSources(ModelItem item,Sources input,bool train,bool retain=false)
        {
            if(!input.Files.Any(f=>f.EndsWith(".pdf",StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Keep at least one training PDF or remove the model.");
            if(train)
            {
                if(!await TrainModel(window,item,input.Folder,input.Files,retain)) return;
                File.Delete(item.Draft);
            }
            else File.WriteAllText(item.Draft,JsonSerializer.Serialize(input));
            await Reload(item.Id);
        }
        async Task Folder(bool add)
        {
            if(!add && current==null) return;
            string? folder=await PickFolder("Select training folder");
            if(folder==null) return;
            var files=await Task.Run(()=>Directory.EnumerateFiles(folder,"*",new EnumerationOptions {
                RecurseSubdirectories=true,IgnoreInaccessible=false,AttributesToSkip=FileAttributes.ReparsePoint})
                .Select(f=>Path.GetRelativePath(folder,f))
                .Where(f=>f.EndsWith(".pdf",StringComparison.OrdinalIgnoreCase) || f is "systems.csv" or "schedule.csv")
                .Order().ToArray());
            if(!files.Any(f=>f.EndsWith(".pdf",StringComparison.OrdinalIgnoreCase))) throw new IOException("No PDFs in this folder.");
            var item=current;
            if(add)
            {
                string? name=await Name(Path.GetFileName(folder));
                if(name==null) return;
                item=new ModelItem(Guid.NewGuid().ToString("N"),name);
                Directory.CreateDirectory(item.Root);
                File.WriteAllText(Path.Combine(item.Root,"name.txt"),name);
            }
            var input=new Sources(folder,files);
            if(add) await SaveSources(item!,input,false);
            else Stage(input);
        }
        async Task RemoveModel()
        {
            if(current==null) return;
            var prompt=new StackPanel {Spacing=10,Children={Text("Remove this model from the library? Source files stay unchanged.")}};
            var dialog=Dialog("Remove "+current.Name,prompt);
            prompt.Children.Add(Row(Btn("Cancel",()=>dialog.Close(false)),RedButton("Remove",()=>dialog.Close(true))));
            if(!await dialog.ShowDialog<bool>(window)) return;
            Directory.Move(current.Root,Path.Combine(Engine.ModelHome,"removed-"+current.Id));
            if(ActiveId==current.Id) ActivateModel("");
            await Reload();
        }
        models.SelectionChanged+=(_,_)=>Perform(ShowSelected);
        locationBar=Row(location,Btn("Library location…",()=>Perform(async ()=>{
            string? path=await PickFolder("Choose where to save and load models");
            if(path==null) return;
            await engine.SetHome(path);
            await Reload();
        })));
        body.Children.Add(locationBar);
        modelBar=Row(models,Btn("Add model",()=>Perform(()=>Folder(true))),Btn("Rename",()=>Perform(async ()=>{
            if(current==null || await Name(current.Name) is not string name) return;
            File.WriteAllText(Path.Combine(current.Root,"name.txt"),name);
            await Reload(current.Id);
        })),Btn("Remove model",()=>Perform(RemoveModel)));
        body.Children.Add(modelBar);
        body.Children.Add(summary);
        body.Children.Add(tabs);
        void Step(Stack<Sources> from,Stack<Sources> to)
        {
            if(sources==null || !from.TryPop(out var value)) return;
            to.Push(sources);
            sources=value;
            DrawTree();
        }
        undoButton.Click+=(_,_)=>Step(undo,redo);
        redoButton.Click+=(_,_)=>Step(redo,undo);
        cancelChanges.Click+=(_,_)=>{ if(baseline!=null) Stage(baseline); };
        void Retrain()=>Perform(async ()=>{
            if(current!=null && sources!=null)
                await SaveSources(current,sources,true,sources.Folder==baseline?.Folder);
        });
        apply.Click+=(_,_)=>Retrain();
        train.Click+=(_,_)=>Retrain();
        body.Children.Add(Row(Btn("Training folder…",()=>Perform(()=>Folder(false))),
            Btn("Remove selected",()=>Exclude(tree.SelectedItems!.OfType<TreeViewItem>().Select(t=>t.Tag).OfType<string>())),
            undoButton,redoButton,cancelChanges,train,apply,close));
        body.Children.Add(warning);
        body.Children.Add(message);
        window.AddHandler(InputElement.KeyDownEvent,async (_,e)=>{
            if(e.Key!=Key.Escape || working || !Dirty()) return;
            e.Handled=true;
            if(await ConfirmEscape(window,"Revert pending source changes and close the manager?") && window.IsVisible)
            {
                sources=baseline;
                window.Close();
            }
        },Avalonia.Interactivity.RoutingStrategies.Tunnel);
        window.Closing+=(_,e)=>{ if(working || Dirty()) e.Cancel=true; };
        try
        {
            working=true;
            try { await Reload(); }
            catch(Exception ex) { message.Text=ex.Message; }
            working=false;
            await window.ShowDialog(this);
        }
        finally { ClearDetails(); RefreshModels(); }
    }
}
