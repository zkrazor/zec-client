using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ZecClient;

static class Inspector
{
    internal static async Task<string?> ReadLineBoundedAsync(Stream stream, int maxBytes, CancellationToken token)
    {
        var buf = new byte[maxBytes + 2];
        var one = new byte[1];
        int count = 0;
        while (true)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), token).ConfigureAwait(false);
            if (n == 0)
            {
                if (count > maxBytes) throw new InvalidDataException("Worker output exceeded limit.");
                return count == 0 ? null : Encoding.UTF8.GetString(buf, 0, count);
            }
            byte b = one[0];
            if (b == (byte)'\n')
            {
                if (count > 0 && buf[count - 1] == (byte)'\r') count--;
                if (count > maxBytes) throw new InvalidDataException("Worker output exceeded limit.");
                return Encoding.UTF8.GetString(buf, 0, count);
            }
            if (count >= maxBytes + 1) throw new InvalidDataException("Worker output exceeded limit.");
            buf[count++] = b;
        }
    }

    internal static void SafeKill(Process? process, bool entireTree = false)
    {
        if (process == null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireTree);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException or NotSupportedException) { }
    }

    // A one-shot executable with no wallet or signing dependency. Arguments never contain input data.
    internal static async Task<JsonElement> Ask(object request, CancellationToken token)
    {
        var info=new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"zec-inspect.exe")) {
            UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true,
            CreateNoWindow=true, WorkingDirectory=AppContext.BaseDirectory
        };
        info.Environment.Clear();
        info.Environment["SystemRoot"]=Environment.GetEnvironmentVariable("SystemRoot")!;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        using var child=Process.Start(info) ?? throw new IOException();
        try
        {
            var input=JsonSerializer.SerializeToUtf8Bytes(request);
            if(input.Length>32768) throw new InvalidDataException();
            await child.StandardInput.BaseStream.WriteAsync(input,limit.Token);
            child.StandardInput.Close();
            var reply=await ReadLineBoundedAsync(child.StandardOutput.BaseStream,65536,limit.Token);
            await child.WaitForExitAsync(limit.Token);
            if(child.ExitCode!=0 || reply is null) throw new InvalidDataException();
            using var doc=JsonDocument.Parse(reply);
            if(doc.RootElement.TryGetProperty("error",out _)) throw new InvalidDataException();
            return doc.RootElement.Clone();
        }
        finally { SafeKill(child); }
    }
}
