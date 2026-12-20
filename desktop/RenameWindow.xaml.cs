using System.Windows;

namespace FinEduApp;

public partial class RenameWindow : Window
{
    internal string NewTitle { get; private set; } = "";

    internal RenameWindow(string current)
    {
        InitializeComponent();
        Motion.RevealWindow(this);
        NameBox.Text = current;
        Loaded += (_, _) => { NameBox.Focus(); NameBox.SelectAll(); };
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        var title = NameBox.Text.Trim();
        if (title.Length == 0)
        {
            Error.Text = "名称不能为空。";
            Motion.Enter(Error, 3, Motion.Reveal);
            return;
        }
        NewTitle = title;
        DialogResult = true;
    }
}
