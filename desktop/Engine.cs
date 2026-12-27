using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ZecClient;

// Exactly one in-flight command. The Rust process owns every approval and file.
sealed class Engine : IDisposable
{
    readonly object gate = new();
    Process? child;

    public void Open()
    {
        lock (gate)
        {
            if (child != null) throw new InvalidOperationException();
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "zec-lab.exe"))
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            info.Environment["RAYON_NUM_THREADS"] = "4";
            info.Environment["PATH"] = Environment.SystemDirectory;
            child = Process.Start(info) ?? throw new IOException();
        }
    }

    public async Task<JsonElement> Run(string line, Action<string> progress)
    {
        Process? proc;
        lock (gate) { proc = child; }
        if (proc == null || proc.HasExited || line.Contains('\r') || line.Contains('\n'))
            throw new IOException();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await proc.StandardInput.WriteLineAsync(line);
        await proc.StandardInput.FlushAsync();
        for (int i = 0; i < 6; i++)
        {
            var text = await Inspector.ReadLineBoundedAsync(proc.StandardOutput.BaseStream, 65536, limit.Token)
                ?? throw new IOException();
            using var doc = JsonDocument.Parse(text);
            var item = doc.RootElement;
            if (item.GetProperty("event").GetString() != "progress") return item.Clone();
            progress(item.GetProperty("stage").GetString()!);
        }
        throw new IOException();
    }

    public void Dispose()
    {
        Process? proc;
        lock (gate)
        {
            proc = child;
            child = null;
        }
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
            {
                try { proc.StandardInput.Close(); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
                if (!proc.WaitForExit(200)) Inspector.SafeKill(proc);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Win32Exception or ObjectDisposedException) { }
        finally { proc.Dispose(); }
    }
}
