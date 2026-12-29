using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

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
        AppPomodoroMenuItem.IsChecked = PomodoroSettings.Load().Enabled;
        AppPomodoroMenuItem.InputGestureText = AppPomodoroMenuItem.IsChecked == true ? "✓" : "";
        ToggleTopMenu(AppMenuButton);
    }

    private void EditMenuClick(object sender, RoutedEventArgs e) => ToggleTopMenu(EditMenuButton);

    private void InitModeDropdown()
    {
        PreviewMouseDown += ModeDropdownWindowPreviewMouseDown;
        Deactivated += (_, _) => CloseModeDropdown();
        ModeSelectorButton.PreviewKeyDown += ModeDropdownKeyDown;
        ModeDropdownPopup.Child.PreviewKeyDown += ModeDropdownKeyDown;
    }

    private void ModeDropdownKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !ModeDropdownPopup.IsOpen) return;
        CloseModeDropdown();
        ModeSelectorButton.Focus();
        e.Handled = true;
    }

    private void ModeDropdownWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!ModeDropdownPopup.IsOpen) return;
        // Presses on the selector itself are handled by its Click toggle; presses inside the
        // dropdown keep it open so rows can be picked. Anything else closes it immediately.
        if (IsInsideElement(e.OriginalSource, ModeSelectorButton) ||
            IsInsideElement(e.OriginalSource, ModeDropdownPopup.Child)) return;
        CloseModeDropdown();
    }

    private void ModeSelectorButtonClick(object sender, RoutedEventArgs e)
    {
        if (Modes.Visibility != Visibility.Visible || ModeSelectorButton.Visibility != Visibility.Visible)
        {
            CloseModeDropdown();
            return;
        }
        if (ModeDropdownPopup.IsOpen)
        {
            CloseModeDropdown();
            return;
        }
        if (AppMenuButton.ContextMenu != null) AppMenuButton.ContextMenu.IsOpen = false;
        if (EditMenuButton.ContextMenu != null) EditMenuButton.ContextMenu.IsOpen = false;
        ModeDropdownPopup.IsOpen = true;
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

    private void TopBarOpenDrawerClick(object sender, RoutedEventArgs e) => ToggleFileDrawer(sender, e);

    private void TopBarSettingsClick(object sender, RoutedEventArgs e) => _ = OpenSettingsAsync();

    private void TopBarLogoutClick(object sender, RoutedEventArgs e)
    {
        if (activeAccount != null) _ = LogoutAsync();
    }

    private void TopBarExitClick(object sender, RoutedEventArgs e) => Close();
}
