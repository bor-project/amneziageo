using System.Collections.ObjectModel;
using System.Globalization;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

using AmneziaGeo.Cli;

namespace AmneziaGeo.Linux.Cli.Tui;

/// <summary>
/// The console UI shell: a section rail on the left and the section's view on the right.
/// </summary>
internal sealed class Shell : Window
{
    private readonly IAgentLink _agent;
    private readonly Label _state;
    private readonly ListView _rail;
    private readonly FrameView _content;
    private readonly string[] _sections;

    /// <summary>
    /// ctor
    /// </summary>
    public Shell(IAgentLink agent)
    {
        _agent = agent;
        Title = Localized("Tui_Title");
        X = 0;
        Y = 0;
        Width = Dim.Fill();
        Height = Dim.Fill();

        _sections =
        [
            Localized("Tui_SectionStatus"),
            Localized("Main_RailConfigTitle"),
            Localized("Main_RailRoutingTitle"),
            Localized("Main_RailSourcesTitle"),
            Localized("Main_RailGeneralTitle"),
            Localized("Main_RailLogsTitle"),
        ];

        _state = new Label { X = 1, Y = 0, Width = Dim.Fill(1), Text = string.Empty };
        _rail = new ListView { X = 0, Y = 2, Width = 24, Height = Dim.Fill(1) };
        _rail.SetSource(new ObservableCollection<string>(_sections));
        _rail.SelectedItem = 0;

        // A frame is a group of its own, which only F6 enters; as a stop Tab walks from the rail into the panel,
        // through its controls and back, as the hint says.
        _content = new FrameView { X = 25, Y = 2, Width = Dim.Fill(), Height = Dim.Fill(1), TabStop = TabBehavior.TabStop };
        var hint = new Label { X = 1, Y = Pos.AnchorEnd(1), Text = Localized("Tui_Hint") };

        _rail.ValueChanged += (_, _) => Show();
        _rail.KeyDown += (_, key) => Enter(key);

        // Arrows the rail has no use for stay in it rather than wander into the panel as Tab would.
        _rail.KeyDownNotHandled += (_, key) => key.Handled |= Arrow(key);
        _content.KeyDown += (_, key) => Steer(key);
        KeyDown += (_, key) => Leave(key);
        Add(_state, _rail, _content, hint);

        _agent.SnapshotReceived += OnSnapshot;
        Refresh();
        _rail.SetFocus();
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _agent.SnapshotReceived -= OnSnapshot;
        }

        base.Dispose(disposing);
    }

    private static string Localized(string key) => Loc.Instance.Get(key);

    // Closes the console on F10 and takes Escape, the key Terminal.Gui quits on, so that it closes nothing here.
    private static void Leave(Key key)
    {
        if (key == Key.F10)
        {
            Application.RequestStop();
            key.Handled = true;
        }
        else if (key == Key.Esc)
        {
            key.Handled = true;
        }
    }

    // Tab, Right and Enter from the rail enter the panel at its first control and Shift+Tab at its last; left to
    // itself the panel would come back to the control it was left from, and Tab would only swing between that one
    // and the rail.
    private void Enter(Key key)
    {
        if (key != Key.Tab && key != Key.Tab.WithShift && key != Key.CursorRight && key != Key.Enter)
        {
            return;
        }

        Edge(_content, key != Key.Tab.WithShift)?.SetFocus();
        key.Handled = true;
    }

    // An arrow the focused control has no use for moves to the nearest control that way. Right with nothing beside
    // it carries on to the row below, so a list leads to its buttons, and Left from the leftmost control goes back
    // to the rail; with nothing that way the focus stays instead of wrapping around as Tab would.
    private void Steer(Key key)
    {
        if (!Arrow(key) || Stops(_content).FirstOrDefault(stop => stop.HasFocus) is not { } from)
        {
            return;
        }

        if ((Toward(from, key) ?? (key == Key.CursorRight ? Toward(from, Key.CursorDown) : null)) is { } next)
        {
            next.SetFocus();
        }
        else if (key == Key.CursorLeft)
        {
            _rail.SetFocus();
        }

        key.Handled = true;
    }

    // The nearest control in the direction of an arrow: in the same row for Left and Right, in the rows past it
    // for Up and Down, where the one closest to its left edge wins.
    private View? Toward(View from, Key key)
    {
        var origin = from.FrameToScreen();
        var across = key == Key.CursorLeft || key == Key.CursorRight;

        return Stops(_content)
            .Where(stop => stop != from)
            .Select(stop => (Stop: stop, Area: stop.FrameToScreen()))
            .Where(one => !across || (one.Area.Top < origin.Bottom && origin.Top < one.Area.Bottom))
            .Select(one => (one.Stop, Gap: key == Key.CursorLeft ? origin.Left - one.Area.Right
                : key == Key.CursorRight ? one.Area.Left - origin.Right
                : key == Key.CursorUp ? origin.Top - one.Area.Bottom
                : one.Area.Top - origin.Bottom, Offset: across ? 0 : Math.Abs(one.Area.Left - origin.Left)))
            .Where(one => one.Gap >= 0)
            .OrderBy(one => one.Gap)
            .ThenBy(one => one.Offset)
            .Select(one => one.Stop)
            .FirstOrDefault();
    }

    private static bool Arrow(Key key) =>
        key == Key.CursorLeft || key == Key.CursorRight || key == Key.CursorUp || key == Key.CursorDown;

    // The first or the last control inside a view that a key can stop at.
    private static View? Edge(View view, bool first) => first ? Stops(view).FirstOrDefault() : Stops(view).LastOrDefault();

    // The controls inside a view that a key can stop at, the deepest ones, in the order they were added.
    private static IEnumerable<View> Stops(View view) =>
        view.SubViews
            .Where(one => one.Visible && one.Enabled && one.CanFocus && one.TabStop != TabBehavior.NoStop)
            .SelectMany(one => Stops(one).DefaultIfEmpty(one));

    private void OnSnapshot(StatusSnapshot snapshot) => Application.Invoke(Header);

    private void Refresh()
    {
        Header();
        Show();
    }

    private void Header()
    {
        var snapshot = _agent.Snapshot;
        _state.Text = $"{StatusWord(snapshot.BoundStatus)} · {Selected(snapshot)} · " +
            $"{Localized("Main_RailRoutingTitle")}: {RoutingLabel(snapshot)} · " +
            $"{Localized("Main_LogVerbosityTitle")}: {snapshot.LogLevel}";
    }

    private void Show()
    {
        // A refresh rebuilds the panel under the keyboard; the focus and the selected row go back where they were.
        var stops = Stops(_content).ToList();
        var focused = stops.FindIndex(stop => stop.HasFocus);
        var row = stops.OfType<ListView>().FirstOrDefault()?.SelectedItem;

        _content.RemoveAll();
        var index = _rail.SelectedItem ?? 0;
        _content.Title = _sections[Math.Clamp(index, 0, _sections.Length - 1)];
        var view = index switch
        {
            1 => Configs(),
            2 => Routing(),
            3 => Sources(),
            4 => Settings(),
            5 => Log(),
            _ => Status(),
        };

        _content.Add(view);
        if (focused < 0)
        {
            return;
        }

        stops = [.. Stops(_content)];
        if (row is { } at && stops.OfType<ListView>().FirstOrDefault() is { Source.Count: > 0 } list)
        {
            list.SelectedItem = Math.Min(at, list.Source.Count - 1);
        }

        stops.ElementAtOrDefault(Math.Min(focused, stops.Count - 1))?.SetFocus();
    }

    // Blocks the UI thread for the round trip; commands answer in milliseconds, downloads warn first.
    private IpcAck Send(string op, params string[] args) =>
        _agent.SendAsync(op, args).GetAwaiter().GetResult();

    private bool Apply(IpcAck ack)
    {
        if (!ack.Ok)
        {
            Prompt.Error(AckText.Localize(ack.Message));
            return false;
        }

        Refresh();
        return true;
    }

    // A view that cannot take the focus keeps it from everything inside, so every panel takes it.
    private static View Host() => new() { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(), CanFocus = true };

    private View Panel(View body, params Button[] buttons)
    {
        var host = Host();
        body.X = 0;
        body.Y = 0;
        body.Width = Dim.Fill();
        body.Height = Dim.Fill(2);
        host.Add(body);

        var offset = 0;
        foreach (var button in buttons)
        {
            button.X = offset;
            button.Y = Pos.AnchorEnd(1);
            host.Add(button);
            offset += button.Text.Length + 6;
        }

        return host;
    }

    private static Button Action(string label, Action handler)
    {
        var button = new Button { Text = label };
        button.Accepting += (_, _) => handler();
        return button;
    }

    // The first row starts selected: without a selection the buttons have nothing to act on and the keyboard
    // nothing to show.
    private static ListView Rows(IReadOnlyList<string> rows)
    {
        var list = new ListView();
        list.SetSource(new ObservableCollection<string>([.. rows]));
        if (rows.Count > 0)
        {
            list.SelectedItem = 0;
        }

        return list;
    }

    private View Status()
    {
        var snapshot = _agent.Snapshot;
        var lines = new List<string>
        {
            $"{Localized("Tui_SectionStatus")}: {StatusWord(snapshot.BoundStatus)}",
            $"{Localized("Main_RailConfigTitle")}: {Selected(snapshot)}",
            $"{Localized("Main_RailRoutingTitle")}: {RoutingLabel(snapshot)}",
            $"{Localized("Tui_Tunnel")}: {(snapshot.Active ? Localized("Tui_Up") : Localized("Tui_Down"))}",
            $"{Localized("General_SurviveReboot")}: {OnOff(snapshot.SurviveReboot)}",
            $"{Localized("General_PeriodicReconnect")}: {OnOff(snapshot.PeriodicReconnect)} ({snapshot.PeriodicReconnectIntervalSeconds.ToString(CultureInfo.InvariantCulture)})",
            $"{Localized("Main_LogVerbosityTitle")}: {snapshot.LogLevel}",
            $"{Localized("Tui_Agent")}: {snapshot.AgentVersion}",
        };

        if (snapshot.ConnectFailed)
        {
            lines.Add($"{Localized("Tui_LastFailure")}: {snapshot.ConnectFailReason} {snapshot.ConnectFailDetail}".TrimEnd());
        }

        return Panel(
            new ReadOnlyText { Text = string.Join('\n', lines), CanFocus = false },
            Action(Localized("Tui_Connect"), () => Apply(Send(IpcContract.OpSetConnection, "connect"))),
            Action(Localized("Tui_Disconnect"), () => Apply(Send(IpcContract.OpSetConnection, "disconnect"))),
            Action(Localized("Tui_Refresh"), Refresh));
    }

    // The globally selected routing list, or the off label when none is picked.
    private string RoutingLabel(StatusSnapshot snapshot)
    {
        if (snapshot.SelectedRoutingList is not { } id)
        {
            return Localized("Main_RoutingOffState");
        }

        var list = snapshot.RoutingLists?.FirstOrDefault(entry => entry.Id == id);
        return list?.Name ?? id.ToString(CultureInfo.InvariantCulture);
    }

    private View Configs()
    {
        var snapshot = _agent.Snapshot;
        var configs = snapshot.Configs;
        var list = Rows([.. configs.Select(config =>
            $"{(config.Name == snapshot.SelectedTarget ? "*" : " ")} {config.Name}  {(config.Endpoint.Length > 0 ? config.Endpoint : "-")}  {StatusWord(config.Status)}")]);

        ConfigEntry? Current() => Pick(list, configs);

        return Panel(
            list,
            Action(Localized("Tui_Select"), () =>
            {
                if (Current() is { } config)
                {
                    Apply(Send(IpcContract.OpSelectConfig, config.Name));
                }
            }),
            Action(Localized("Tui_Show"), () =>
            {
                if (Current() is { } config)
                {
                    var ack = Send(IpcContract.OpGetConfig, config.Name);
                    if (ack.Ok)
                    {
                        Prompt.View(config.Name, ack.Message);
                    }
                    else
                    {
                        Prompt.Error(AckText.Localize(ack.Message));
                    }
                }
            }),
            Action(Localized("Main_ImportButton"), Import),
            Action(Localized("Tui_ShareLink"), () =>
            {
                if (Current() is { } config)
                {
                    var ack = Send(IpcContract.OpGetConfig, config.Name, IpcContract.ExportLink);
                    if (ack.Ok)
                    {
                        var link = VpnLinkCodec.Encode(ack.Message, config.Name);
                        Prompt.View(config.Name, link);
                    }
                    else
                    {
                        Prompt.Error(AckText.Localize(ack.Message));
                    }
                }
            }),
            Action(Localized("Main_ConfirmDeleteButton"), () =>
            {
                if (Current() is { } config && Prompt.Confirm(Localized("Main_RailConfigTitle"), Confirm(config.Name)))
                {
                    Apply(Send(IpcContract.OpRemoveConfig, config.Name));
                }
            }));
    }

    // One box takes all three: an address is downloaded by the agent, a configuration or a link to one is imported.
    private void Import()
    {
        if (Prompt.Block(Localized("Main_ImportButton"), Localized("Tui_ImportHint")) is not { } payload)
        {
            return;
        }

        var recognized = ImportCodec.Recognize(payload);
        if (recognized.Kind == ImportKind.Subscription)
        {
            Download(recognized.Address);
            return;
        }

        if (recognized.Config is not { } imported)
        {
            Prompt.Error(Localized("MainVm_ConfigNotRecognized"));
            return;
        }

        var confText = imported.ConfText;
        var taken = _agent.Snapshot.Configs.Select(config => config.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var suggestion = imported.Name ?? VpnLinkCodec.HostName(confText) ?? string.Empty;
        if (Prompt.Line(Localized("Main_ImportButton"), Localized("Main_NameLabel"), UniqueName.ResolveParen(suggestion, taken)) is not { } name)
        {
            return;
        }

        Apply(Send(IpcContract.OpImportConfig, name, confText));
    }

    // The agent reads the address as a subscription and keeps what it serves up to date.
    private void Download(string address)
    {
        if (SubscriptionCodec.IsPlainAddress(address))
        {
            Prompt.Info(Localized("Main_SubscriptionInsecure"));
        }

        var suggested = SubscriptionCodec.AddressName(address);
        if (Prompt.Line(Localized("Main_ImportButton"), Localized("Main_NameLabel"), suggested) is not { } name)
        {
            return;
        }

        // Имя, введённое поверх предложенного, получает и конфигурация, если подписка принесёт одну.
        var ack = string.Equals(name.Trim(), suggested, StringComparison.Ordinal)
            ? Send(IpcContract.OpAddSubscription, address, name)
            : Send(IpcContract.OpAddSubscription, address, name, name);
        if (Apply(ack))
        {
            Prompt.Info(AckText.Localize(ack.Message));
        }
    }

    private View Routing()
    {
        var snapshot = _agent.Snapshot;
        var lists = snapshot.RoutingLists ?? [];
        var list = Rows([.. lists.Select(entry =>
            $"{(entry.Id == snapshot.SelectedRoutingList ? "*" : " ")} #{entry.Id.ToString(CultureInfo.InvariantCulture)} {entry.Name}  {entry.RuleCount.ToString(CultureInfo.InvariantCulture)} / {entry.RouteCount.ToString(CultureInfo.InvariantCulture)} / {entry.DomainCount.ToString(CultureInfo.InvariantCulture)}")]);

        RoutingListEntry? Current() => Pick(list, lists);

        return Panel(
            list,
            Action(Localized("Tui_Select"), () =>
            {
                if (Current() is { } entry)
                {
                    Apply(Send(IpcContract.OpAssignRouting, entry.Id.ToString(CultureInfo.InvariantCulture)));
                }
            }),
            Action(Localized("Main_RoutingOffButton"), () => Apply(Send(IpcContract.OpAssignRouting, "none"))),
            Action(Localized("Tui_Rules"), () =>
            {
                if (Current() is { } entry)
                {
                    EditRules(entry);
                }
            }),
            Action(Localized("Tui_Settings"), () =>
            {
                if (Current() is { } entry)
                {
                    RoutingSettings(entry);
                }
            }),
            Action(Localized("Main_ConfirmDeleteButton"), () =>
            {
                if (Current() is { } entry && Prompt.Confirm(Localized("Main_RailRoutingTitle"), Confirm(entry.Name)))
                {
                    Apply(Send(IpcContract.OpRemoveRoutingList, entry.Id.ToString(CultureInfo.InvariantCulture)));
                }
            }));
    }

    private void EditRules(RoutingListEntry entry)
    {
        var id = entry.Id.ToString(CultureInfo.InvariantCulture);
        var current = Send(IpcContract.OpGetRoutingList, id);
        if (!current.Ok)
        {
            Prompt.Error(AckText.Localize(current.Message));
            return;
        }

        if (Prompt.Block(entry.Name, Localized("Tui_RulesHint"), current.Message) is not { } edited)
        {
            return;
        }

        var rules = edited.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (Rules.FirstInvalid(rules) is { } invalid)
        {
            Prompt.Error(Loc.Instance.Get("Tui_BadRule", invalid));
            return;
        }

        Apply(Send(IpcContract.OpSaveRoutingList, [id, entry.Name, .. rules]));
    }

    private void RoutingSettings(RoutingListEntry entry)
    {
        var id = entry.Id.ToString(CultureInfo.InvariantCulture);
        var stored = Send(IpcContract.OpGetRoutingSettings, id);
        if (!stored.Ok)
        {
            Prompt.Error(AckText.Localize(stored.Message));
            return;
        }

        var settings = System.Text.Json.JsonSerializer.Deserialize<Traffic>(stored.Message, IpcJson.Options)
            ?? new Traffic(string.Empty, false, "split", false);

        var dialog = new Dialog { Title = entry.Name, Width = Dim.Percent(75), Height = Dim.Percent(70) };
        var split = !settings.UseGlobalProxy;
        var top = split ? 2 : 0;
        var udp = new CheckBox { Text = Localized("Main_AllUdpTitle"), X = 1, Y = 0, Value = State(settings.AllUdp), Visible = split };
        var caption = new Label { Text = Localized("Main_ExclusionsLabel"), X = 1, Y = top };
        var editor = new TextView { Text = settings.Exclusions, X = 1, Y = top + 1, Width = Dim.Fill(2), Height = Dim.Fill(3) };
        var saved = false;

        var save = new Button { Text = Localized("Tui_Save"), IsDefault = true, X = 1, Y = Pos.AnchorEnd(1) };
        save.Accepting += (_, _) =>
        {
            saved = true;
            Application.RequestStop();
        };

        var cancel = new Button { Text = Localized("Main_CancelButton"), X = 16, Y = Pos.AnchorEnd(1) };
        cancel.Accepting += (_, _) => Application.RequestStop();

        dialog.Add(udp, caption, editor, save, cancel);
        Application.Run(dialog);

        if (saved)
        {
            Apply(Send(
                IpcContract.OpSetRoutingSettings,
                id,
                editor.Text,
                Toggle.Text(udp.Value == CheckState.Checked),
                settings.UseGlobalProxy ? "full" : "split",
                Toggle.Text(settings.UseGlobalProxy)));
        }

        dialog.Dispose();
    }

    private View Sources()
    {
        var sources = _agent.Snapshot.Sources ?? [];
        var list = Rows([.. sources.Select(source =>
            $"{source.Name}  {source.Kind}  {source.CategoryCount.ToString(CultureInfo.InvariantCulture)}  {source.Updated ?? "-"}")]);

        SourceEntry? Current() => Pick(list, sources);

        return Panel(
            list,
            Action(Localized("Tui_UpdateAll"), () =>
            {
                Prompt.Info(Localized("Tui_Downloading"));
                Apply(Send(IpcContract.OpUpdateSources));
            }),
            Action(Localized("Tui_Refresh"), () =>
            {
                if (Current() is { } source)
                {
                    Prompt.Info(Localized("Tui_Downloading"));
                    Apply(Send(IpcContract.OpUpdateSource, source.Name));
                }
            }),
            Action(Localized("Main_ConfirmDeleteButton"), () =>
            {
                if (Current() is { } source && Prompt.Confirm(Localized("Main_RailSourcesTitle"), Confirm(source.Name)))
                {
                    Apply(Send(IpcContract.OpRemoveSource, source.Name));
                }
            }));
    }

    private View Settings()
    {
        var snapshot = _agent.Snapshot;
        var levels = new[] { "error", "warning", "info", "debug", "trace" };
        var host = Host();

        var levelCaption = new Label { Text = Localized("Main_LogVerbosityTitle"), X = 1, Y = 0 };
        var level = new OptionSelector
        {
            X = 1,
            Y = 1,
            Labels = levels,
            Value = Math.Max(0, Array.IndexOf(levels, snapshot.LogLevel)),
        };

        // The selector wraps around at its ends; there an arrow leaves it as it leaves any other control.
        level.KeyDown += (_, key) =>
        {
            var options = level.SubViews.OfType<CheckBox>().ToList();
            var at = options.FindIndex(option => option.HasFocus);
            if ((key == Key.CursorUp && at == 0) || (key == Key.CursorDown && at == options.Count - 1))
            {
                Steer(key);
            }
        };

        var routeLog = new CheckBox { Text = Localized("Main_RouteLogTitle"), X = 1, Y = 7, Value = State(snapshot.RouteLog) };
        var survive = new CheckBox { Text = Localized("General_SurviveReboot"), X = 1, Y = 8, Value = State(snapshot.SurviveReboot) };
        var periodic = new CheckBox { Text = Localized("General_PeriodicReconnect"), X = 1, Y = 9, Value = State(snapshot.PeriodicReconnect) };
        var intervalCaption = new Label { Text = Localized("General_ReconnectInterval"), X = 1, Y = 11 };
        var interval = new TextField
        {
            X = 1,
            Y = 12,
            Width = 10,
            Text = snapshot.PeriodicReconnectIntervalSeconds.ToString(CultureInfo.InvariantCulture),
        };

        var save = Action(Localized("Tui_Save"), () =>
        {
            var chosen = levels[Math.Clamp(level.Value ?? 0, 0, levels.Length - 1)];
            var ack = Send(IpcContract.OpSetSetting, "log-level", chosen);
            if (ack.Ok)
            {
                ack = Send(IpcContract.OpSetSetting, "route-log", Toggle.Text(routeLog.Value == CheckState.Checked));
            }

            if (ack.Ok)
            {
                ack = Send(IpcContract.OpSetSetting, "survive-reboot", Toggle.Text(survive.Value == CheckState.Checked));
            }

            if (ack.Ok)
            {
                ack = Send(IpcContract.OpSetSetting, "periodic-reconnect-enabled", Toggle.Text(periodic.Value == CheckState.Checked));
            }

            if (ack.Ok && int.TryParse(interval.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            {
                ack = Send(IpcContract.OpSetSetting, "periodic-reconnect-interval-seconds", Math.Clamp(seconds, 5, 3600).ToString(CultureInfo.InvariantCulture));
            }

            if (Apply(ack))
            {
                Prompt.Info(Localized("Tui_Saved"));
            }
        });

        save.X = 1;
        save.Y = 14;
        host.Add(levelCaption, level, routeLog, survive, periodic, intervalCaption, interval, save);
        return host;
    }

    private View Log()
    {
        var search = new TextField { X = 1, Y = 0, Width = 30, Text = string.Empty };
        // Long lines wrap, so Left and Right have nothing to scroll and lead out of the log like elsewhere.
        var viewer = new ReadOnlyText { X = 0, Y = 2, Width = Dim.Fill(), Height = Dim.Fill(2), WordWrap = true };
        viewer.KeyBindings.Remove(Key.CursorLeft);
        viewer.KeyBindings.Remove(Key.CursorRight);
        var host = Host();
        var caption = new Label { Text = Localized("Main_LogSearchWatermark"), X = 33, Y = 0 };

        void Load()
        {
            var ack = Send(IpcContract.OpReadLog, "ageo", "300", "0", string.Empty, search.Text ?? string.Empty);
            if (!ack.Ok)
            {
                Prompt.Error(AckText.Localize(ack.Message));
                return;
            }

            var page = System.Text.Json.JsonSerializer.Deserialize<Page>(ack.Message, IpcJson.Options);
            var lines = page?.Lines ?? [];
            viewer.Text = lines.Count == 0 ? Localized("Tui_LogEmpty") : string.Join('\n', lines);
        }

        var refresh = Action(Localized("Tui_Refresh"), Load);
        refresh.X = 0;
        refresh.Y = Pos.AnchorEnd(1);

        var clear = Action(Localized("Main_ClearLogButton"), () =>
        {
            if (Prompt.Confirm(Localized("Main_RailLogsTitle"), Localized("Main_ClearLogButton")))
            {
                Send(IpcContract.OpClearLog, "ageo");
                Load();
            }
        });

        clear.X = 14;
        clear.Y = Pos.AnchorEnd(1);

        host.Add(search, caption, viewer, refresh, clear);
        Load();
        return host;
    }

    private static T? Pick<T>(ListView list, IReadOnlyList<T> items)
        where T : class
    {
        var index = list.SelectedItem ?? -1;
        return index >= 0 && index < items.Count ? items[index] : null;
    }

    private static CheckState State(bool on) => on ? CheckState.Checked : CheckState.UnChecked;

    private static string OnOff(bool on) => Loc.Instance.Get(on ? "Tui_On" : "Tui_Off");

    // The agent reports no selection as an empty name as well as a missing one.
    private static string Selected(StatusSnapshot snapshot) =>
        snapshot.SelectedTarget is { Length: > 0 } name ? name : Localized("Main_NotSelected");

    private static string StatusWord(string status) => Localized(status switch
    {
        ConnectionStatus.Connected => "Status_Connected",
        ConnectionStatus.Connecting => "Status_Connecting",
        ConnectionStatus.Disconnecting => "Status_Disconnecting",
        ConnectionStatus.Disconnected => "Status_Disconnected",
        ConnectionStatus.Preempted => "Status_Preempted",
        ConnectionStatus.Failed => "Status_Failed",
        _ => "Status_Idle",
    });

    private static string Confirm(string name) => Loc.Instance.Get("Tui_ConfirmDelete", name);

    /// <summary>
    /// Traffic settings of a routing list.
    /// </summary>
    private sealed record Traffic(string Exclusions, bool AllUdp, string Mode, bool UseGlobalProxy);

    /// <summary>
    /// One page of the agent log.
    /// </summary>
    private sealed record Page(IReadOnlyList<string> Lines, long FirstId, bool HasOlder, int MatchCount);
}
