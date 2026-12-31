using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Layout;
using System.Text.RegularExpressions;

namespace BOQBuilder;

sealed partial class Studio
{
    static Button RedButton(string title,Action action)
    {
        var button=Btn(title,action);
        button.Background=Brush.Parse("#862E35");
        button.Foreground=Brushes.White;
        button.FontWeight=FontWeight.SemiBold;
        return button;
    }

    async Task EditMarks(Entry? clicked,int focus=-1)
    {
        var entries=rows.SelectedItems!.OfType<Entry>().Where(e=>e.Mark!=null).ToArray();
        if(clicked!=null && !entries.Contains(clicked)) entries=[clicked];
        if(entries.Length==0) { Tell("Select a markup, or use Ctrl / Command or Shift for several rows."); return; }
        var body=new StackPanel {Spacing=6,Width=396};
        var window=Dialog($"Edit {entries.Length} markup(s)",body);
        body.Children.Add(Text("Only checked properties will change."));
        var edits=new Dictionary<int,(CheckBox Apply,TextBox Input)>();
        foreach(int id in new[]{0,6,4,9})
        {
            string[] values=entries.Select(e=>e.Cells[id]).Distinct().Take(2).ToArray();
            var input=Field(values.Length==1 && values[0]!="—" ? values[0] : "",244);
            input.Watermark=values.Length>1 ? "Mixed values" : columns[id];
            var apply=Check(columns[id]);
            apply.Width=112;
            apply.IsChecked=focus==id && values.Length==1;
            string? original=input.Text;
            input.TextChanged+=(_,_)=>{if(input.Text!=original) apply.IsChecked=true;};
            edits[id]=(apply,input);
            body.Children.Add(Row(apply,input));
        }
        var palette=Row();
        foreach(string color in new[]{"#009765","#2476D1","#8044BD","#ED790B","#DC2447","#536578","#862E35","#111111"})
        {
            var chip=Btn("",()=>{edits[9].Input.Text=color; edits[9].Apply.IsChecked=true;});
            chip.Width=23;
            chip.Background=Brush.Parse(color);
            ToolTip.SetTip(chip,color);
            palette.Children.Add(chip);
        }
        body.Children.Add(palette);
        var error=Text("");
        error.TextWrapping=TextWrapping.Wrap;
        error.Foreground=Brushes.IndianRed;
        body.Children.Add(error);
        bool Use(int id)=>edits[id].Apply.IsChecked==true;
        string Value(int id)=>edits[id].Input.Text?.Trim() ?? "";
        void Save()
        {
            if(!edits.Keys.Any(Use)) {error.Text="Choose a property to edit.";return;}
            if(Use(0) && Value(0).Length==0) {error.Text="Subject is required.";return;}
            if(new[]{0,6,4}.Any(id=>Use(id) && Value(id).Length>0 && "=+-@".Contains(Value(id)[0])))
            {error.Text="Start text with a letter or number.";return;}
            if(Use(9) && !Regex.IsMatch(Value(9),"^#[0-9a-fA-F]{6}$"))
            {error.Text="Choose a swatch or enter a color such as #2476D1.";return;}
            var changes=new List<(PageState State, Mark[] Marks)>();
            foreach(var group in entries.GroupBy(e=>e.PageIndex))
            {
                var state=Page(group.Key);
                var selected=group.Select(e=>e.Mark!).ToHashSet();
                var items=state.Marks.Select(m=>!selected.Contains(m) ? m : m with {
                    Subject=Use(0) ? Value(0) : m.Subject,
                    Code=Use(0) && Value(0)!=m.Subject ? null : m.Code,
                    Label=Use(6) ? Value(6) : m.Label,
                    Status=Use(4) ? (Value(4)=="" ? null : Value(4)) : m.Status,
                    Color=Use(9) ? Value(9).ToUpperInvariant() : m.Color
                }).ToArray();
                if(items.GroupBy(m=>(m.Subject,m.Line,Coordinates:string.Join(";",m.Coords))).Any(g=>g.Count()>1))
                {error.Text=$"Duplicate subject and geometry on page {group.Key+1}. Choose a different subject.";return;}
                if(!items.SequenceEqual(state.Marks)) changes.Add((state,items));
            }
            foreach(var change in changes) change.State.Replace(change.Marks);
            Update();
            Tell($"Updated {changes.Count} page(s). Undo is per page.");
            window.Close();
        }
        var actions=Row(Btn("Cancel",()=>window.Close()),RedButton("Apply changes",Save));
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        body.Children.Add(actions);
        window.Opened+=(_,_)=>{
            var input=edits[focus<0 ? 0 : focus].Input;
            input.Focus();
            input.SelectAll();
        };
        await window.ShowDialog(this);
    }
}
