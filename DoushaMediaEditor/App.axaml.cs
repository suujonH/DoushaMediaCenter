using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DoushaMediaCenter.Edit;

namespace DoushaMediaEditor;

public partial class App : Application
{
    public App()
    {
        Log.Start();
        Settings = new SettingsFile<EditorSettings>(EditorPaths.SettingsFile);
        Edit = new EditService(() => Settings.Value.Edit, () => Settings.Value.EffectiveWorkingDirectory);
        // Leftovers of crashed sessions.
        var work = Settings.Value.EffectiveWorkingDirectory;
        _ = Task.Run(() => EditorPaths.CleanOldSessions(work));
    }

    public static new App Current => (App)Application.Current!;

    public SettingsFile<EditorSettings> Settings { get; }

    public EditService Edit { get; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var path = desktop.Args?.FirstOrDefault(File.Exists);
            desktop.MainWindow = new DoushaMediaCenter.Views.EditWindow(path);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
