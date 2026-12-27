// Runs with the Windows .NET Framework compiler (C# 5), even before WinUI is installed.
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

internal sealed class Wizard
{
    [STAThread]
    static int Main(string[] args)
    {
        int kib;
        if (args.Length != 5 || (args[0] != "install" && args[0] != "uninstall") ||
            !int.TryParse(args[4], out kib) || !File.Exists(args[1])) return 1;
        try
        {
            var wizard = new Wizard(args[0] == "uninstall", args[1], args[2], args[3], kib);
            wizard.window.ShowDialog();
            return wizard.exitCode;
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法打开安装向导。\n" + ex.GetBaseException().Message, "FluentFind", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    static T Load<T>(string name)
    {
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            return (T)XamlReader.Load(stream);
    }

    readonly Window window = Load<Window>("Wizard.xaml");
    readonly string engine;
    readonly bool uninstall, repair;
    readonly TextBox location;
    readonly Button primary, secondary;
    readonly CheckBox shortcut;
    readonly ProgressBar meter;
    readonly long required;
    int exitCode = 2, revision, missing;
    bool dark, closed, locked;
    bool reboot = false;
    string directory;
    CancellationTokenSource download;
    FolderPicker folders;
    Action primaryAction, secondaryAction;

    T Ui<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }
    void Text(string name, string value) { Ui<TextBlock>(name).Text = value; }

    internal Wizard(bool remove, string worker, string path, string version, int kib)
    {
        engine = worker;
        uninstall = remove;
        required = kib * 1024L;
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        directory = path;
        location = Ui<TextBox>("Location");
        primary = Ui<Button>("Primary");
        secondary = Ui<Button>("Secondary");
        shortcut = Ui<CheckBox>("Shortcut");
        meter = Ui<ProgressBar>("Meter");
#if TEST_BUILD
        const string key = @"Software\FluentFindSetupTests\Uninstall";
#else
        const string key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\FluentFind";
#endif
        repair = !remove && Registry.GetValue(@"HKEY_CURRENT_USER\" + key, "InstallLocation", null) != null;
        window.Title = (remove ? "卸载" : repair ? "更新或修复" : "安装") + " FluentFind";
        Text("Version", "v" + version);
        Text("Space", "所需空间  " + Size(required));
        Ui<ContentControl>("Art").Content = Load<Canvas>("Artwork.xaml");
        location.Text = path.StartsWith(local + "\\", StringComparison.OrdinalIgnoreCase) ?
            "%LOCALAPPDATA%" + path.Substring(local.Length) : path;
        location.IsReadOnly = repair;
        if (repair)
        {
            Text("LocationTitle", "更新或修复现有安装");
            Ui<Button>("Browse").Visibility = Visibility.Collapsed;
        }
        location.ToolTip = path;
        location.TextChanged += delegate { Check(true); };
        Ui<Button>("Browse").Click += delegate { Browse(); };
        Ui<Button>("Theme").Click += delegate { Theme(!dark); };
        Ui<Button>("Minimize").Click += delegate { window.WindowState = WindowState.Minimized; };
        Ui<Button>("Dismiss").Click += delegate { window.Close(); };
        Ui<Grid>("Banner").MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) {
            if (e.LeftButton == MouseButtonState.Pressed) window.DragMove();
        };
        Ui<TextBlock>("FolderTitle").MouseLeftButtonDown += delegate { window.DragMove(); };
        primary.Click += delegate { if (primaryAction != null) primaryAction(); };
        secondary.Click += delegate { if (secondaryAction != null) secondaryAction(); };
        window.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            if (secondaryAction != null) secondaryAction();
            else window.Close();
        };
        window.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
            e.Cancel = locked || download != null;
            if (download != null) Cancel();
        };
        window.Closed += delegate { closed = true; };
        var area = SystemParameters.WorkArea;
        var frame = Ui<Viewbox>("Frame");
        frame.MaxWidth = Math.Max(300, area.Width - 24);
        frame.MaxHeight = Math.Max(240, area.Height - 24);
        window.SourceInitialized += delegate { SetTextScale(); };
        window.DpiChanged += delegate { SetTextScale(); };
        Theme(object.Equals(0, Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                                                "AppsUseLightTheme", 1)));
        window.Loaded += delegate { Home(); };
    }

    void SetTextScale()
    {
        TextOptions.SetTextFormattingMode(window, VisualTreeHelper.GetDpi(window).PixelsPerDip >= 1.5
            ? TextFormattingMode.Ideal : TextFormattingMode.Display);
    }

    void Browse()
    {
        ++revision;
        if (folders == null)
            folders = new FolderPicker(window, path => {
                if (path != null)
                {
                    location.Text = path;
                    location.CaretIndex = path.Length;
                    location.ScrollToEnd();
                }
                Home();
            }, (text, ready) => {
                Status(text, "Muted");
                primary.IsEnabled = ready;
            });
        Page("Picker");
        Actions("选择此位置", () => folders.Finish(true), "取消", () => folders.Finish(false));
        folders.Show(directory);
    }

    void Theme(bool night)
    {
        dark = night;
        Brush("Surface", "#FFFFFF", "#152033");
        Brush("Ink", "#122142", "#F2F7FF");
        Brush("Muted", "#52627B", "#B7C6DD");
        Brush("Line", "#DBE3EE", "#36485F");
        Brush("Field", "#F8FAFD", "#111C2E");
        Brush("Neutral", "#FFFFFF", "#25354B");
        Brush("Foot", "#F7F9FC", "#111B2C");
        Brush("Accent", "#1765E6", "#246CEA");
        Brush("Link", "#1464DA", "#88C4FF");
        Brush("Good", "#098261", "#54DAB1");
        Brush("Warn", "#BC4923", "#FFBA8C");
        Ui<Grid>("Sky").Opacity = night ? .18 : 1;
        var switcher = Ui<Button>("Theme");
        switcher.Content = night ? "\uE706" : "\uE708";
        switcher.ToolTip = night ? "切换到浅色" : "切换到深色";
        AutomationProperties.SetName(switcher, (string)switcher.ToolTip);
    }

    void Brush(string key, string light, string night)
    {
        window.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
    }

    static string Size(long bytes) { return (bytes / 1048576.0).ToString("F1") + " MiB"; }

    void Status(string text, string tone)
    {
        Text("Status", text);
        var icon = Ui<TextBlock>("StatusIcon");
        icon.SetResourceReference(TextBlock.ForegroundProperty, tone);
        icon.Text = tone == "Good" ? "\uE930" : tone == "Warn" ? "\uE7BA" :
                    tone == "Link" ? "\uE896" : "\uE946";
        icon.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void Page(string name)
    {
        foreach (var item in new[] { "Options", "Consent", "Progress", "Message" })
        {
            var panel = Ui<StackPanel>(item);
            panel.Visibility = item == name ? Visibility.Visible : Visibility.Collapsed;
            if (item == name && SystemParameters.ClientAreaAnimation)
                panel.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.45, 1, TimeSpan.FromMilliseconds(150)));
        }
    }

    void Actions(string label, Action action, string other = null, Action alternative = null, string glyph = null)
    {
        primaryAction = action;
        secondaryAction = alternative;
        primary.Visibility = label == null ? Visibility.Collapsed : Visibility.Visible;
        primary.IsEnabled = action != null;
        AutomationProperties.SetName(primary, label ?? "");
        Text("PrimaryText", label);
        Text("ActionIcon", glyph);
        Ui<TextBlock>("ActionIcon").Visibility = glyph == null ? Visibility.Collapsed : Visibility.Visible;
        secondary.Visibility = other == null ? Visibility.Collapsed : Visibility.Visible;
        secondary.Content = other;
        secondary.IsEnabled = alternative != null;
    }

    void Home()
    {
        if (uninstall)
        {
            Page("Message");
            Text("MessageTitle", "卸载 FluentFind？");
            Text("MessageText", "将移除应用、快捷方式和此安装对应的开机启动项。\n个人设置、索引缓存和共享运行库会保留。");
            Status("请先从系统托盘退出 FluentFind", "Muted");
            Actions("确认卸载", Apply, "取消", window.Close);
            primary.IsDefault = false;
            primary.Background = new SolidColorBrush(Color.FromRgb(195, 51, 66));
            primary.BorderBrush = primary.Background;
            secondary.Focus();
            return;
        }
        Page("Options");
        Check(false);
    }

    // Only a full, local Windows path can become the last, unquoted NSIS /D= argument.
    internal static string ResolveDirectory(string input)
    {
        string path = Environment.ExpandEnvironmentVariables(input.Trim());
        if (path.Length < 3 || path[1] != ':' || !char.IsLetter(path[0]) || path[2] != '\\' ||
            path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || path.IndexOfAny(new[] { '/', '*', '?', ':' }, 2) >= 0)
            throw new InvalidOperationException("请输入完整的本地安装路径。");
        path = Path.GetFullPath(path).TrimEnd('\\');
        if (path.Length <= 2) throw new InvalidOperationException("请选择文件夹，不能直接安装到磁盘根目录。");
        if (path.Length > 160) throw new InvalidOperationException(ErrorText(22));
        if (File.Exists(path)) throw new InvalidOperationException("同名文件已存在，请选择其他文件夹。");
        return path;
    }

    // Ignore a stale check if the user edited the path while the silent probe was running.
    async void Check(bool typing)
    {
        int id = ++revision;
        string label = repair ? "更新或修复" : "立即安装";
        Status("正在检查安装环境…", "Muted");
        Actions(label, null, null, null, "\uE72A");
        if (typing) await Task.Delay(400);
        if (id != revision || closed) return;
        try
        {
            directory = ResolveDirectory(location.Text);
            location.ToolTip = directory;
            var drive = new DriveInfo(Path.GetPathRoot(directory));
            bool available = await Task.Run(() => drive.IsReady && drive.AvailableFreeSpace >= required);
            if (id != revision || closed) return;
            if (!available)
                throw new IOException("磁盘不可用或剩余空间不足，请更改安装位置。");
            int code = await Run("/S /PROBE /D=" + directory);
            if (id != revision || closed) return;
            if (code < 10 || code > 17) throw new InvalidOperationException(ErrorText(code));
            missing = code - 10;
            if (missing == 0)
            {
                Status("运行环境已就绪", "Good");
                Actions(label, Apply, null, null, "\uE72A");
            }
            else
            {
                var list = RuntimeDownload.Missing(missing);
                Status("需补装 " + list.Count() + " 项运行库，约 " + Size(list.Sum(p => p.Size)), "Link");
                Actions("查看组件", Consent, null, null, "\uE72A");
            }
        }
        catch (Exception e)
        {
            if (id != revision || closed) return;
            Status(e is ArgumentException || e is NotSupportedException ? "安装路径无效，请检查后重试。" : e.Message, "Warn");
            Actions("重新检查", Home, null, null, "\uE72C");
        }
    }

    void Consent()
    {
        Page("Consent");
        var list = RuntimeDownload.Missing(missing);
        Text("ConsentTitle", "下载并安装 " + list.Count() + " 项运行库？");
        Ui<ItemsControl>("Packages").ItemsSource = list.Select(p => new { Name = p.Label, Size = Size(p.Size) }).ToArray();
        Status("从微软下载约 " + Size(list.Sum(p => p.Size)), "Link");
        Actions("下载并安装", Download, "返回", Home, "\uE896");
    }

    void Work(string title, string detail, bool canCancel)
    {
        locked = !canCancel;
        Ui<Button>("Dismiss").IsEnabled = canCancel;
        Text("TaskTitle", title);
        Text("TaskDetail", detail);
        Text("Count", "");
        meter.IsIndeterminate = !canCancel;
        meter.Value = 0;
        Status(canCancel ? "下载完成后将验证微软签名" : "请稍候", "Muted");
        Actions(null, null, canCancel ? "取消下载" : null, canCancel ? (Action)Cancel : null);
        Page("Progress");
    }

    void Cancel()
    {
        if (download == null) return;
        download.Cancel();
        Text("TaskTitle", "正在取消下载…");
        Actions(null, null, "正在取消", null);
    }

    async void Download()
    {
        // Obtain consent for any newly required component. Skip components now present.
        using (var source = new CancellationTokenSource())
        {
            download = source;
            try
            {
                Work("准备下载", "正在确认所需运行库…", true);
                int code = await Run("/S /PROBE /D=" + directory);
                source.Token.ThrowIfCancellationRequested();
                if (code < 10 || code > 17) throw new InvalidOperationException(ErrorText(code));
                int current = code - 10;
                if ((current & ~missing) != 0)
                {
                    missing = current;
                    Consent();
                    return;
                }
                var list = RuntimeDownload.Missing(current).ToArray();
                int total = list.Sum(p => p.Size), completed = 0;
                foreach (var item in list)
                {
                    Text("TaskTitle", "正在下载运行库");
                    Text("TaskDetail", item.Label);
                    int before = completed;
                    IProgress<int> progress = new Progress<int>(count => {
                        if (download != source || source.IsCancellationRequested || before != completed) return;
                        double percent = 100.0 * (before + count) / total;
                        meter.Value = percent;
                        Text("Count", Size(before + count) + " / " + Size(total) + "     " + (int)percent + "%");
                        if (count == item.Size) Text("TaskTitle", "正在校验文件和微软数字签名");
                    });
                    progress.Report(0);
#if TEST_BUILD
                    // Isolated wizard tests never install shared components.
                    for (int i = 1; i <= 40; ++i)
                    {
                        await Task.Delay(80, source.Token);
                        progress.Report((int)(item.Size * (long)i / 40));
                    }
#else
                    int result = await Task.Run(() => RuntimeDownload.Download(item, source.Token, progress));
                    source.Token.ThrowIfCancellationRequested();
                    if (result != 0)
                        throw new IOException(item.Label + " 下载或验证失败。请检查网络和可用空间后重试，也可以手动安装该运行库。");
#endif
                    completed += item.Size;
                }
                source.Token.ThrowIfCancellationRequested();
                download = null;
#if TEST_BUILD
                if (current != 0) { Home(); return; }
#else
                // Begin changing the system only after *all* packages have passed verification.
                foreach (var item in list)
                {
                    Work("正在安装运行库", item.Label, false);
                    Status("请留意 Windows 授权提示", "Muted");
                    int result = await Task.Run(() => RuntimeDownload.Install(item));
                    if (result == 3010) reboot = true;
                    else if (result != 0) throw new InvalidOperationException(item.Label + " 安装未完成，返回码 " + result + "。");
                }
#endif
                Apply();
            }
            catch (OperationCanceledException) { Home(); }
            catch (Exception e) { Fail(e.Message); }
            finally { download = null; }
        }
    }

    Task<int> Run(string arguments)
    {
        return Task.Run(() => {
            var start = new ProcessStartInfo(engine, arguments) {
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                UseShellExecute = false, CreateNoWindow = true
            };
            using (var process = Process.Start(start))
            {
                process.WaitForExit();
                return process.ExitCode;
            }
        });
    }

    async void Apply()
    {
        try
        {
            Work(uninstall ? "正在卸载 FluentFind" : "正在安装 FluentFind",
                 uninstall ? "正在移除程序文件和快捷方式…" : "正在检查运行库并写入程序文件…", false);
            string flags = shortcut.IsChecked == true ? "/DESKTOP " : "";
            int code = await Run(uninstall ? "/S _?=" + directory : "/S " + flags + "/D=" + directory);
            if (code != 0) throw new InvalidOperationException(ErrorText(code));
            locked = false;
            exitCode = 0;
            Ui<Button>("Dismiss").IsEnabled = true;
            Page("Message");
            Text("MessageTitle", uninstall ? "已卸载 FluentFind" : "安装完成");
            Text("MessageText", uninstall ? "个人设置、索引缓存和共享运行库已保留。" :
                 reboot ? "运行库需要重启 Windows 才能生效。请重启后再打开 FluentFind。" :
                 "现在可以打开 FluentFind，也可以稍后从开始菜单启动。");
            Status(uninstall ? "卸载完成" : reboot ? "需要重启 Windows" : "FluentFind 已就绪", "Good");
            primary.SetResourceReference(Control.BackgroundProperty, "Accent");
            primary.SetResourceReference(Control.BorderBrushProperty, "Accent");
            primary.IsDefault = true;
            if (uninstall || reboot) Actions("完成", window.Close);
            else Actions("打开 FluentFind", Launch, "完成", window.Close, "\uE72A");
        }
        catch (Exception e) { Fail(e.Message); }
    }

    void Launch()
    {
#if !TEST_BUILD
        try
        {
            using (Process.Start(new ProcessStartInfo(Path.Combine(directory, "FluentFind.exe")) {
                UseShellExecute = false, WorkingDirectory = directory
            })) { }
        }
        catch (Exception)
        {
            Status("无法启动，请从开始菜单打开 FluentFind。", "Warn");
            return;
        }
#endif
        window.Close();
    }

    void Fail(string reason)
    {
        locked = false;
        exitCode = 1;
        Ui<Button>("Dismiss").IsEnabled = true;
        Page("Message");
        Text("MessageTitle", uninstall ? "卸载未完成" : "安装未完成");
        Text("MessageText", reason);
        Status("操作未完成", "Warn");
        Actions("返回", Home, "关闭", window.Close);
    }

    static string ErrorText(int code)
    {
        switch (code)
        {
            case 2: return "运行库尚未就绪，请重新检查。若刚安装了运行库，请先重启 Windows。";
            case 20: return "FluentFind 仍在运行。请右键托盘图标退出，再重新检查。";
            case 21: return "FluentFind 正在更新，请稍后重试。";
            case 22: return "安装路径过长，请选择不超过 160 个字符的路径。";
            case 23: return "更改安装位置前，请先卸载当前版本。";
            case 24: return "本机已经安装了更高版本的 FluentFind。";
            case 25: return "首次安装请选择空文件夹。若已使用便携版，请保留原目录。";
            case 26: return "开始菜单中已有同名快捷方式，请先重命名。";
            case 27: return "运行库检测失败，请检查 Windows PowerShell 和 Get-AppxPackage 是否可用。";
            case 28: return "安装记录与卸载位置不符，请检查当前用户和安装路径。";
            case 29: return "无法写入或移除文件。请检查目录权限、可用空间和程序占用。";
            default: return "操作失败，请重新运行安装程序。错误码 " + code + "。";
        }
    }
}
