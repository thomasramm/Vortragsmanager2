namespace Vortragsmanager.Maui;

internal static class ButtonIcons
{
    internal static Button Set(Button button, string icon, int spacing = 6)
    {
        button.ImageSource = $"ui_{icon}.png";
        button.ContentLayout = new Button.ButtonContentLayout(Button.ButtonContentLayout.ImagePosition.Left, spacing);
        return button;
    }

    internal static void Describe(Button button, string description)
    {
        SemanticProperties.SetDescription(button, description);
        ToolTipProperties.SetText(button, description);
    }
}
