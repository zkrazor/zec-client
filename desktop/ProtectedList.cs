using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace ZecClient;

sealed class LocalListFullException : Exception { }

static class LocalFolders
{
    internal static string Mainnet => Environment.GetEnvironmentVariable("ZEC_MAINNET_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZecClient", "Mainnet");
}

// Reads see the previous or next complete file. Writers reopen the latest list
// under a per-file lock before making changes. No plaintext is written to disk.
sealed class ProtectedList<T>(string root, string name, byte[] purpose, int limit, Action<List<T>> validate)
{
    const int MaxBytes = 512 * 1024;
    static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 8, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    readonly string file = Path.Combine(root, name);

    static TResult RetryIo<TResult>(Func<TResult> action, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return action(); }
            catch (Exception ex) when (attempt < 6 &&
                ex is (IOException or UnauthorizedAccessException) and not (FileNotFoundException or DirectoryNotFoundException))
            {
                Thread.Sleep(20 * (attempt + 1));
            }
        }
    }

    internal List<T> Read()
    {
        if (!Path.IsPathFullyQualified(root)) throw new InvalidDataException();
        byte[] cipher;
        try
        {
            cipher = RetryIo(() =>
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length is <= 0 or > MaxBytes) throw new InvalidDataException();
                var raw = new byte[stream.Length];
                stream.ReadExactly(raw);
                return raw;
            }, CancellationToken.None);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        var bytes = ProtectedData.Unprotect(cipher, purpose, DataProtectionScope.CurrentUser);
        try
        {
            var rows = JsonSerializer.Deserialize<List<T>>(bytes, Options);
            if (rows == null || rows.Count == 0 || rows.Count > limit || rows.Exists(row => row == null))
                throw new InvalidDataException();
            validate(rows);
            return rows;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal void Change(CancellationToken token, Action<List<T>> edit)
    {
        if (!Path.IsPathFullyQualified(root)) throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(root);
        // Keep a persistent lock file so concurrent writers never collide with DeleteOnClose pending-delete.
        using var lease = RetryIo(() => new FileStream(file + ".lock", FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None, 1), token);
        var rows = Read();
        edit(rows);
        if (rows.Count > limit) throw new LocalListFullException();
        token.ThrowIfCancellationRequested();
        if (rows.Count == 0) { File.Delete(file); return; }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(rows, Options);
        byte[] cipher;
        try { cipher = ProtectedData.Protect(bytes, purpose, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (cipher.Length > MaxBytes) throw new InvalidDataException();
        var next = file + "." + Guid.NewGuid().ToString("N");
        bool moved = false;
        try
        {
            using (var stream = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(cipher);
                stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            RetryIo(() => { File.Move(next, file, true); return true; }, token);
            moved = true;
        }
        finally
        {
            if (!moved)
            {
                try { File.Delete(next); }
                catch (IOException) { }
            }
        }
    }
}
