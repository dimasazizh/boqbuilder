using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Styling;

namespace BOQBuilder;

public class App : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            var folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"BOQBuilder");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder,"desktop-error.log"),$"{DateTimeOffset.Now:O}\n{error}");
            throw;
        }
    }

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Default;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new Studio();
        base.OnFrameworkInitializationCompleted();
    }
}
