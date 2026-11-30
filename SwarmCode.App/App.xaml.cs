namespace SwarmCode.App;

public partial class App : Application
{
    private const double MainWindowMinimumWidth = 960;
    private const double MainWindowMinimumHeight = 640;

    public App()
    {
        InitializeComponent();
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new MainPage())
        {
            Title = DesktopHost.ApplicationTitle,
            MinimumWidth = MainWindowMinimumWidth,
            MinimumHeight = MainWindowMinimumHeight,
        };
        window.Destroying += async (_, _) =>
        {
            if (DesktopHost.GetServiceProvider()?.GetService(typeof(Services.MyAppsService)) is Services.MyAppsService apps)
                await apps.Runtime.DisposeAsync();
        };
        window.Created += (_, _) =>
        {
            if (window.Handler?.PlatformView is not { } native) return;
            DesktopHost.WindowCreated?.Invoke(native);
            if (native is Microsoft.UI.Xaml.Window desktopWindow) DrainDownloadsOnClose(desktopWindow);
        };
        return window;
    }

    private static void DrainDownloadsOnClose(Microsoft.UI.Xaml.Window window)
    {
        var closing = false;
        var drained = false;
        window.AppWindow.Closing += (sender, args) =>
        {
            if (args.Cancel || drained) return;
            args.Cancel = true;
            if (closing) return;
            closing = true;
            _ = CloseAfterDownloadsAsync();
        };

        async Task CloseAfterDownloadsAsync()
        {
            await Services.DesktopPlatform.DrainDownloadsAsync().ConfigureAwait(false);
            await Services.DesktopPlatform.DrainTaskPreviewsAsync().ConfigureAwait(false);
            window.DispatcherQueue.TryEnqueue(() =>
            {
                drained = true;
                window.Close();
            });
        }
    }
}
