using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using Avalonia.Media.Imaging;
using FlashCap;

namespace AmneziaGeo.Ui.Desktop;

/// <summary>
/// FlashCap camera scanner for desktop (Windows/Linux): opens the default camera, previews frames, and decodes
/// QR codes from them.
/// </summary>
internal sealed class FlashCapQrScanner : IQrCameraScanner
{
    private static readonly SemaphoreSlim CameraSlot = new(1, 1);

    private readonly Action<Bitmap> _onPreview;
    private readonly Action<string> _onDecoded;
    private readonly CancellationTokenSource _stop = new();
    private Task _opening = Task.CompletedTask;
    private CaptureDevice? _device;
    private bool _ownsSlot;
    private bool _disposing;
    private int _busy;
    private string? _last;

    /// <summary>
    /// ctor
    /// </summary>
    public FlashCapQrScanner(Action<Bitmap> onPreview, Action<string> onDecoded)
    {
        _onPreview = onPreview;
        _onDecoded = onDecoded;
    }

    /// <inheritdoc/>
    public Task StartAsync()
    {
        _opening = OpenAsync();
        return _opening;
    }

    private async Task OpenAsync()
    {
        var ct = _stop.Token;
        var slot = CameraSlot.WaitAsync(ct);
        await slot.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!slot.IsCompletedSuccessfully)
        {
            return;
        }

        _ownsSlot = true;
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        var descriptor = await Task.Run(() =>
        {
            var devices = new CaptureDevices();
            return devices.EnumerateDescriptors().FirstOrDefault(candidate => candidate.Characteristics.Length > 0);
        }, ct).ConfigureAwait(false);
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        if (descriptor is null)
        {
            var message = Loc.Instance.Get("QrScanner_CameraNotFound");
            throw new InvalidOperationException(message);
        }

        var format = descriptor.Characteristics[0];
        var device = await descriptor.OpenAsync(format, OnFrameAsync, ct).ConfigureAwait(false);
        _device = device;
        if (!_stop.IsCancellationRequested)
        {
            await device.StartAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task OnFrameAsync(PixelBufferScope scope)
    {
        if (_stop.IsCancellationRequested || Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return;
        }

        try
        {
            var image = scope.Buffer.CopyImage();
            await Task.Run(() =>
            {
                if (_stop.IsCancellationRequested)
                {
                    return;
                }

                using var stream = new MemoryStream(image);
                var bitmap = new Bitmap(stream);
                var text = QrCodec.Decode(bitmap);
                if (_stop.IsCancellationRequested)
                {
                    bitmap.Dispose();
                    return;
                }

                _onPreview(bitmap);
                if (text is not null && text != _last)
                {
                    _last = text;
                    _onDecoded(text);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceError("{0}", ex);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_disposing)
        {
            return;
        }

        _disposing = true;
        _stop.Cancel();
        await _opening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            if (_device is { } device)
            {
                try
                {
                    await device.StopAsync().ConfigureAwait(false);
                }
                finally
                {
                    await device.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (_ownsSlot)
            {
                CameraSlot.Release();
            }

            _stop.Dispose();
        }
    }
}
