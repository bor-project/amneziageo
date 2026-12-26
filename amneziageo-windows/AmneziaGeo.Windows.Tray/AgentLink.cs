using System.Buffers;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

using AmneziaGeo.Dal;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.Tray;

/// <summary>
/// Receives connection and update status and sends tray commands.
/// </summary>
internal static class AgentLink
{
    // IpcContract.PipeName.
    private const string PipeName = "AmneziaGeo.Agent";

    private const string ConnectCommand = "{\"type\":\"command\",\"command\":{\"op\":\"set-connection\",\"args\":[\"connect\"]}}";
    private const string DisconnectCommand = "{\"type\":\"command\",\"command\":{\"op\":\"set-connection\",\"args\":[\"disconnect\"]}}";
    private const string CheckUpdateCommand = "{\"type\":\"command\",\"command\":{\"op\":\"check-update\",\"args\":[]}}";
    private const string CancelDownloadCommand = "{\"type\":\"command\",\"command\":{\"op\":\"cancel-download\",\"args\":[]}}";

    // IpcContract.OpLogClient.
    private const string LogOp = "log-client";

    // The ack key the agent returns when a connect is refused because another account owns the machine-wide tunnel.
    private const string OwnedByOtherKey = "Agent_TunnelOwnedByOther";

    private static readonly UTF8Encoding _utf8 = new(false);
    private static readonly Lock _writeGate = new();
    private static readonly AutoResetEvent _retryNow = new(false);
    private static StatusPipeRetryDelay _retryDelay;
    private static Link? _link;
    private static TaskCompletionSource? _downloadStopped;
    private static Action<int, bool, bool, bool, bool>? _onState;
    private static Action<bool, string>? _onUpdate;
    private static Action? _onDownloaded;
    private static Action? _onDownloadFailed;
    private static Action? _onCheckFinished;
    private static Action? _onGeoUpdated;
    private static Action? _onOwnedByOther;
    private static Action? _onNamesUnrouted;

    // Persists across pipe reconnects so a still-latched download failure does not re-fire the balloon each time
    // the tray reconnects to the agent (#8).
    private static bool _prevDownloadFailed;

    // Same for the silent-resolver verdict: it holds while the conflict holds, so only its rising edge warns.
    private static bool _prevDnsUnreachable;

    /// <summary>
    /// Whether the agent has a configuration selected/bound, so a connect can be issued from the tray.
    /// </summary>
    public static volatile bool HasActiveConfig;

    /// <summary>
    /// Whether tray notifications are enabled. Defaults to true so an older agent still notifies.
    /// </summary>
    public static volatile bool ShowNotifications = true;

    /// <summary>
    /// Whether a snapshot has actually been parsed, so the settings above carry agent values rather than their
    /// defaults. A dropped link pushes a synthetic disconnected state without one.
    /// </summary>
    public static volatile bool SnapshotSeen;

    /// <summary>
    /// Whether the agent reports an application update available.
    /// </summary>
    public static volatile bool UpdateAvailable;

    /// <summary>
    /// Whether the setup for the available version is downloaded and ready to install.
    /// </summary>
    public static volatile bool UpdateDownloaded;

    /// <summary>
    /// Whether the downloaded update is being installed, so the tray offers no second install.
    /// </summary>
    public static volatile bool UpdateInstalling;

    /// <summary>
    /// Whether a setup download is currently running, so the tray can confirm before an exit cancels it (#21).
    /// </summary>
    public static bool DownloadInProgress => Volatile.Read(ref _downloadStopped) is not null;

    /// <summary>
    /// Current setup download progress in percent (0..100), shown in the tray menu while downloading (#17).
    /// </summary>
    public static volatile int DownloadPercent;

    /// <summary>
    /// Whether the last setup download failed; its rising edge fires the tray warning balloon (#8).
    /// </summary>
    public static volatile bool DownloadFailed;

    /// <summary>
    /// Whether a manual update check is running, so the menu shows a checking state and blocks a second check (#15).
    /// </summary>
    public static volatile bool CheckInProgress;

    /// <summary>
    /// Whether the last manual update check failed, so the up-to-date notice is suppressed (#15).
    /// </summary>
    public static volatile bool CheckFailed;

    /// <summary>
    /// The available update version, empty when none.
    /// </summary>
    public static volatile string UpdateVersion = string.Empty;

    /// <summary>
    /// Whether the build has an update URL configured; without one there is nothing to check against.
    /// </summary>
    public static volatile bool HasUpdateUrl;

    /// <summary>
    /// Monotonic counter the agent bumps when a geo refresh changed the local bases; a rise fires the tray balloon.
    /// </summary>
    public static volatile int GeoUpdatedTick;

    /// <summary>
    /// Carries the reason shown in the DNS warning.
    /// </summary>
    public sealed record DnsWarning(string? Reason, string? Process);

    public static volatile DnsWarning? NamesUnrouted;

    /// <summary>
    /// Starts the connection loop; <paramref name="onState"/> receives 0 (disconnected) / 1 (transitioning) /
    /// 2 (connected), whether the agent latched a connect failure, whether the transition is a user
    /// disconnect (the agent reports "disconnecting" only for that, not for a re-dial), whether the last
    /// disconnect failed to complete, and whether this is a synthetic link-lost push (so lifecycle balloons are
    /// suppressed, since the tunnel state is then unknown); <paramref name="onUpdate"/>
    /// receives the update-available flag and version whenever they change; <paramref name="onDownloaded"/> fires
    /// when a download completes (the ready-to-install edge); <paramref name="onDownloadFailed"/> fires on the
    /// download-failure edge; <paramref name="onCheckFinished"/> fires when a manual update check finishes (the
    /// checking-flag falling edge); <paramref name="onGeoUpdated"/> fires when the agent's geo-updated tick rises
    /// (the local bases changed); <paramref name="onOwnedByOther"/> fires when a connect is refused because
    /// another account owns the tunnel; <paramref name="onNamesUnrouted"/> fires when the agent starts reporting
    /// that names are no longer resolved here. All fire off a background thread.
    /// </summary>
    public static void Start(Action<int, bool, bool, bool, bool> onState, Action<bool, string> onUpdate, Action onDownloaded, Action onDownloadFailed, Action onCheckFinished, Action onGeoUpdated, Action onOwnedByOther, Action onNamesUnrouted)
    {
        _onState = onState;
        _onUpdate = onUpdate;
        _onDownloaded = onDownloaded;
        _onDownloadFailed = onDownloadFailed;
        _onCheckFinished = onCheckFinished;
        _onGeoUpdated = onGeoUpdated;
        _onOwnedByOther = onOwnedByOther;
        _onNamesUnrouted = onNamesUnrouted;
        var thread = new Thread(Loop) { IsBackground = true, Name = "agent-link" };
        thread.Start();
    }

    /// <summary>
    /// Requests an immediate connection attempt.
    /// </summary>
    public static void RetryNow()
    {
        lock (_writeGate)
        {
            if (_link is null)
            {
                _retryNow.Set();
            }
        }
    }

    /// <summary>
    /// Tells the agent to bring the tunnel up (best-effort; ignored when the link is down).
    /// </summary>
    public static void SendConnect()
    {
        Write(ConnectCommand);
    }

    /// <summary>
    /// Tells the agent to tear the tunnel down (best-effort; ignored when the link is down).
    /// </summary>
    public static void SendDisconnect()
    {
        Write(DisconnectCommand);
    }

    /// <summary>
    /// Asks the agent to check for an application update now (best-effort; the result rides the next snapshot).
    /// </summary>
    public static void SendCheckUpdate()
    {
        Write(CheckUpdateCommand);
    }

    /// <summary>
    /// Asks the agent to cancel a running setup download (best-effort; relayed to the UI that owns the byte-pump).
    /// </summary>
    public static void SendCancelDownload()
    {
        Write(CancelDownloadCommand);
    }

    /// <summary>
    /// Cancels the active download and waits for it to stop.
    /// </summary>
    public static void CancelDownloadAndWait(TimeSpan timeout)
    {
        var stopped = Volatile.Read(ref _downloadStopped);
        if (stopped is null)
        {
            return;
        }

        SendCancelDownload();
        stopped.Task.Wait(timeout);
    }

    // Publishes the download state from the agent link.
    private static void SetDownloadInProgress(bool downloading)
    {
        var stopped = _downloadStopped;
        if (downloading == (stopped is not null))
        {
            return;
        }

        var next = downloading ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        Volatile.Write(ref _downloadStopped, next);
        stopped?.SetResult();
    }

    // Writes a command line to the agent; false while the link is down.
    private static bool Write(string line)
    {
        try
        {
            lock (_writeGate)
            {
                if (_link is not { } link)
                {
                    return false;
                }

                link.Writer.WriteLine(line);
                if (link.Fallback)
                {
                    link.PendingAcks++;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    // Hands a client log row to the agent.
    private static Task<bool> SendLog(ClientLogRow row)
    {
        return Task.FromResult(Write(LogCommand(row)));
    }

    // The log-client command line carrying a row.
    private static string LogCommand(ClientLogRow row)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("type", "command");
            json.WriteStartObject("command");
            json.WriteString("op", LogOp);
            json.WriteStartArray("args");
            foreach (var arg in row.Args())
            {
                json.WriteStringValue(arg);
            }

            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndObject();
        }

        return _utf8.GetString(buffer.WrittenSpan);
    }

    private static Link Connect()
    {
        try
        {
            return Open(PipeName + ".Tray", 0, fallback: false);
        }
        catch (TimeoutException)
        {
            return Open(PipeName, 0, fallback: true);
        }
    }

    private static Link Open(string name, int timeout, bool fallback)
    {
        var stream = new NamedPipeClientStream(
            ".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        try
        {
            stream.Connect(timeout);
            return new Link(stream, fallback);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private sealed class Link : IDisposable
    {
        private readonly NamedPipeClientStream _stream;

        /// <summary>
        /// ctor
        /// </summary>
        public Link(NamedPipeClientStream stream, bool fallback)
        {
            _stream = stream;
            Fallback = fallback;
            Reader = new StreamReader(stream, _utf8, leaveOpen: true);
            Writer = new StreamWriter(stream, _utf8, leaveOpen: true) { AutoFlush = true };
        }

        public StreamReader Reader { get; }
        public StreamWriter Writer { get; }
        public bool Fallback { get; }
        public int PendingAcks { get; set; }

        public void Dispose()
        {
            try
            {
                Writer.Dispose();
            }
            catch (IOException)
            {
            }
            finally
            {
                Reader.Dispose();
                _stream.Dispose();
            }
        }
    }

    private static Link? TryUpgrade(Link current)
    {
        lock (_writeGate)
        {
            if (current.PendingAcks != 0)
            {
                return null;
            }

            try
            {
                var ready = Open(PipeName + ".Tray", 0, fallback: false);
                _link = ready;
                return ready;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private static void Loop()
    {
        while (true)
        {
            try
            {
                ReadLinksAsync().GetAwaiter().GetResult();
            }
            catch
            {
                // Reconnect the status channel.
            }

            ClientLog.Detach();
            HasActiveConfig = false;
            NamesUnrouted = null;
            SetDownloadInProgress(false);
            DownloadPercent = 0;
            CheckInProgress = false;
            _onState?.Invoke(0, false, false, false, true);
            var delay = _retryDelay.Next();
            _retryNow.WaitOne(delay);
        }
    }

    private static async Task ReadLinksAsync()
    {
        var prevUpdateAvail = false;
        var prevUpdateVer = string.Empty;
        var prevDownloaded = false;
        var prevChecking = false;
        var prevGeoTick = -1;
        var link = (Link?)Connect();
        lock (_writeGate)
        {
            _link = link;
            _retryNow.Reset();
        }

        ClientLog.Attach(SendLog);
        while (link is not null)
        {
            var current = link;
            try
            {
                link = await ReadLinkAsync(current, Receive).ConfigureAwait(false);
            }
            finally
            {
                lock (_writeGate)
                {
                    if (ReferenceEquals(_link, current))
                    {
                        _link = null;
                    }
                }

                current.Dispose();
            }
        }

        void Receive(string line)
        {
            if (line.Length > 0 && TryReadState(line, out var state, out var connectFailed, out var disconnecting, out var disconnectFailed))
            {
                _retryDelay.Reset();
                _onState?.Invoke(state, connectFailed, disconnecting, disconnectFailed, false);
                if (UpdateAvailable != prevUpdateAvail || !string.Equals(UpdateVersion, prevUpdateVer, StringComparison.Ordinal))
                {
                    prevUpdateAvail = UpdateAvailable;
                    prevUpdateVer = UpdateVersion;
                    _onUpdate?.Invoke(UpdateAvailable, UpdateVersion);
                }

                // Ready-to-install edge; the handler dedups by version so a reconnect over a still-ready
                // download does not re-announce it.
                if (UpdateDownloaded && !prevDownloaded)
                {
                    _onDownloaded?.Invoke();
                }

                prevDownloaded = UpdateDownloaded;

                // Download-failure edge (#8); the agent clears the flag when a download starts, so a later
                // failure fires again. The prev flag is static so a reconnect over a still-latched failure
                // does not re-warn.
                if (DownloadFailed && !_prevDownloadFailed)
                {
                    _onDownloadFailed?.Invoke();
                }

                _prevDownloadFailed = DownloadFailed;

                // Manual-check finished edge (#15): the checking flag falling within this live session
                // announces the up-to-date result. A fresh connection starts prevChecking false, so a
                // check that completed during a link outage cannot spuriously fire it.
                if (prevChecking && !CheckInProgress)
                {
                    _onCheckFinished?.Invoke();
                }

                prevChecking = CheckInProgress;

                // Geo-bases-updated edge: the agent bumps a monotonic tick when a refresh changed the local
                // bases. The first snapshot of a session seeds the baseline (prevGeoTick stays -1 until then)
                // so a reconnect over an already-high tick does not re-announce.
                if (prevGeoTick >= 0 && GeoUpdatedTick > prevGeoTick)
                {
                    _onGeoUpdated?.Invoke();
                }

                prevGeoTick = GeoUpdatedTick;

                // Silent-resolver edge: the verdict holds while the conflict holds, so only its rise
                // warns. The prev flag is static, so a reconnect over a standing verdict stays quiet.
                if (NamesUnrouted is not null && !_prevDnsUnreachable)
                {
                    _onNamesUnrouted?.Invoke();
                }

                _prevDnsUnreachable = NamesUnrouted is not null;
            }
            else if (line.Length > 0 && line.Contains(OwnedByOtherKey, StringComparison.Ordinal))
            {
                // The connect ack refusing us as a non-owner: the tray offers the takeover prompt.
                _onOwnedByOther?.Invoke();
            }
        }
    }

    private static async Task<Link?> ReadLinkAsync(Link current, Action<string> receive)
    {
        using var lifetime = new CancellationTokenSource();
        var upgradeRetry = new StatusPipeRetryDelay();
        var probe = current.Fallback ? ScheduleUpgrade() : null;
        while (true)
        {
            var read = current.Reader.ReadLineAsync(lifetime.Token).AsTask();
            while (probe is not null && !read.IsCompleted)
            {
                var completed = await Task.WhenAny(read, probe).ConfigureAwait(false);
                if (completed == read || read.IsCompleted)
                {
                    break;
                }

                var next = TryUpgrade(current);
                if (next is not null)
                {
                    lifetime.Cancel();
                    try
                    {
                        await read.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException)
                    {
                    }

                    return next;
                }

                probe = ScheduleUpgrade();
            }

            var line = await read.ConfigureAwait(false);
            if (line is null)
            {
                lifetime.Cancel();
                return null;
            }

            if (current.Fallback && IsAck(line))
            {
                lock (_writeGate)
                {
                    if (current.PendingAcks > 0)
                    {
                        current.PendingAcks--;
                    }
                }
            }

            receive(line);
            if (probe is { IsCompletedSuccessfully: true })
            {
                var next = TryUpgrade(current);
                if (next is not null)
                {
                    return next;
                }

                probe = ScheduleUpgrade();
            }
        }

        Task ScheduleUpgrade()
        {
            var delay = upgradeRetry.Next();
            return Task.Delay(delay, lifetime.Token);
        }
    }

    private static bool IsAck(string line)
    {
        const string prefix = "{\"type\":\"ack\"";
        return line.StartsWith(prefix, StringComparison.Ordinal);
    }

    // Maps a snapshot line to the three-way tray state, matching ConnectionViewModel.ConnState, plus the agent's
    // latched connect-failure flag (set by FailConnect, cleared on any user connect/disconnect).
    private static bool TryReadState(string json, out int state, out bool connectFailed, out bool disconnecting, out bool disconnectFailed)
    {
        state = 0;
        connectFailed = false;
        disconnecting = false;
        disconnectFailed = false;
        var status = default(string);
        var active = true;
        var haveStatus = false;
        var selected = default(string);
        var bound = default(string);
        var notify = true;
        var updateAvail = false;
        var updateDownloaded = false;
        var updateInstalling = false;
        var updateDownloading = false;
        var updateDownloadPercent = 0;
        var updateFailed = false;
        var updateChecking = false;
        var updateCheckFailed = false;
        var geoUpdatedTick = 0;
        var updateVer = default(string);
        var updateUrl = default(string);
        var namesUnrouted = false;
        var dnsFailureReason = default(string);
        var dnsConflictProcess = default(string);

        var bytes = _utf8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes);
        var prop = default(string);
        while (reader.Read())
        {
            if (reader.CurrentDepth >= 2 && reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                prop = reader.GetString();
            }
            else if (prop == "boundStatus" && reader.TokenType == JsonTokenType.String)
            {
                status = reader.GetString();
                haveStatus = true;
            }
            else if (prop == "active" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                active = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "connectFailed" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                connectFailed = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "disconnectFailed" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                disconnectFailed = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "selectedTarget" && reader.TokenType == JsonTokenType.String)
            {
                selected = reader.GetString();
            }
            else if (prop == "boundTarget" && reader.TokenType == JsonTokenType.String)
            {
                bound = reader.GetString();
            }
            else if (prop == "showNotifications" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                notify = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "updateAvailable" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                updateAvail = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "updateDownloaded" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                updateDownloaded = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "updateInstalling" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                updateInstalling = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "updateDownloading" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                updateDownloading = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "updateDownloadPercent" && reader.TokenType == JsonTokenType.Number)
            {
                updateDownloadPercent = reader.GetInt32();
            }
            else if (prop == "updateDownloadFailed" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                updateFailed = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "updateChecking" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                updateChecking = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "updateCheckFailed" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                updateCheckFailed = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "geoUpdatedTick" && reader.TokenType == JsonTokenType.Number)
            {
                geoUpdatedTick = reader.GetInt32();
            }
            else if (prop == "updateVersion" && reader.TokenType == JsonTokenType.String)
            {
                updateVer = reader.GetString();
            }
            else if (prop == "updateUrl" && reader.TokenType == JsonTokenType.String)
            {
                updateUrl = reader.GetString();
            }
            else if (prop == "dnsUnreachable" && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
            {
                namesUnrouted = reader.TokenType == JsonTokenType.True;
            }
            else if (prop == "dnsFailureReason" && reader.TokenType == JsonTokenType.String)
            {
                dnsFailureReason = reader.GetString();
            }
            else if (prop == "dnsConflictProcess" && reader.TokenType == JsonTokenType.String)
            {
                dnsConflictProcess = reader.GetString();
            }
        }

        if (!haveStatus)
        {
            return false;
        }

        SnapshotSeen = true;
        // The agent reports "disconnecting" only for a user-initiated teardown, never for a liveness re-dial,
        // so it distinguishes a disconnect start from a reconnect that also shows as the transitioning state.
        disconnecting = string.Equals(status, "disconnecting", StringComparison.Ordinal);
        ShowNotifications = notify;
        UpdateAvailable = updateAvail;
        UpdateDownloaded = updateDownloaded;
        UpdateInstalling = updateInstalling;
        SetDownloadInProgress(updateDownloading);
        DownloadPercent = updateDownloadPercent;
        DownloadFailed = updateFailed;
        CheckInProgress = updateChecking;
        CheckFailed = updateCheckFailed;
        GeoUpdatedTick = geoUpdatedTick;
        NamesUnrouted = namesUnrouted ? new DnsWarning(dnsFailureReason, dnsConflictProcess) : null;
        UpdateVersion = updateVer ?? string.Empty;
        HasUpdateUrl = !string.IsNullOrWhiteSpace(updateUrl);
        HasActiveConfig = !string.IsNullOrEmpty(selected) || !string.IsNullOrEmpty(bound);
        state = status switch
        {
            "connected" => active ? 2 : 1,
            "connecting" or "disconnecting" => 1,
            _ => active ? 1 : 0,
        };
        return true;
    }
}
