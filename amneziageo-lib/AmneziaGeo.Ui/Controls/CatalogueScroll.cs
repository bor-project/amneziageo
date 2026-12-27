using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

namespace AmneziaGeo.Ui.Controls;

internal static class CatalogueScroll
{
    // Открывает карточку с начала и возвращает каталог на прежнее место.
    public static void Preserve(Control catalogue, Func<IScrollable?> findScroll)
    {
        Vector? saved = null;
        catalogue.PropertyChanged += (_, change) =>
        {
            if (change.Property != Visual.IsVisibleProperty || findScroll() is not { } scroll)
            {
                return;
            }

            if (!catalogue.IsVisible)
            {
                saved ??= scroll.Offset;
                scroll.Offset = default;
                return;
            }

            catalogue.Dispatcher.Post(() =>
            {
                if (catalogue.IsEffectivelyVisible && saved is { } offset)
                {
                    scroll.Offset = offset;
                    saved = null;
                }
            }, DispatcherPriority.Loaded);
        };
    }
}
