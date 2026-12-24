using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace FinEduApp;

/// <summary>
/// Masked API key input. The full key is kept in a SecureString and the visible TextBox only
/// receives KeyMask.Preview output (at most the first 6 characters plus a fixed-width mask).
/// The control exposes only Value (a copy), HasValue and Clear(); it never returns plain text.
/// </summary>
public partial class MaskedApiKeyBox : UserControl
{
    public const int MaxLength = 512;

    private readonly SecureString secret = new();

    private int visiblePrefix = KeyMask.VisiblePrefix;
    private bool clampPrefixToHalf;

    /// <summary>How many leading characters stay readable; a short custom key shows fewer.</summary>
    public int VisiblePrefix
    {
        get => visiblePrefix;
        set { visiblePrefix = Math.Max(0, value); Render(); }
    }

    /// <summary>
    /// Never reveal more than half of a short secret: a one- or two-character key would otherwise
    /// be shown in full by its own mask. DeepSeek keys keep the fixed prefix.
    /// </summary>
    public bool ClampPrefixToHalf
    {
        get => clampPrefixToHalf;
        set { clampPrefixToHalf = value; Render(); }
    }

    /// <summary>Readable characters for the current secret length.</summary>
    private int VisibleCount()
    {
        var visible = Math.Min(secret.Length, visiblePrefix);
        return clampPrefixToHalf ? Math.Min(visible, secret.Length / 2) : visible;
    }

    public MaskedApiKeyBox()
    {
        InitializeComponent();
        // handledEventsToo: the read-only TextBox class handlers must not swallow real typing.
        Display.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);
        Display.AddHandler(UIElement.PreviewTextInputEvent, new TextCompositionEventHandler(OnPreviewTextInput), true);
        Display.PreviewDrop += SuppressDrop;
        Display.PreviewDragOver += SuppressDrop;
        Display.PreviewDragEnter += SuppressDrop;
        Display.AddHandler(CommandManager.PreviewExecutedEvent, new ExecutedRoutedEventHandler(OnPreviewExecuted));
        DataObject.AddPastingHandler(Display, SuppressPaste);
        Unloaded += (_, _) => Clear();
        Render();
    }

    /// <summary>Invisible source of the value in the UI tree; supplied for accessibility and tests.</summary>
    public string InputAutomationId
    {
        get => AutomationProperties.GetAutomationId(Display);
        set => AutomationProperties.SetAutomationId(Display, value);
    }

    public string InputName
    {
        get => AutomationProperties.GetName(Display);
        set => AutomationProperties.SetName(Display, value);
    }

    public string Placeholder
    {
        get => PlaceholderText.Text;
        set { PlaceholderText.Text = value; PlaceholderText.Visibility = secret.Length == 0 ? Visibility.Visible : Visibility.Collapsed; }
    }

    /// <summary>A copy of the secret; the caller must dispose it.</summary>
    public SecureString Value => secret.Copy();

    public bool HasValue => secret.Length > 0;

    public event EventHandler? ValueChanged;

    public void Clear()
    {
        if (secret.Length == 0) { Render(); return; }
        secret.Clear();
        Render();
    }

    private void FocusInput(object sender, MouseButtonEventArgs e)
    {
        if (!Display.IsKeyboardFocusWithin) Display.Focus();
    }

    private static void SuppressDrop(object sender, DragEventArgs e) => e.Handled = true;

    private static void SuppressPaste(object sender, DataObjectPastingEventArgs e) => e.CancelCommand();

    private void OnPreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        // Block the built-in clipboard commands as well as the keyboard shortcuts below;
        // selecting all and deleting remains available.
        if (e.Command == ApplicationCommands.Copy || e.Command == ApplicationCommands.Cut ||
            e.Command == ApplicationCommands.Paste) e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if ((ctrl && key == Key.V) || (shift && key == Key.Insert))
        {
            e.Handled = true;
            PasteClipboard();
            return;
        }
        if (ctrl && key is Key.C or Key.X)
        {
            e.Handled = true;
            return;
        }
        if (ctrl && key == Key.A)
        {
            e.Handled = true;
            Display.SelectAll();
            return;
        }
        if (ctrl && key is Key.Z or Key.Y)
        {
            e.Handled = true;
            return;
        }
        if (key == Key.Back)
        {
            e.Handled = true;
            if (Display.SelectionLength > 0) DeleteSelection();
            else if (secret.Length > 0) { secret.RemoveAt(secret.Length - 1); Render(); }
            return;
        }
        if (key == Key.Delete)
        {
            e.Handled = true;
            if (Display.SelectionLength > 0) DeleteSelection();
            return;
        }
        if (key == Key.Space) e.Handled = true;
    }

    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = true;
        if (secret.IsReadOnly()) return;
        var accepted = new string(e.Text.Where(c => c is >= (char)33 and <= (char)126).ToArray());
        if (accepted.Length > 0) ReplaceSelection(accepted);
    }

    private void PasteClipboard()
    {
        string raw;
        try
        {
            if (!Clipboard.ContainsText()) return;
            raw = Clipboard.GetText();
        }
        catch (COMException) { return; }
        var cleaned = KeyMask.Clean(raw);
        if (cleaned == null) return;
        ReplaceSelection(cleaned);
    }

    private (int Start, int End) SelectionRange()
    {
        var length = secret.Length;
        var visible = VisibleCount();
        var start = Display.SelectionStart;
        var end = start + Display.SelectionLength;
        if (end <= visible) return (Math.Min(start, length), Math.Min(end, length));
        // The selection reaches into the fixed mask region: treat everything from its start to the end as selected.
        return (Math.Min(start, visible), length);
    }

    private void DeleteSelection()
    {
        var (start, end) = SelectionRange();
        for (var i = end - 1; i >= start; i--) secret.RemoveAt(i);
        Render();
    }

    private void ReplaceSelection(string text)
    {
        var start = secret.Length;
        var end = secret.Length;
        if (Display.SelectionLength > 0) (start, end) = SelectionRange();
        for (var i = end - 1; i >= start; i--) secret.RemoveAt(i);
        var position = start;
        foreach (var c in text)
        {
            if (secret.Length >= MaxLength) break;
            secret.InsertAt(position++, c);
        }
        Render();
    }

    /// <summary>Reads only the first few characters; the unmanaged copy is zeroed and freed immediately.</summary>
    private string ReadPrefix(int count)
    {
        if (count <= 0) return "";
        var ptr = Marshal.SecureStringToGlobalAllocUnicode(secret);
        try
        {
            var chars = new char[count];
            for (var i = 0; i < count; i++) chars[i] = (char)Marshal.ReadInt16(ptr, i * 2);
            return new string(chars);
        }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(ptr); }
    }

    private void Render()
    {
        var visible = VisibleCount();
        var prefix = ReadPrefix(visible);
        var preview = KeyMask.Preview(secret.Length, i => prefix[i], visible) ?? "";
        Display.Text = preview;
        PlaceholderText.Visibility = secret.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Display.CaretIndex = preview.Length;
        Display.SelectionLength = 0;
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }
}
