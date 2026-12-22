using System.Windows;
using Keytile.App.Services;

namespace Keytile.App;

public partial class App : Application
{
    private readonly SingleInstanceService? _singleInstance;
    private readonly DiagnosticsService? _diagnostics;
    private readonly bool _startMinimized;
    private AppController? _controller;

    public App()
    {
    }

    public App(SingleInstanceService singleInstance, DiagnosticsService diagnostics, bool startMinimized)
    {
        _singleInstance = singleInstance;
        _diagnostics = diagnostics;
        _startMinimized = startMinimized;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (_singleInstance is null || _diagnostics is null)
            return;

        DispatcherUnhandledException += (_, args) =>
        {
            _diagnostics.Error("App", "Unhandled UI exception.", args.Exception);
            _controller?.ConfigService.FlushSync();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                _diagnostics.Error("App", "Unhandled domain exception.", ex);
            _controller?.ConfigService.FlushSync();
        };

        _controller = new AppController(_singleInstance, _diagnostics, Dispatcher);
        _controller.Start(_startMinimized);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _controller?.ConfigService.FlushSync();
        _controller?.Dispose();
        _controller = null;
        base.OnExit(e);
    }
}
