using LibVLCSharp.Shared;
using System.Windows;

namespace MultiCamDesktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        Core.Initialize();
        base.OnStartup(e);
    }
}
