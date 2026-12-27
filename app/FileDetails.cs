using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FluentFind;

internal readonly record struct FileDetails(string Created, string Accessed, string Attributes);

internal static class FileDetailLoader
{
    static readonly FileDetails Missing = new("—", "—", "—");
    readonly record struct Request(string Path, CancellationToken Token, TaskCompletionSource<FileDetails> Result);
    static readonly Channel<Request> Pending = Channel.CreateBounded<Request>(
        new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest },
        static dropped => dropped.Result.TrySetResult(Missing));

    // A native metadata query can block on a slow volume. Limit the number
    // in flight, with no worker threads occupied while the queue is empty.
    static FileDetailLoader()
    {
        for (int i = 0; i < 2; i++) _ = Task.Run(ConsumeAsync);
    }

    public static Task<FileDetails> ReadAsync(string fullPath, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<FileDetails>(token);
        if (string.IsNullOrEmpty(fullPath) || !Path.IsPathFullyQualified(fullPath) || fullPath.Contains('\0'))
            return Task.FromResult(Missing);
        var result = new TaskCompletionSource<FileDetails>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending.Writer.TryWrite(new(fullPath, token, result));
        // Let a recycled row stop waiting even if the native call has started.
        return result.Task.WaitAsync(token);
    }

    static async Task ConsumeAsync()
    {
        await foreach (var request in Pending.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (request.Token.IsCancellationRequested)
            {
                request.Result.TrySetCanceled(request.Token);
                continue;
            }
            var details = Missing;
            string path = request.Path;
            if (path.Length >= 248 && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                path = path.Replace('/', '\\');
                path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
            }
            if (GetFileAttributesExW(path, 0, out var data))
                details = new(Date(data.Created), Date(data.Accessed), Format(data.Attributes));
            request.Result.TrySetResult(details);
        }
    }

    // WIN32_FILE_ATTRIBUTE_DATA contains three FILETIMEs, each aligned
    // like a pair of DWORDs even in a 64-bit process.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct AttributeData
    {
        public FileAttributes Attributes;
        public long Created, Accessed, Written;
        public uint SizeHigh, SizeLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool GetFileAttributesExW(string path, int level, out AttributeData data);

    static string Date(long time)
    {
        try { return time > 0 ? DateTime.FromFileTime(time).ToString("yyyy/MM/dd  HH:mm") : "—"; }
        catch (ArgumentOutOfRangeException) { return "—"; }
    }

    static readonly (FileAttributes Flag, char Letter)[] Flags =
    [
        (FileAttributes.Directory, 'D'), (FileAttributes.ReadOnly, 'R'), (FileAttributes.Hidden, 'H'),
        (FileAttributes.System, 'S'), (FileAttributes.Archive, 'A'), (FileAttributes.ReparsePoint, 'L'),
        (FileAttributes.Compressed, 'C'), (FileAttributes.Encrypted, 'E'), (FileAttributes.Temporary, 'T'),
        (FileAttributes.Offline, 'O'), (FileAttributes.NotContentIndexed, 'I'), (FileAttributes.SparseFile, 'P'),
        (FileAttributes.IntegrityStream, 'V'), (FileAttributes.NoScrubData, 'X')
    ];

    static string Format(FileAttributes attributes)
    {
        if (attributes == FileAttributes.Archive) return "A";
        if (attributes == FileAttributes.Directory) return "D";
        Span<char> letters = stackalloc char[Flags.Length];
        int count = 0;
        foreach (var (flag, letter) in Flags)
            if ((attributes & flag) != 0) letters[count++] = letter;
        return count == 0 ? "N" : new string(letters[..count]);
    }
}
