using Avalonia.Controls;

namespace AmneziaGeo.Ui.Controls;

/// <summary>
/// Размещает метки карточки слева и кнопки действий справа.
/// </summary>
internal sealed class CardFooter : Grid
{
    /// <summary>
    /// ctor
    /// </summary>
    public CardFooter()
    {
        ColumnDefinitions = new ColumnDefinitions("*,Auto");
        ColumnSpacing = 8;
    }

    // Сохраняет размеры строки под панелью перемещения.
    public void SetReordering(bool active)
    {
        Opacity = active ? 0 : 1;
        IsEnabled = !active;
        IsHitTestVisible = !active;
    }
}
