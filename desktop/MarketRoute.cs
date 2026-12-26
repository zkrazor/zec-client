using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZecClient;

// A private stream per TLS connection. The worker only accepts a pipe suffix.
internal static class MarketRoute
{
    const string Host = "api.exchange.coinbase.com";
    static readonly object Gate = new();
    static Process? worker;
    static CancellationToken ended;
    static Timer? idle;
    static long lastUse;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    static (int Id, CancellationToken Exit) Request(string suffix, CancellationToken token)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            if (worker == null || worker.HasExited)
            {
                worker?.Dispose();
                var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "zec-route.exe"), "--market")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                info.Environment.Clear();
                foreach (string key in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "LOCALAPPDATA", "APPDATA", "USERPROFILE" })
                    if (Environment.GetEnvironmentVariable(key) is string value) info.Environment[key] = value;
                info.Environment["PATH"] = Environment.SystemDirectory;
                var exited = new CancellationTokenSource();
                worker = Process.Start(info) ?? throw new IOException();
                worker.Exited += (_, _) => exited.Cancel();
                worker.EnableRaisingEvents = true;
                ended = exited.Token;
            }
            lastUse = Environment.TickCount64;
            idle ??= new Timer(CheckIdle);
            idle.Change(120000, Timeout.Infinite);
            var input = worker.StandardInput.BaseStream;
            input.Write(Encoding.ASCII.GetBytes(suffix));
            input.Flush();
            return (worker.Id, ended);
        }
    }

    static void CheckIdle(object? state)
    {
        lock (Gate)
        {
            long remaining = 120000 - (Environment.TickCount64 - lastUse);
            if (remaining > 0) idle?.Change(remaining, Timeout.Infinite);
            else Stop();
        }
    }

    internal static void Stop()
    {
        lock (Gate)
        {
            idle?.Dispose();
            idle = null;
            if (worker == null) return;
            try { worker.StandardInput.Close(); }
            catch (IOException) { }
            worker.Dispose();
            worker = null;
        }
    }

    internal static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken token)
    {
        if (context.DnsEndPoint.Host != Host || context.DnsEndPoint.Port != 443 ||
            context.InitialRequestMessage.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Unexpected price endpoint");
        string suffix = Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream("zec-market-" + suffix, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        try
        {
            var session = await Task.Run(() => Request(suffix, token), token).ConfigureAwait(false);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, session.Exit);
            wait.CancelAfter(TimeSpan.FromSeconds(10));
            await pipe.WaitForConnectionAsync(wait.Token).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) || peer != session.Id)
                throw new IOException();
            wait.CancelAfter(TimeSpan.FromSeconds(65));
            var ready = new byte[1];
            if (await pipe.ReadAsync(ready, wait.Token).ConfigureAwait(false) != 1 || ready[0] != 1)
                throw new IOException();
            return pipe;
        }
        catch (Exception ex)
        {
            pipe.Dispose();
            token.ThrowIfCancellationRequested();
            if (ex is IOException or OperationCanceledException or Win32Exception)
                throw new RouteUnavailableException();
            throw;
        }
    }
}

sealed class RouteUnavailableException : IOException
{
    internal static bool IsCause(Exception error)
    {
        for (Exception? e = error; e != null; e = e.InnerException)
            if (e is RouteUnavailableException) return true;
        return false;
    }
}
