using System.Windows;
using System.Windows.Controls;

namespace FinEduApp;

[Flags]
internal enum CoachAccess { Ask = 0, Send = 1, Write = 2, All = Send | Write }

public partial class CoachPermissions : UserControl
{
    internal event Action<CoachAccess>? Changed;
    internal event Action? Dismissed;

    public CoachPermissions()
    {
        InitializeComponent();
        Motion.OnShow(Details);
    }

    internal void Open(CoachAccess access)
    {
        var selected = access switch { CoachAccess.Ask => AskAlways, CoachAccess.All => AllowAll, _ => Custom };
        selected.IsChecked = true;
        AutoSend.IsChecked = access.HasFlag(CoachAccess.Send);
        AutoWrite.IsChecked = access.HasFlag(CoachAccess.Write);
        Details.Visibility = selected == Custom ? Visibility.Visible : Visibility.Collapsed;
        Choices.Visibility = Visibility.Visible;
        Visibility = Visibility.Visible;
        selected.Focus();
    }

    private void Choose(object sender, RoutedEventArgs e)
    {
        if (!IsVisible) return;
        if (sender == AskAlways) { Changed?.Invoke(CoachAccess.Ask); return; }
        Choices.Visibility = sender == Custom ? Visibility.Visible : Visibility.Collapsed;
        Details.Visibility = Visibility.Visible;
    }

    private void Cancel(object sender, RoutedEventArgs e) => Dismissed?.Invoke();

    private void Apply(object sender, RoutedEventArgs e)
    {
        var custom = (AutoSend.IsChecked == true ? CoachAccess.Send : CoachAccess.Ask) |
                     (AutoWrite.IsChecked == true ? CoachAccess.Write : CoachAccess.Ask);
        Changed?.Invoke(AllowAll.IsChecked == true ? CoachAccess.All : Custom.IsChecked == true ? custom : CoachAccess.Ask);
    }
}
