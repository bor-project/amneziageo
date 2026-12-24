using Avalonia.Threading;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Ui.Services;

internal sealed class LinkCardWatch
{
    private readonly IAgentConnection _connection;
    private readonly Func<string, bool> _isRunning;
    private readonly Action<LinkUpdate> _deliver;
    private readonly Action _legacyChanged;
    private readonly Dictionary<object, string> _cards = new();
    private readonly DispatcherTimer _renewal;
    private string[] _sent = [];
    private long _sequence;
    private string _watch = string.Empty;
    private bool _active;
    private bool _queued;
    private bool _sending;
    private bool _dirty;
    private bool _renew;

    /// <summary>
    /// ctor
    /// </summary>
    public LinkCardWatch(
        IAgentConnection connection,
        ILinkSampleSource samples,
        Func<string, bool> isRunning,
        Action<LinkUpdate> deliver,
        Action legacyChanged)
    {
        _connection = connection;
        _isRunning = isRunning;
        _deliver = deliver;
        _legacyChanged = legacyChanged;
        var interval = TimeSpan.FromMilliseconds(IpcContract.LinkWatchLeaseMs / 3);
        _renewal = new DispatcherTimer { Interval = interval };
        _renewal.Tick += (_, _) =>
        {
            _renew = true;
            Refresh();
        };
        samples.LinkSampleReceived += OnSample;
    }

    public bool Legacy { get; private set; }

    public bool Watching => _renewal.IsEnabled;

    public bool HasVisibleLinks => _cards.Values.Any(_isRunning);

    public void Show(object card, string? name)
    {
        if (name is null)
        {
            if (!_cards.Remove(card))
            {
                return;
            }
        }
        else
        {
            if (_cards.GetValueOrDefault(card) == name)
            {
                return;
            }

            _cards[card] = name;
        }

        Refresh();
    }

    public void SetActive(bool active)
    {
        if (_active != active)
        {
            _active = active;
            Refresh();
        }
    }

    public void Reset()
    {
        _sent = [];
        _watch = string.Empty;
        _renewal.Stop();
        Legacy = false;
    }

    public void Refresh()
    {
        if (Legacy)
        {
            _legacyChanged();
            return;
        }

        if (_sent.Length == 0 && (!_active || _cards.Count == 0))
        {
            return;
        }

        _dirty = true;
        if (!_queued && !_sending)
        {
            _queued = true;
            Dispatcher.UIThread.Post(() => _ = SyncAsync(), DispatcherPriority.Background);
        }
    }

    private async Task SyncAsync()
    {
        _queued = false;
        _dirty = false;
        var names = _active
            ? _cards.Values.Distinct(StringComparer.Ordinal).Where(_isRunning).Order(StringComparer.Ordinal).ToArray()
            : [];
        var renew = _renew && names.Length > 0;
        _renew = false;
        if (!renew && names.SequenceEqual(_sent))
        {
            return;
        }

        if (names.Length == 0)
        {
            _renewal.Stop();
        }
        else
        {
            _renewal.Start();
        }

        var watch = (++_sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
        _watch = watch;
        _sent = names;
        var command = new IpcCommand(IpcContract.OpWatchLink, [watch, .. names]);
        _sending = true;
        try
        {
            var ack = await _connection.SendCommandRawAsync(command);
            if (_watch == watch && !ack.Ok && ack.Message == $"unknown command: {IpcContract.OpWatchLink}")
            {
                Reset();
                Legacy = true;
                _legacyChanged();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally
        {
            _sending = false;
            if (_dirty)
            {
                Refresh();
            }
        }
    }

    private void OnSample(LinkUpdate sample)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_active && sample.Watch == _watch && _cards.ContainsValue(sample.Config) && _isRunning(sample.Config))
            {
                _deliver(sample);
            }
        });
    }
}
