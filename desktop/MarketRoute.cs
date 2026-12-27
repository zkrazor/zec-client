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
    static CancellationTokenSource? exitSource;
    static SafeFileHandle? job;
    static Timer? idle;
    static long lastUse;

    [StructLayout(LayoutKind.Sequential)]
    struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinSet, MaxSet;
        public uint Processes;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Other, BytesRead, BytesWritten, BytesOther;
        public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    static SafeFileHandle? AttachJob(Process proc)
    {
        var handle = CreateJobObjectW(0, null);
        if (handle.IsInvalid) { handle.Dispose(); return null; }
        var limits = new JobLimits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf<JobLimits>()) ||
            !AssignProcessToJobObject(handle, proc.Handle))
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    static (int Id, CancellationToken Exit) EnsureWorker(CancellationToken token)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            bool dead = worker == null;
            if (!dead)
            {
                try { dead = worker!.HasExited; }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException) { dead = true; }
            }
            if (dead)
            {
                DisposeWorkerLocked();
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
                var started = Process.Start(info) ?? throw new IOException();
                var startedJob = AttachJob(started);
                started.Exited += (_, _) =>
                {
                    try { exited.Cancel(); }
                    catch (ObjectDisposedException) { }
                };
                started.EnableRaisingEvents = true;
                worker = started;
                exitSource = exited;
                job = startedJob;
            }
            lastUse = Environment.TickCount64;
            idle ??= new Timer(CheckIdle);
            idle.Change(120000, Timeout.Infinite);
            return (worker!.Id, exitSource!.Token);
        }
    }

    static void SendSuffix(int expectedPid, string suffix, CancellationToken token)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            if (worker == null || worker.Id != expectedPid) throw new IOException();
            lastUse = Environment.TickCount64;
            idle?.Change(120000, Timeout.Infinite);
            var input = worker.StandardInput.BaseStream;
            input.Write(Encoding.ASCII.GetBytes(suffix));
            input.Flush();
        }
    }

    static void DisposeWorkerLocked()
    {
        var proc = worker;
        var cts = exitSource;
        var procJob = job;
        worker = null;
        exitSource = null;
        job = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        if (proc != null)
        {
            try { proc.StandardInput.Close(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
            try
            {
                if (!proc.HasExited && !proc.WaitForExit(500))
                    Inspector.SafeKill(proc, entireTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException) { }
            finally { proc.Dispose(); }
        }
        procJob?.Dispose();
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
            DisposeWorkerLocked();
        }
    }

    internal static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken token)
    {
        if (context.DnsEndPoint.Host != Host || context.DnsEndPoint.Port != 443 ||
            context.InitialRequestMessage.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Unexpected price endpoint");
        // Ensure the worker exists before exposing a named pipe; retry once on peer PID mismatch.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var session = await Task.Run(() => EnsureWorker(token), token).ConfigureAwait(false);
            string suffix = Guid.NewGuid().ToString("N");
            var pipe = new NamedPipeServerStream("zec-market-" + suffix, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
            try
            {
                await Task.Run(() => SendSuffix(session.Id, suffix, token), token).ConfigureAwait(false);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, session.Exit);
                wait.CancelAfter(TimeSpan.FromSeconds(10));
                await pipe.WaitForConnectionAsync(wait.Token).ConfigureAwait(false);
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint peer) || peer != session.Id)
                {
                    pipe.Dispose();
                    if (attempt == 0) continue;
                    throw new IOException();
                }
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
                if (ex is IOException or OperationCanceledException or Win32Exception or ObjectDisposedException)
                    throw new RouteUnavailableException();
                throw;
            }
        }
        throw new RouteUnavailableException();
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
