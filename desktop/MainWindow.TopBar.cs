using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace FinEduApp;

/// <summary>
/// Top-bar chrome: 应用 / 编辑 menus plus the mode options, living in a 40px strip that shares
/// the vertical band of the three caption buttons (CaptionButtons height = 40).
/// </summary>
public partial class MainWindow
{
    private void AppMenuClick(object sender, RoutedEventArgs e)
    {
        AppLogoutMenuItem.IsEnabled = activeAccount != null;
        AppSettingsMenuItem.IsEnabled = activeAccount != null;
        ToggleTopMenu(AppMenuButton);
    }

    private void EditMenuClick(object sender, RoutedEventArgs e) => ToggleTopMenu(EditMenuButton);

    private void ModeSelectorButtonClick(object sender, RoutedEventArgs e)
    {
        if (Modes.Visibility != Visibility.Visible || ModeSelectorButton.Visibility != Visibility.Visible) return;
        ModeDropdownPopup.IsOpen = !ModeDropdownPopup.IsOpen;
    }

    private void CloseModeDropdown()
    {
        if (ModeDropdownPopup != null) ModeDropdownPopup.IsOpen = false;
    }

    // The selector button displays only the currently selected mode (text + glyph from its RadioButton).
    private void SyncModeSelectorLabel()
    {
        if (ModeSelectorLabel == null || Modes == null) return;
        var index = Array.IndexOf(Options, mode);
        if (index < 0 || index >= Modes.Children.Count) return;
        if (Modes.Children[index] is not ContentControl item) return;
        var text = item.Content?.ToString();
        if (!string.IsNullOrWhiteSpace(text)) ModeSelectorLabel.Text = text;
        if (item.Tag is string glyph && glyph.Length > 0) ModeSelectorIcon.Text = glyph;
    }

    private void ToggleTopMenu(Button owner)
    {
        var menu = owner.ContextMenu;
        if (menu == null) return;
        foreach (var other in new[] { AppMenuButton, EditMenuButton })
            if (!ReferenceEquals(other, owner) && other.ContextMenu != null) other.ContextMenu.IsOpen = false;
        if (menu.IsOpen)
        {
            menu.IsOpen = false;
            return;
        }
        menu.PlacementTarget = owner;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void TopBarNewTaskClick(object sender, RoutedEventArgs e) => NewTask(sender, e);

    private void TopBarOpenDrawerClick(object sender, RoutedEventArgs e) => OpenFileDrawer();

    private void TopBarSettingsClick(object sender, RoutedEventArgs e) => _ = OpenSettingsAsync();

    private void TopBarLogoutClick(object sender, RoutedEventArgs e)
    {
        if (activeAccount != null) _ = LogoutAsync();
    }

    private void TopBarExitClick(object sender, RoutedEventArgs e) => Close();
}
