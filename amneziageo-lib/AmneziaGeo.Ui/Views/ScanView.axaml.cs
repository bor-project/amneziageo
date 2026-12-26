using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;

namespace AmneziaGeo.Ui.Views;

/// <summary>
/// Inline live camera QR scanner.
/// </summary>
internal sealed partial class ScanView : UserControl
{
    private Window? _window;
    private Visual[] _visibilityPath = [];
    private ScanViewModel? _scanModel;
    private IQrCameraScanner? _scanner;
    private Task _stopping = Task.CompletedTask;
    private int _session;

    /// <summary>
    /// ctor
    /// </summary>
    public ScanView()
    {
        InitializeComponent();
    }

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        QrCameraScannerHost.VisibilityChanged += Sync;
        _window = TopLevel.GetTopLevel(this) as Window;
        _visibilityPath = [this, .. this.GetVisualAncestors()];
        foreach (var visual in _visibilityPath)
        {
            visual.PropertyChanged += OnVisibilityChanged;
        }

        Sync();
    }

    /// <inheritdoc/>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Sync();
    }

    /// <inheritdoc/>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        foreach (var visual in _visibilityPath)
        {
            visual.PropertyChanged -= OnVisibilityChanged;
        }

        QrCameraScannerHost.VisibilityChanged -= Sync;
        _visibilityPath = [];
        _window = null;

        Sync();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
        {
            Sync();
        }
    }

    private ScanViewModel? VisibleScanModel =>
        QrCameraScannerHost.IsShown
            && _visibilityPath.Length != 0
            && _window?.WindowState != WindowState.Minimized
            && Array.TrueForAll(_visibilityPath, static visual => visual.IsVisible)
            ? DataContext as ScanViewModel
            : null;

    private async void Sync()
    {
        var model = VisibleScanModel;
        if (ReferenceEquals(_scanModel, model))
        {
            return;
        }

        var session = ++_session;
        if (_scanModel is { } previous)
        {
            previous.Preview = null;
        }

        _scanModel = model;
        if (_scanner is { } oldScanner)
        {
            _scanner = null;
            _stopping = StopAsync(oldScanner);
        }

        if (model is null)
        {
            return;
        }

        await _stopping;
        if (!IsCurrent(model, session))
        {
            return;
        }

        var scanner = QrCameraScannerHost.Create(
            bitmap => Dispatcher.UIThread.Post(() => ShowPreview(model, session, bitmap)),
            text => Dispatcher.UIThread.Post(() =>
            {
                if (IsCurrent(model, session))
                {
                    model.ReportRaw(text);
                }
            }));
        if (scanner is null)
        {
            model.StatusMessage = Loc.Instance.Get("QrScanner_CameraNotFound");
            return;
        }

        _scanner = scanner;
        try
        {
            await scanner.StartAsync();
        }
        catch (Exception ex)
        {
            if (IsCurrent(model, session))
            {
                Trace.TraceError("{0}", ex);
                ++_session;
                _scanner = null;
                _stopping = StopAsync(scanner);
                model.StatusMessage = ex.Message;
            }
        }
    }

    private bool IsCurrent(ScanViewModel model, int session) =>
        session == _session && ReferenceEquals(model, _scanModel);

    private void ShowPreview(ScanViewModel model, int session, Bitmap bitmap)
    {
        if (IsCurrent(model, session))
        {
            model.Preview = bitmap;
        }
        else
        {
            bitmap.Dispose();
        }
    }

    private static async Task StopAsync(IQrCameraScanner scanner)
    {
        try
        {
            await scanner.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceError("{0}", ex);
        }
    }
}
