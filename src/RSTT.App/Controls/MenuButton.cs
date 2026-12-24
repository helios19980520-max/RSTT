using System.Windows.Controls.Primitives;

namespace RSTT.App.Controls;

/// <summary>A button that opens its context menu below itself.</summary>
public sealed class MenuButton : System.Windows.Controls.Button
{
    protected override void OnClick()
    {
        base.OnClick();
        if (ContextMenu is { } menu)
        {
            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.Bottom;
            menu.DataContext = DataContext;
            menu.IsOpen = true;
        }
    }
}
