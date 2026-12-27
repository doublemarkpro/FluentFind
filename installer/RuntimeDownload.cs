// C# 5, shared by the setup wizard and the offline verification harness.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Cache;
using System.Security.Cryptography;
using System.Threading;

internal static class RuntimeDownload
{
    internal sealed class Package
    {
        internal readonly string Kind, Label, Name, Arguments, Url, Hash;
        internal readonly int Bit, Size;

        internal Package(string kind, int bit, string label, string name, string arguments, int size, string url, string hash)
        {
            Kind = kind;
            Bit = bit;
            Label = label;
            Name = name;
            Arguments = arguments;
            Size = size;
            Url = url;
            Hash = hash;
        }
    }

    static readonly Package[] Packages = {
        new Package("vc", 1, "Microsoft Visual C++ 14.52 x64", "vc_redist.x64.exe", "/install /passive /norestart", 18863152,
            "https://download.visualstudio.microsoft.com/download/pr/c5d455ba-0384-409f-a5c4-c8faba4b0205/7ACA0477C32519E54D888102ECF02495C8C05F83D61858A73BF75958DDC29835/VC_redist.x64.exe",
            "7ACA0477C32519E54D888102ECF02495C8C05F83D61858A73BF75958DDC29835"),
        new Package("dotnet", 2, "Microsoft .NET 11.0.1 x64", "dotnet-11.exe", "/install /passive /norestart", 33044152,
            "https://builds.dotnet.microsoft.com/dotnet/Runtime/11.0.1/dotnet-runtime-11.0.1-win-x64.exe",
            "5F007D8943C9D330FB229468A91E89AAE7E56842772056FD01D306E8D52E60E6"),
        new Package("winapp", 4, "Windows App Runtime 2.7.2 x64", "WindowsAppRuntimeInstall-x64.exe", "--quiet", 125485368,
            "https://download.microsoft.com/download/5ac018bb-e41f-46bc-a070-1d2b1672caf6/WindowsAppRuntimeInstall-x64.exe",
            "868F590FB7C3D714F00DE4131B2C2B7108147FE3F52E4C6CB00A343918305F4F")
    };

    internal static Package Find(string kind)
    {
        return Array.Find(Packages, p => p.Kind == kind);
    }

    internal static IEnumerable<Package> Missing(int mask)
    {
        foreach (var package in Packages)
            if ((mask & package.Bit) != 0) yield return package;
    }

    static FileStream OpenPackage(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("安装包路径包含链接，请重新下载。");
        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    static bool Verify(Package package, string path, CancellationToken ct)
    {
        using (var file = OpenPackage(path)) return Verify(package, file, ct);
    }

    // Keep a read lock across both checks. The path is data, never script text.
    static bool Verify(Package package, FileStream file, CancellationToken ct)
    {
        using (var sha = SHA256.Create())
        {
            if (file.Length != package.Size || BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") != package.Hash)
                return false;
            ct.ThrowIfCancellationRequested();
            const string script = @"$s = Get-AuthenticodeSignature -LiteralPath $env:FF_VERIFY_FILE -ErrorAction Stop; " +
                @"if ($s.Status -eq 'Valid' -and $s.SignatureType -eq 'Authenticode' -and " +
                @"$s.SignerCertificate.Subject -match '(^|,\s*)O=Microsoft Corporation(,|$)') {exit 0}; exit 1";
            string home = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0");
            var info = new ProcessStartInfo(Path.Combine(home, "powershell.exe"),
                "-NoLogo -NoProfile -NonInteractive -Command \"" + script + "\"") {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = home };
            info.EnvironmentVariables["FF_VERIFY_FILE"] = file.Name;
            info.EnvironmentVariables["PSModulePath"] = Path.Combine(home, "Modules");
            using (var check = Process.Start(info))
            {
                for (int i = 0; i < 300 && !ct.IsCancellationRequested; ++i)
                    if (check.WaitForExit(100)) return check.ExitCode == 0;
                if (!check.HasExited) check.Kill();
                check.WaitForExit(3000);
                return false;
            }
        }
    }

    internal static bool Verify(string kind, string path)
    {
        var package = Find(kind);
        try { return package != null && Verify(package, Path.GetFullPath(path), CancellationToken.None); }
        catch (Exception) { return false; }
    }

    internal static int Download(string kind, CancellationToken cancellation)
    {
        return Download(Find(kind), cancellation, null);
    }

    internal static int Download(Package package, CancellationToken ct, IProgress<int> progress)
    {
        if (package == null || Find(package.Kind) != package) return 1;
        string dest = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, package.Name);
        string temp = dest + "." + Guid.NewGuid().ToString("N") + ".partial.exe";
        bool owned = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(dest))
            {
                if (progress != null) progress.Report(package.Size);
                bool valid = Verify(package, dest, ct);
                ct.ThrowIfCancellationRequested();
                return valid ? 0 : 1;
            }
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var request = WebRequest.CreateHttp(package.Url);
            request.AllowAutoRedirect = false;
            request.CachePolicy = new RequestCachePolicy(RequestCacheLevel.NoCacheNoStore);
            request.Timeout = request.ReadWriteTimeout = 30000;
            using (ct.Register(request.Abort))
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                ct.ThrowIfCancellationRequested();
                if (response.StatusCode != HttpStatusCode.OK ||
                    (response.ContentLength >= 0 && response.ContentLength != package.Size)) return 1;
                using (var input = response.GetResponseStream())
                using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    owned = true;
                    var buffer = new byte[65536];
                    var timer = Stopwatch.StartNew();
                    int received = 0, count;
                    while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        if ((received += count) > package.Size) return 1;
                        output.Write(buffer, 0, count);
                        if (progress != null && (timer.ElapsedMilliseconds >= 100 || received == package.Size))
                        {
                            progress.Report(received);
                            timer.Restart();
                        }
                    }
                    ct.ThrowIfCancellationRequested();
                    if (received != package.Size) return 1;
                }
            }
            ct.ThrowIfCancellationRequested();
            if (!Verify(package, temp, ct)) return ct.IsCancellationRequested ? 2 : 1;
            ct.ThrowIfCancellationRequested();
            File.Move(temp, dest);
            owned = false;
            return 0;
        }
        catch (Exception) { return ct.IsCancellationRequested ? 2 : 1; }
        finally
        {
            if (owned) try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static int Install(Package package)
    {
        if (package == null || Find(package.Kind) != package)
            throw new InvalidOperationException("无法识别选定的运行库。");
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, package.Name);
        try
        {
            // Keep the verified file locked through launch, including any UAC prompt.
            using (var file = OpenPackage(path))
            {
                if (!Verify(package, file, CancellationToken.None))
                    throw new InvalidDataException(package.Label + " 安装包校验失败，请重新下载。");
                var info = new ProcessStartInfo(path, package.Arguments) {
                    UseShellExecute = true, WorkingDirectory = Environment.SystemDirectory };
                using (var installer = Process.Start(info))
                {
                    if (installer == null) throw new InvalidOperationException("无法启动 " + package.Label + " 安装程序。");
                    installer.WaitForExit();
                    return installer.ExitCode;
                }
            }
        }
        catch (Win32Exception ex)
        {
            if (ex.NativeErrorCode == 1223) throw new InvalidOperationException("已取消 " + package.Label + " 安装授权。", ex);
            throw new InvalidOperationException("无法启动 " + package.Label + " 安装程序，请检查系统权限。", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException("没有权限读取 " + package.Label + " 安装包。", ex);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("无法读取 " + package.Label + " 安装包，请重新下载。", ex);
        }
    }
}
