using Avalonia.Controls;
using Avalonia.Media;

namespace BOQBuilder;

sealed partial class Studio
{
    readonly Button fallbackButton;
    readonly List<string> fallbackReasons=new();
    TextBlock? fallbackNotice;

    void BeginGpuOperation()
    {
        fallbackReasons.Clear();
        fallbackButton.IsVisible=false;
    }

    TextBlock FallbackNotice()
    {
        fallbackNotice=Text("");
        fallbackNotice.IsVisible=false;
        fallbackNotice.TextWrapping=TextWrapping.Wrap;
        fallbackNotice.MaxHeight=100;
        fallbackNotice.TextTrimming=TextTrimming.CharacterEllipsis;
        return fallbackNotice;
    }

    void RecordFallback(string reason)
    {
        if(!fallbackReasons.Contains(reason)) fallbackReasons.Add(reason);
        fallbackButton.IsVisible=true;
        ToolTip.SetTip(fallbackButton,reason);
        if(fallbackNotice!=null)
        {
            fallbackNotice.Text=reason;
            ToolTip.SetTip(fallbackNotice,reason);
            fallbackNotice.IsVisible=true;
        }
    }

    async void ShowFallbacks()
    {
        var details=new TextBox {Width=520,Height=230,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,
            AcceptsReturn=true,Text=string.Join(Environment.NewLine+Environment.NewLine,fallbackReasons)};
        var dialog=Dialog("GPU fallback details",details);
        await dialog.ShowDialog(this);
    }
}
