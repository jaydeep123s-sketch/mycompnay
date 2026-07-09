using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace OverlayApp;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnMainWindowClose;

        // Make sure WPF never silently drops to the software rasterizer (e.g. after a driver
        // hiccup or RDP session). Belt-and-braces alongside the WS_EX_NOREDIRECTIONBITMAP window.
        RenderOptions.ProcessRenderMode = RenderMode.Default;
    }
}
