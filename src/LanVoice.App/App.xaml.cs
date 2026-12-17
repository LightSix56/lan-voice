using System.Windows;
using LanVoice.App.Controls;

namespace LanVoice.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DesktopShortcut.EnsureCreated();
    }
}
