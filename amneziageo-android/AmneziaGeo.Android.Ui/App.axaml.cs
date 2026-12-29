using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using AmneziaGeo.Android.Ui.Services;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using SharedMainView = AmneziaGeo.Ui.MainView;

namespace AmneziaGeo.Android.Ui;

/// <summary>
/// The Avalonia application.
/// </summary>
public sealed partial class App : Avalonia.Application
{
    // The shared sizes are set for a monitor: in a hand they land under what the system draws itself, and a phone
    // is further under than a tablet.
    private const double PhoneScale = 1.3;
    private const double TabletScale = 1.15;

    // The narrow side from which android calls a device a tablet.
    private const int TabletWidthDp = 600;

    private static UiPreferences? _preferences;
    private static MainWindowViewModel? _viewModel;
    private static readonly Queue<string> PendingImports = new();
    private Control? _mainView;

    internal static bool MainContentReady { get; private set; }

    /// <inheritdoc/>
    public override void OnFrameworkInitializationCompleted()
    {
        // Окно строится у первой активности.
        if (ApplicationLifetime is IActivityApplicationLifetime activities)
        {
            activities.MainViewFactory = MainView;
        }

        base.OnFrameworkInitializationCompleted();
    }

    // Окно одно на процесс: каждая активность получает тот же вид.
    private Control MainView()
    {
        if (_mainView is { } built)
        {
            RefreshHandScale(built);
            return built;
        }

        var clock = Stopwatch.StartNew();
        var preparation = Task.Run(() =>
        {
            var prefs = UiPreferences.Load();
            var connection = AndroidAgentConnection.GetOrCreate();
            return (prefs, connection, preload: connection.PreloadAsync());
        });

        WeightedSystemFonts.Register(FontManager.Current);
        AvaloniaXamlLoader.Load(this);
        Stage("styles", clock);

        // Tell the shared UI which device it draws on, then drop the D-pad focus rings on a phone.
        UiPlatform.IsTelevision = global::Android.App.Application.Context.PackageManager?
            .HasSystemFeature(global::Android.Content.PM.PackageManager.FeatureLeanback) == true;
        UiPlatform.SupportsGeoPreview = false;
        UiPlatform.UsesActionSheets = true;
        UiPlatform.AgentMovesTunnel = true;
        UiPlatform.HandScale = HandScale();
        if (!UiPlatform.IsTelevision)
        {
            Styles.Add(new StyleInclude(new Uri("avares://AmneziaGeo.Android.Ui/"))
            {
                Source = new Uri("avares://AmneziaGeo.Ui/Themes/FlatFocus.axaml"),
            });
        }

        // Register the CameraX camera scanner so the config/routing import can scan QR codes.
        AndroidQrScanning.Register();

        // Hand an export to another application, and a QR to the clipboard, both as a file behind a link.
        AndroidExport.Register();

        // Offer an in-app exit: a TV has no window frame to close. Drops the task and the head with it, while
        // the tunnel goes on running in its own process.
        AppExitHost.Register(() => MainActivity.Current?.FinishAndRemoveTask());

        // Name what the system lets the app do in the background.
        AndroidBackgroundLimits.Register();

        var host = new Border
        {
            Child = new Avalonia.Controls.ProgressBar
            {
                IsIndeterminate = true,
                Width = 150,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        host[!Border.BackgroundProperty] = new DynamicResourceExtension("AgBgBrush");
        host.Loaded += InitializeWindow;
        _mainView = host;
        return host;

        async void InitializeWindow(object? sender, RoutedEventArgs e)
        {
            host.Loaded -= InitializeWindow;
            var (prefs, connection, preload) = await preparation.ConfigureAwait(false);
            var viewModel = await Dispatcher.UIThread.InvokeAsync(
                () => BuildMainView(host, prefs, connection), DispatcherPriority.Background);
            await preload.ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var agentClock = Stopwatch.StartNew();
                viewModel.Start();
                viewModel.General.BeginAutoUpdateChecks();
                _viewModel = viewModel;
                while (PendingImports.TryDequeue(out var text))
                {
                    viewModel.ImportFromOutside(text);
                }

                Stage("agent", agentClock);
            }, DispatcherPriority.Background);
        }
    }

    private MainWindowViewModel BuildMainView(Border host, UiPreferences prefs, AndroidAgentConnection connection)
    {
        var clock = Stopwatch.StartNew();
        _preferences = prefs;
        RequestedThemeVariant = prefs.Theme switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
        FollowSystemTheme(global::Android.App.Application.Context.Resources?.Configuration);
        Loc.Instance.ApplyStartupCulture(prefs.Language);
        var viewModel = new MainWindowViewModel(connection, prefs);
        MainActivity.ShownChanged += viewModel.WindowShown;
        MainActivity.ShownChanged += viewModel.Config.SetSubscriptionReadsEnabled;
        MainActivity.Resumed += viewModel.General.Background.Reload;
        viewModel.WindowShown(MainActivity.Shown);
        viewModel.Config.SetSubscriptionReadsEnabled(MainActivity.Shown);
        Stage("view models", clock);

        var mainView = new SharedMainView(AndroidAgentConnection.AppVersion)
        {
            DataContext = viewModel,
        };
        Stage("views", clock);

        mainView.LayoutUpdated += ReportMainContent;
        host.Child = HandFrame.Enlarged(new MobileSelectHost(mainView), UiPlatform.HandScale);
        Stage("host", clock);
        return viewModel;

        void ReportMainContent(object? sender, EventArgs e)
        {
            if (!viewModel.Home.IsReady)
            {
                return;
            }

            mainView.LayoutUpdated -= ReportMainContent;
            MainContentReady = true;
            MainActivity.Current?.ReportStartupReady();
        }
    }

    private static void RefreshHandScale(Control host)
    {
        if (host is not Border { Child: LayoutTransformControl frame })
        {
            return;
        }

        var scale = HandScale();
        if (scale != UiPlatform.HandScale)
        {
            UiPlatform.HandScale = scale;
            frame.LayoutTransform = new ScaleTransform(scale, scale);
        }
    }

    // How much over the laid-out size the head is drawn on this device.
    private static double HandScale()
    {
        if (UiPlatform.IsTelevision)
        {
            return 1;
        }

        var configuration = global::Android.App.Application.Context.Resources?.Configuration;
        var width = configuration?.SmallestScreenWidthDp ?? 0;
        return UiPlatform.WithFontScale(width >= TabletWidthDp ? TabletScale : PhoneScale, configuration?.FontScale ?? 1);
    }

    /// <summary>
    /// Takes the theme from the system night mode while the settings leave it to the system. The activity handles
    /// the ui mode change itself, so the variant is re-resolved from here and nowhere else.
    /// </summary>
    internal static void FollowSystemTheme(global::Android.Content.Res.Configuration? configuration)
    {
        if (Current is not { } app || _preferences is null || _preferences.Theme.Length > 0)
        {
            return;
        }

        var night = configuration?.UiMode & global::Android.Content.Res.UiMode.NightMask;
        var variant = night == global::Android.Content.Res.UiMode.NightYes ? ThemeVariant.Dark : ThemeVariant.Light;
        if (app.RequestedThemeVariant != variant)
        {
            app.RequestedThemeVariant = variant;
        }
    }

    /// <summary>
    /// Передаёт окну текст, пришедший от другой программы.
    /// </summary>
    internal static void ImportFromOutside(string text)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel is { } viewModel)
            {
                viewModel.ImportFromOutside(text);
            }
            else
            {
                PendingImports.Enqueue(text);
            }
        });
    }

    // Times one startup step into logcat: a weak TV spends seconds here and only the device shows which step.
    internal static void Stage(string name, Stopwatch clock)
    {
        global::Android.Util.Log.Info("AmneziaGeoStart", $"{name} {clock.ElapsedMilliseconds} ms");
        clock.Restart();
    }
}
