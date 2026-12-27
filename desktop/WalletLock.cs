using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ZecClient;

public partial class ChainWallet
{
    static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(5);
    readonly DispatcherTimer idle = new(DispatcherPriority.Input);
    long lastInput;

    void WatchSession()
    {
        idle.Tick += (_, _) => CheckInactivity(Environment.TickCount64);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                LockView();
            }
            else ObserveInput();
        };
        PreviewMouseDown += (_, _) => ObserveInput();
        PreviewMouseWheel += (_, _) => ObserveInput();
        PreviewTouchDown += (_, _) => ObserveInput();
    }

    internal void Close() => LockView();

    // Schedule one wakeup per idle period. No polling or system-wide input hooks.
    void ObserveInput()
    {
        lastInput = Environment.TickCount64;
        if (idle.IsEnabled) return;
        idle.Interval = IdleLimit;
        idle.Start();
    }

    void CheckInactivity(long now)
    {
        if (!idle.IsEnabled) return;
        long remaining = (long)IdleLimit.TotalMilliseconds - (now - lastInput);
        if (remaining <= 0) LockView();
        else idle.Interval = TimeSpan.FromMilliseconds(remaining);
    }

    void LockProfile(object sender, RoutedEventArgs e) => LockView();

    internal void LockView()
    {
        lockGeneration++;
        intent = "";
        HideSaved();
        try { running?.Cancel(); } catch (ObjectDisposedException) { }
        consent?.TrySetCanceled();
        HideReview();
        ForgetOrder();
        Profile.Clear();
        Reset();
        Status.Text = "LOCKED";
        ChooseMode("Open");
        Notice.Text = "Wallet locked. Choose your wallet and enter its passphrase to unlock.";
        if (Window.GetWindow(this) is Suite suite)
        {
            suite.terminal?.ClearWalletData();
            suite.overview?.Conceal();
            if (!suite.Locking)
            {
                MarketRoute.Stop();
                suite.EndCheckout();
            }
            suite.WalletChanged();
        }
    }
}

public partial class Suite
{
    static readonly TimeSpan SuiteIdleLimit = TimeSpan.FromMinutes(5);
    readonly DispatcherTimer suiteIdle = new(DispatcherPriority.Input);
    internal long suiteLastInput;

    void WatchWindowsSession()
    {
        suiteIdle.Tick += (_, _) => CheckSuiteInactivity(Environment.TickCount64);
        PreviewKeyDown += (_, _) => ObserveSuiteInput();
        PreviewMouseDown += (_, _) => ObserveSuiteInput();
        PreviewMouseWheel += (_, _) => ObserveSuiteInput();
        PreviewTouchDown += (_, _) => ObserveSuiteInput();
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerChange;
    }

    internal void ObserveSuiteInput()
    {
        if (closed) return;
        suiteLastInput = Environment.TickCount64;
        if (suiteIdle.IsEnabled) return;
        suiteIdle.Interval = SuiteIdleLimit;
        suiteIdle.Start();
    }

    internal void CheckSuiteInactivity(long now)
    {
        if (!suiteIdle.IsEnabled || closed) return;
        long remaining = (long)SuiteIdleLimit.TotalMilliseconds - (now - suiteLastInput);
        if (remaining <= 0)
        {
            suiteIdle.Stop();
            LockAll(this, new RoutedEventArgs());
        }
        else suiteIdle.Interval = TimeSpan.FromMilliseconds(remaining);
    }

    void StopWatchingSession()
    {
        suiteIdle.Stop();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerChange;
    }

    void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect
            or SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.SessionLogoff)
            QueueLock();
    }

    void OnPowerChange(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) QueueLock();
    }

    void QueueLock() => Dispatcher.InvokeAsync(() =>
    {
        if (!closed) LockAll(this, new RoutedEventArgs());
    }, DispatcherPriority.Send);
}
