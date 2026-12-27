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
            var command = Environment.GetCommandLineArgs();
            bool login = command is [_, "--startup"];
            if (command.Length == 1 || login)
            {
                _activation = new EventWaitHandle(false, EventResetMode.AutoReset,
                    @"Local\FluentFind.Activate.1", out bool first);
                if (!first)
                {
                    // A delayed Windows logon launch must not steal focus.
                    if (!login) _activation.Set();
                    _activation.Dispose();
                    Exit();
                    return;
                }
            }
            _window = new MainWindow();
            _window.Start(login);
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
