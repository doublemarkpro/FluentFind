using Microsoft.UI.Xaml;
namespace FluentFind;

public partial class App : Application
{
    private MainWindow? _window;
    private EventWaitHandle? _activation;
    private RegisteredWaitHandle? _activationWait;
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Log(e.Exception);
    }

    public static void Log(Exception error)
    {
        try
        {
            var path = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluentFind");
            Directory.CreateDirectory(path);
            File.AppendAllText(Path.Join(path, "app.log"), $"{DateTime.Now:u} {error}\n");
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            if (!UpdateStage.CanStart()) { Exit(); return; }
            // Keep just one live all-disk index per desktop session. A scoped
            // --root diagnostic instance has its own independent lifetime.
            if (Environment.GetCommandLineArgs().Length == 1)
            {
                _activation = new EventWaitHandle(false, EventResetMode.AutoReset,
                    @"Local\FluentFind.Activate.1", out bool first);
                if (!first)
                {
                    _activation.Set();
                    _activation.Dispose();
                    Exit();
                    return;
                }
            }
            _window = new MainWindow();
            _window.Activate();
            if (_activation != null)
            {
                var queue = _window.DispatcherQueue;
                _activationWait = ThreadPool.RegisterWaitForSingleObject(_activation,
                    (_, _) => queue.TryEnqueue(_window.ShowSearch), null, -1, false);
                _window.Closed += (_, _) =>
                {
                    _activationWait.Unregister(null);
                    _activation.Dispose();
                };
            }
        }
        catch (Exception ex) { Log(ex); throw; }
    }
}
