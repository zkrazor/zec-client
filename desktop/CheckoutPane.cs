using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace ZecClient;

// Only the native child surface is embedded. The web session never runs in the wallet process.
internal sealed class CheckoutPane : Grid, IDisposable
{
    const int MaxLineBytes = 2056;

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

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    sealed class Slot : HwndHost
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern nint CreateWindowEx(int ex, string type, string title, int style, int x, int y,
            int width, int height, nint parent, nint menu, nint instance, nint param);
        [DllImport("user32.dll")]
        static extern bool DestroyWindow(nint window);
        protected override HandleRef BuildWindowCore(HandleRef parent) =>
            new(this, CreateWindowEx(0, "STATIC", "", 0x56000000, 0, 0, 1, 1, parent.Handle, 0, 0, 0));
        protected override void DestroyWindowCore(HandleRef child) => DestroyWindow(child.Handle);
    }

    readonly Slot slot = new();
    readonly Suite suite;
    readonly TextBlock state = new() { Text = "Opening checkout…" };
    readonly Collectible item;
    readonly CancellationTokenSource stop = new();
    readonly object sendGate = new();
    readonly Queue<string> outbound = new();
    bool pumping;
    Process? child;
    SafeFileHandle? job;
    bool closed;
    internal readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal CheckoutPane(Suite suite, Collectible item)
    {
        if (!item.Available) throw new InvalidDataException();
        this.item = item;
        this.suite = suite;
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(54) });
        RowDefinitions.Add(new RowDefinition());
        var bar = new DockPanel { Margin = new Thickness(8) };
        var close = new Button { Content = "Close checkout", Style = (Style)FindResource("Small") };
        close.Click += (_, _) => suite.EndCheckout();
        DockPanel.SetDock(close, Dock.Right);
        bar.Children.Add(close);
        bar.Children.Add(state);
        Children.Add(bar);
        SetRow(slot,1);
        Children.Add(slot);
        slot.SizeChanged += (_, _) => Send("resize");
        slot.Loaded += (_, _) => { if (child == null && !closed) _ = Run(); };
    }

    void Send(string line)
    {
        Process? target;
        bool startPump = false;
        lock (sendGate)
        {
            if (closed || child == null) return;
            target = child;
            if (line == "resize" && outbound.Count > 0 && outbound.Peek() == "resize") return;
            if (outbound.Count >= 32) return;
            outbound.Enqueue(line);
            if (!pumping)
            {
                pumping = true;
                startPump = true;
            }
        }
        if (startPump) _ = Task.Run(() => PumpOutbound(target));
    }

    void PumpOutbound(Process target)
    {
        while (true)
        {
            string next;
            lock (sendGate)
            {
                if (closed || outbound.Count == 0 || !ReferenceEquals(child, target))
                {
                    pumping = false;
                    return;
                }
                next = outbound.Dequeue();
            }
            try
            {
                target.StandardInput.WriteLine(next);
                target.StandardInput.Flush();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                lock (sendGate) { pumping = false; outbound.Clear(); }
                _ = Dispatcher.InvokeAsync(() => { if (!closed) Failed(); });
                return;
            }
        }
    }

    static SafeFileHandle? CreateKillOnCloseJob(Process proc)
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

    static async Task<string?> ReadLineBoundedAsync(Stream stream, int maxBytes, CancellationToken token)
    {
        var buf = new byte[maxBytes + 2];
        var one = new byte[1];
        int count = 0;
        while (true)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), token);
            if (n == 0) return count == 0 ? null : Encoding.UTF8.GetString(buf, 0, count);
            byte b = one[0];
            if (b == (byte)'\n')
            {
                if (count > 0 && buf[count - 1] == (byte)'\r') count--;
                if (count > maxBytes) throw new InvalidDataException("Checkout line exceeded limit.");
                return Encoding.UTF8.GetString(buf, 0, count);
            }
            if (count >= maxBytes + 1) throw new InvalidDataException("Checkout line exceeded limit.");
            buf[count++] = b;
        }
    }

    void Failed()
    {
        suite.main?.WithdrawInvoice(this);
        Ready.TrySetResult(false);
        state.Text = "Checkout closed. Check existing orders before trying again.";
    }

    async Task Run()
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "ZecCheckout.exe")) {
                WorkingDirectory = AppContext.BaseDirectory, CreateNoWindow = true,
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
            };
            start.Arguments = FormattableString.Invariant($"--host {slot.Handle} {item.Id} {item.Listing} {item.Ask}");
            var started = Process.Start(start) ?? throw new IOException();
            var startedJob = CreateKillOnCloseJob(started);
            lock (sendGate)
            {
                if (closed)
                {
                    _ = Task.Run(() => TerminateChild(started, startedJob));
                    return;
                }
                child = started;
                job = startedJob;
            }
            var input = started.StandardOutput.BaseStream;
            while (!closed && await ReadLineBoundedAsync(input, MaxLineBytes, stop.Token) is string message)
            {
                if (closed) break;
                if (message == "ready")
                {
                    Send("resize");
                    state.Text = $"Zilk Road   /   {item.Number}   /   Return here with Checkout after reading your memo.";
                    Ready.TrySetResult(true);
                }
                else if (message == "receive" && suite.LocationName == "Checkout")
                    suite.WalletAction("Activity");
                else if (message == "inactive") suite.main?.WithdrawInvoice(this);
                else if (message == "lock") suite.LockAll(this, new RoutedEventArgs());
                else if (message.StartsWith("review ", StringComparison.Ordinal) && message.Length <= 2055)
                {
                    bool accepted;
                    try { accepted = await suite.AcceptInvoice(Encoding.UTF8.GetBytes(message[7..]), this); }
                    catch (Exception) { accepted = false; }
                    if (!closed) Send(accepted ? "accepted" : "refused");
                }
                else break;
            }
        }
        catch (Exception) { }
        finally
        {
            if (!closed)
            {
                Process? proc;
                SafeFileHandle? procJob;
                lock (sendGate) { proc = child; child = null; procJob = job; job = null; outbound.Clear(); }
                if (proc != null || procJob != null) _ = Task.Run(() => TerminateChild(proc, procJob));
                Failed();
            }
        }
    }

    static void TerminateChild(Process? proc, SafeFileHandle? procJob)
    {
        if (proc != null)
        {
            try { proc.StandardInput.Close(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
            try
            {
                if (!proc.HasExited && !proc.WaitForExit(800))
                    proc.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or ObjectDisposedException) { }
            finally { proc.Dispose(); }
        }
        procJob?.Dispose();
    }

    internal bool Matches(InvoiceTerms terms) =>
        item.Listing == terms.Listing && item.Id == terms.Item && item.Ask == terms.Amount;

    public void Dispose()
    {
        Process? proc;
        SafeFileHandle? procJob;
        lock (sendGate)
        {
            if (closed) return;
            closed = true;
            outbound.Clear();
            proc = child;
            child = null;
            procJob = job;
            job = null;
        }
        stop.Cancel();
        Ready.TrySetResult(false);
        slot.Dispose();
        if (proc != null || procJob != null) _ = Task.Run(() => TerminateChild(proc, procJob));
    }
}
