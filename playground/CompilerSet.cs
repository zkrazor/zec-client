using Microsoft.Win32.SafeHandles;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace ZecPlayground;

internal sealed class CompilerSet : IDisposable
{
    private readonly string root;
    private readonly string leafName;
    private readonly FileSystemWatcher? parentWatcher;
    private readonly FileSystemWatcher tree;
    private readonly FileSystemWatcher content;
    private readonly CancellationTokenSource changed = new();
    private readonly Dictionary<string, byte[]> verifiedBinaries = new(StringComparer.OrdinalIgnoreCase);
    private string canonicalRoot = "";
    internal CancellationToken Changed => changed.Token;
    internal string Digest { get; } = Assembly.GetExecutingAssembly()
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == "CompilerDigest").Value ?? "";
    internal string Compiler(bool lean) => Path.Combine(root, "bin", lean ? "lean.exe" : "rattlec.exe");

    internal CompilerSet() : this(Path.Combine(AppContext.BaseDirectory, "runtime")) { }

    internal CompilerSet(string directory)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        leafName = Path.GetFileName(root);
        string? parentDir = Path.GetDirectoryName(root);
        if (!string.IsNullOrEmpty(parentDir) && !string.IsNullOrEmpty(leafName))
        {
            parentWatcher = new(parentDir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.Security
            };
            bool MatchesRoot(string? name) => string.Equals(name, leafName, StringComparison.OrdinalIgnoreCase);
            parentWatcher.Renamed += (_, e) => { if (MatchesRoot(e.OldName) || MatchesRoot(e.Name)) Invalidate(); };
            parentWatcher.Deleted += (_, e) => { if (MatchesRoot(e.Name)) Invalidate(); };
            parentWatcher.Created += (_, e) => { if (MatchesRoot(e.Name)) Invalidate(); };
            parentWatcher.Changed += (_, e) => { if (MatchesRoot(e.Name)) Invalidate(); };
            parentWatcher.Error += (_, _) => Invalidate();
            parentWatcher.EnableRaisingEvents = true;
        }
        tree = new(root) {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Security
        };
        tree.Changed += (_, _) => Invalidate();
        tree.Created += (_, _) => Invalidate();
        tree.Deleted += (_, _) => Invalidate();
        tree.Renamed += (_, _) => Invalidate();
        tree.Error += (_, _) => Invalidate();
        tree.EnableRaisingEvents = true;
        // Windows can finish applying directory timestamps after a tree has been published.
        // Keep file writes separate from names and permissions, which always invalidate.
        content = new(root) {
            IncludeSubdirectories = true, InternalBufferSize = 65536,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size
        };
        content.Changed += (_, e) =>
        {
            try
            {
                var kind = File.GetAttributes(e.FullPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint);
                if (kind == FileAttributes.Directory) return;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Invalidate();
        };
        content.Error += (_, _) => Invalidate();
        content.EnableRaisingEvents = true;
    }

    private void Invalidate()
    {
        try { changed.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        uint count = Native.GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (count == 0) throw new InvalidDataException("Could not verify canonical tool path.");
        if (count >= buffer.Length)
        {
            buffer = new char[count + 1];
            count = Native.GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (count == 0 || count >= buffer.Length)
                throw new InvalidDataException("Could not verify canonical tool path.");
        }
        return new string(buffer, 0, (int)count);
    }

    private static string ResolveDirectoryPath(string dir)
    {
        // FILE_READ_ATTRIBUTES (0x80), FILE_SHARE_READ|WRITE|DELETE (7), OPEN_EXISTING (3), FILE_FLAG_BACKUP_SEMANTICS (0x02000000)
        using var handle = Native.CreateFileW(dir, 0x80, 7, 0, 3, 0x02000000, 0);
        if (handle.IsInvalid) throw new InvalidDataException("Toolchain directory unavailable.");
        return Path.TrimEndingDirectorySeparator(FinalPath(handle));
    }

    private void CheckHandleInsideRoot(SafeFileHandle handle, string relativePath)
    {
        string actual = FinalPath(handle);
        string expected = canonicalRoot + "\\" + relativePath.Replace('/', '\\');
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Linked or redirected toolchain file detected.");
    }

    private IEnumerable<string> Files(DirectoryInfo parent)
    {
        if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linked tool directories are forbidden.");
        foreach (var entry in parent.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked tools are forbidden.");
            if (entry is DirectoryInfo dir)
            {
                foreach (var child in Files(dir)) yield return child;
            }
            else yield return Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
        }
    }

    // Match the build-time path and content digest. Only check once per editor session.
    internal void Verify(CancellationToken stop)
    {
        canonicalRoot = ResolveDirectoryPath(root);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var paths = Files(new DirectoryInfo(root)).Order(StringComparer.Ordinal).ToArray();
        var hashes = new byte[paths.Length][];
        using var token = CancellationTokenSource.CreateLinkedTokenSource(stop, Changed);
        var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token.Token };
        Parallel.For(0, paths.Length, options, i =>
        {
            using var file = new FileStream(Path.Combine(root, paths[i]), FileMode.Open, FileAccess.Read, FileShare.Read);
            CheckHandleInsideRoot(file.SafeFileHandle, paths[i]);
            hashes[i] = SHA256.HashData(file);
        });
        verifiedBinaries.Clear();
        for (int i = 0; i < paths.Length; i++)
        {
            digest.AppendData(Encoding.UTF8.GetBytes(paths[i] + "\0"));
            digest.AppendData(hashes[i]);
            if (paths[i].StartsWith("bin/", StringComparison.OrdinalIgnoreCase) &&
                paths[i].EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                verifiedBinaries[paths[i]] = hashes[i];
        }
        if (!Convert.ToHexString(digest.GetHashAndReset()).Equals(Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Toolchain changed. Rebuild the playground.");
        Changed.ThrowIfCancellationRequested();
        Verified = true;
    }

    // Re-verify and hold a read-only share lock on the compiler binary across CreateProcessW.
    internal FileStream PinVerifiedExecutable(bool lean)
    {
        if (!Verified) throw new InvalidOperationException("Check the toolchain first.");
        Changed.ThrowIfCancellationRequested();
        string relative = lean ? "bin/lean.exe" : "bin/rattlec.exe";
        if (!verifiedBinaries.TryGetValue(relative, out var expectedHash))
            throw new InvalidDataException("Missing verified compiler digest.");
        var stream = new FileStream(Compiler(lean), FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            CheckHandleInsideRoot(stream.SafeFileHandle, relative);
            var actual = SHA256.HashData(stream);
            if (!actual.AsSpan().SequenceEqual(expectedHash))
                throw new InvalidDataException("Toolchain changed. Rebuild the playground.");
            Changed.ThrowIfCancellationRequested();
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal bool Verified { get; private set; }

    public void Dispose()
    {
        parentWatcher?.Dispose();
        tree.Dispose();
        content.Dispose();
        changed.Cancel();
        changed.Dispose();
    }
}
