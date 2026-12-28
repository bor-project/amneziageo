using Avalonia.Controls;

namespace AmneziaGeo.Ui.Controls;

internal sealed partial class SubscriptionAction : UserControl
{
    /// <summary>
    /// ctor
    /// </summary>
    public SubscriptionAction()
    {
        InitializeComponent();
    }

    internal Button ActionButton => ActionPart;
}
