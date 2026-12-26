using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;

namespace AmneziaGeo.Ui.Controls;

internal sealed class LinkCard : AvaloniaObject
{
    public static readonly AttachedProperty<string?> ConfigNameProperty =
        AvaloniaProperty.RegisterAttached<LinkCard, Control, string?>("ConfigName");

    private static readonly ConditionalWeakTable<Control, ViewportWatch> Cards = new();

    static LinkCard()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
        {
            ConfigNameProperty.Changed.AddClassHandler<Control>(OnNameChanged);
        }
    }

    public static string? GetConfigName(Control control) => control.GetValue(ConfigNameProperty);

    public static void SetConfigName(Control control, string? value) => control.SetValue(ConfigNameProperty, value);

    private static void OnNameChanged(Control control, AvaloniaPropertyChangedEventArgs change)
    {
        Cards.GetValue(control, static item => new ViewportWatch(item));
    }

    private sealed class ViewportWatch
    {
        private readonly Control _control;
        private LinkCardWatch? _watch;
        private Rect _viewport;
        private Visual[] _ancestors = [];

        /// <summary>
        /// ctor
        /// </summary>
        public ViewportWatch(Control control)
        {
            _control = control;
            _control.AttachedToVisualTree += (_, _) => Attach();
            _control.DetachedFromVisualTree += (_, _) => Detach();
            _control.EffectiveViewportChanged += OnViewportChanged;
            _control.PropertyChanged += (_, change) =>
            {
                if (change.Property == ConfigNameProperty || change.Property == Visual.IsVisibleProperty)
                {
                    Sync();
                }
            };
            if (control.IsAttachedToVisualTree())
            {
                Attach();
            }
        }

        public void Attach()
        {
            var owner = _control.FindAncestorOfType<MainView>();
            _watch = (owner?.DataContext as MainWindowViewModel)?.Home.CardLinks;
            Sync();
        }

        private void Detach()
        {
            _watch?.Show(this, null);
            _watch = null;
            _viewport = default;
            StopTrackingAncestors();
        }

        private void OnViewportChanged(object? sender, EffectiveViewportChangedEventArgs change)
        {
            _viewport = change.EffectiveViewport;
            Sync();
        }

        private void Sync()
        {
            if (_watch is null)
            {
                return;
            }

            var bounds = new Rect(_control.Bounds.Size);
            var overlap = _viewport.Intersect(bounds);
            var inViewport = overlap.Width > 0 && overlap.Height > 0;
            if (inViewport && _ancestors.Length == 0)
            {
                _ancestors = _control.GetVisualAncestors().ToArray();
                foreach (var visual in _ancestors)
                {
                    visual.PropertyChanged += OnAncestorChanged;
                }
            }
            else if (!inViewport)
            {
                StopTrackingAncestors();
            }

            var visible = inViewport && _control.IsVisible && _ancestors.All(visual => visual.IsVisible);
            var name = visible ? GetConfigName(_control) : null;
            _watch.Show(this, name);
        }

        private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
        {
            if (change.Property == Visual.IsVisibleProperty)
            {
                Sync();
            }
        }

        private void StopTrackingAncestors()
        {
            foreach (var visual in _ancestors)
            {
                visual.PropertyChanged -= OnAncestorChanged;
            }

            _ancestors = [];
        }
    }
}
