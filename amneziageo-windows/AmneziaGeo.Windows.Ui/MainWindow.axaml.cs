using System;
using System.Runtime.InteropServices;
using AmneziaGeo.Ui.ViewModels;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AmneziaGeo.Windows.Ui;

/// <summary>
/// Desktop window hosting the shared application surface.
/// </summary>
public sealed partial class MainWindow : Window
{
    private const uint WmWtsSessionChange = 0x02B1;
    private const uint NotifyForThisSession = 0;
    private const int ConsoleConnect = 1;
    private const int ConsoleDisconnect = 2;
    private const int RemoteConnect = 3;
    private const int RemoteDisconnect = 4;
    private const int SessionLogoff = 6;
    private nint _subscriptionSessionWindow;

    /// <summary>
    /// ctor
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();
        Opened += OnWindowOpened;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        DragDropFilter.Allow(this);
        if (_subscriptionSessionWindow == 0 && TryGetPlatformHandle() is { Handle: var handle }
            && WTSRegisterSessionNotification(handle, NotifyForThisSession))
        {
            _subscriptionSessionWindow = handle;
            Win32Properties.AddWndProcHookCallback(this, OnSessionMessage);
        }
    }

    /// <inheritdoc />
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && _subscriptionSessionWindow != 0)
        {
            Win32Properties.RemoveWndProcHookCallback(this, OnSessionMessage);
            WTSUnRegisterSessionNotification(_subscriptionSessionWindow);
            _subscriptionSessionWindow = 0;
        }
    }

    private nint OnSessionMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != WmWtsSessionChange)
        {
            return 0;
        }

        var enabled = (int)wParam switch
        {
            ConsoleDisconnect or RemoteDisconnect or SessionLogoff => false,
            ConsoleConnect or RemoteConnect => true,
            _ => default(bool?),
        };
        if (enabled is { } active)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_subscriptionSessionWindow == hwnd && DataContext is MainWindowViewModel viewModel)
                {
                    viewModel.Config.SetSubscriptionReadsEnabled(active);
                }
            });
        }

        return 0;
    }

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSRegisterSessionNotification(nint window, uint flags);

    [LibraryImport("wtsapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSUnRegisterSessionNotification(nint window);
}
