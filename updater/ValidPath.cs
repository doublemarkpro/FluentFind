using System.Collections.Generic;
using System.Linq;

namespace FluentFind;

// Shared by the downloader and the installer. Use canonical ZIP names only.
internal static class UpdatePaths
{
    internal static readonly string[] Required = [
        "FluentFind.exe", "FluentFind.dll", "FluentFind.deps.json", "FluentFind.runtimeconfig.json",
        "fluentfind-engine.exe", "fluentfind-ntfs.exe",
        "updater/FluentFind.Update.exe", "updater/FluentFind.Update.dll",
        "updater/FluentFind.Update.deps.json", "updater/FluentFind.Update.runtimeconfig.json"
    ];

    public static bool HasRequired(ISet<string> paths) => Required.All(paths.Contains);

    public static bool IsAllowed(string relativePath) => relativePath is
        "App.xbf" or "MainWindow.xbf" or "ResultRow.xbf" or "SettingsPanel.xbf" or
        "Assets/FluentFind.ico" or "Assets/Logo.png" or "PINYIN-NOTICE.txt" or
        "FluentFind.exe" or "FluentFind.dll" or "FluentFind.deps.json" or
        "FluentFind.pdb" or "FluentFind.pri" or "FluentFind.runtimeconfig.json" or
        "fluentfind-engine.exe" or "fluentfind-ntfs.exe" or
        "Microsoft.InteractiveExperiences.Projection.dll" or
        "Microsoft.Security.Authentication.OAuth.Projection.dll" or
        "Microsoft.Web.WebView2.Core.dll" or "Microsoft.Web.WebView2.Core.Projection.dll" or
        "Microsoft.Windows.ApplicationModel.Background.Projection.dll" or
        "Microsoft.Windows.ApplicationModel.Background.UniversalBGTask.dll" or
        "Microsoft.Windows.ApplicationModel.DynamicDependency.Projection.dll" or
        "Microsoft.Windows.ApplicationModel.Resources.Projection.dll" or
        "Microsoft.Windows.ApplicationModel.WindowsAppRuntime.Projection.dll" or
        "Microsoft.Windows.AppLifecycle.Projection.dll" or
        "Microsoft.Windows.AppNotifications.Builder.Projection.dll" or
        "Microsoft.Windows.AppNotifications.Projection.dll" or
        "Microsoft.Windows.BadgeNotifications.Projection.dll" or
        "Microsoft.Windows.Foundation.Projection.dll" or
        "Microsoft.Windows.Management.Deployment.Projection.dll" or
        "Microsoft.Windows.Media.Capture.Projection.dll" or
        "Microsoft.Windows.PushNotifications.Projection.dll" or
        "Microsoft.Windows.SDK.NET.dll" or
        "Microsoft.Windows.Security.AccessControl.Projection.dll" or
        "Microsoft.Windows.Storage.Pickers.Projection.dll" or
        "Microsoft.Windows.Storage.Projection.dll" or
        "Microsoft.Windows.System.Power.Projection.dll" or
        "Microsoft.Windows.System.Projection.dll" or
        "Microsoft.WindowsAppRuntime.Bootstrap.dll" or
        "Microsoft.WindowsAppRuntime.Bootstrap.Net.dll" or
        "Microsoft.WinUI.dll" or "WebView2Loader.dll" or "WinRT.Runtime.dll" or
        "updater/FluentFind.Update.exe" or "updater/FluentFind.Update.dll" or
        "updater/FluentFind.Update.deps.json" or "updater/FluentFind.Update.runtimeconfig.json" or
        "updater/FluentFind.Update.pdb";
}
