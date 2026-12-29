using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using FinEduApp;
using FinEduTests;

namespace QuoteChecks;

internal static partial class Program
{
    // m02066: time-boxed attempt to drive the real native file picker. Only windows that belong
    // to THIS test process and are owned by this isolated MainWindow are ever inspected or typed
    // into; the only path typed is a synthetic temp file created by this test. No screenshots,
    // no listing of real folders.
    private static void RealAttachPickerAcceptance()
    {
        var savedCursor = RealInputNative.SaveCursor();
        var tmpDir = Path.Combine(Path.GetTempPath(), "finedu-stage10-picker-" + Guid.NewGuid().ToString("N"));
        UiSession? session = null;
        try
        {
            Directory.CreateDirectory(tmpDir);
            var tmpFile = Path.Combine(tmpDir, "虚构附件-系统选择器.txt");
            File.WriteAllText(tmpFile, "虚构附件内容：仅用于系统选择器核验，不含任何真实资料。");
            session = new UiSession(teacher: false);
            var main = session.Main;
            RealInputNative.MakeVisibleOnScreen(main);
            Assert(RealInputNative.GetForegroundWindow() == new WindowInteropHelper(main).Handle, "isolated FinEdu MainWindow is foreground");
            var pid = Process.GetCurrentProcess().Id;
            var hwnd = new WindowInteropHelper(main).Handle;

            var capType = Product.GetType("FinEduApp.ModelCapabilities", true)!;
            var modelType = Product.GetType("FinEduApp.ModelInfo", true)!;
            var caps = Activator.CreateInstance(capType, new object?[] { true, true })!;
            var model = Activator.CreateInstance(modelType, new object?[] { "ui-all", "All", new[] { "low" }, "low", null, null, caps })!;
            typeof(MainWindow).GetField("selectedModel", InstanceAny)!.SetValue(main, model);
            Invoke(main, "RefreshAttachmentMenu");
            Pump(120);
            var attachFile = (MenuItem)main.FindName("AttachFileItem")!;
            Assert(attachFile.IsEnabled, "上传文件 command is enabled for the synthetic file-capable model");

            var entries = (IList)GetField(main, "entries")!;
            var beforeEntries = entries.Count;
            var prompt = (TextBox)main.FindName("Prompt")!;
            prompt.Text = "picker-draft-123";
            prompt.CaretIndex = prompt.Text.Length;
            var pending = (IList)GetField(main, "pendingAttachments")!;
            Assert(pending.Count == 0, "fresh isolated window starts with no pending attachments");

            // Runs OpenFileDialog.ShowDialog synchronously on the UI thread (blocks); a helper
            // thread drives ONLY the dialog that is owned by this window in this process.
            bool OpenAndDrive(bool chooseFile, int timeoutSeconds, out string info)
            {
                IntPtr dialog = IntPtr.Zero;
                var driven = false;
                string error = "";
                string diag = "";
                var t = new Thread(() =>
                {
                    try
                    {
                        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
                        while (DateTime.UtcNow < deadline && dialog == IntPtr.Zero)
                        {
                            dialog = RealInputNative.FindOwnedDialog(pid, hwnd, "选择文件", out diag);
                            if (dialog == IntPtr.Zero) dialog = RealInputNative.FindOwnedDialog(pid, hwnd, "", out diag);
                            if (dialog == IntPtr.Zero) Thread.Sleep(150);
                        }
                        if (dialog == IntPtr.Zero) { error = "owned dialog not found within " + timeoutSeconds + "s"; return; }
                        RealInputNative.FocusDialog(dialog);
                        Thread.Sleep(350);
                        if (!RealInputNative.IsForeground(dialog)) { error = "owned dialog did not become foreground; not sending input"; return; }
                        if (chooseFile)
                        {
                            // Alt+N focuses the 文件名 field of the standard 选择文件 dialog.
                            RealInputNative.Vk(0x12, false); RealInputNative.Vk(0x4E, false); RealInputNative.Vk(0x4E, true); RealInputNative.Vk(0x12, true);
                            Thread.Sleep(300);
                            RealInputNative.Vk(0x11, false); RealInputNative.Vk(0x41, false); RealInputNative.Vk(0x41, true); RealInputNative.Vk(0x11, true);
                            Thread.Sleep(150);
                            RealInputNative.TypeUnicode(tmpFile);
                            Thread.Sleep(400);
                            RealInputNative.Vk(0x0D, false); RealInputNative.Vk(0x0D, true);
                        }
                        else
                        {
                            RealInputNative.Vk(0x1B, false); RealInputNative.Vk(0x1B, true); // Esc cancels the picker
                        }
                        driven = true;
                        // If the dialog ignores the key (unexpected layout), close ONLY our owned dialog.
                        for (var i = 0; i < 30 && RealInputNative.IsVisibleWindow(dialog); i++) Thread.Sleep(150);
                        if (RealInputNative.IsVisibleWindow(dialog)) RealInputNative.CloseOwnedDialog(dialog);
                    }
                    catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }
                });
                t.IsBackground = true;
                t.Start();
                Thread.Sleep(200);
                Exception? uiError = null;
                try { Invoke(main, "PickFilesClick", main, new RoutedEventArgs()); }
                catch (Exception ex) { uiError = ex; }
                t.Join(20000);
                Pump(500);
                info = $"choose={chooseFile} dialogHwnd={dialog} driven={driven} error={error} diag=[{diag}] uiError={uiError?.Message ?? "-"}";
                return dialog != IntPtr.Zero && driven;
            }

            // ---- 1) open native picker, choose the synthetic temp file with real OS keyboard, Enter ----
            var opened1 = OpenAndDrive(true, 8, out var info1);
            Console.WriteLine("INFO picker#1 " + info1);
            Assert(opened1, "owned native 选择文件 dialog was located and driven for selection");
            Assert(pending.Count == 1, "native picker selection added exactly one pending attachment (got " + pending.Count + ")");
            Assert((string)GetProp(pending[0], "Name")! == Path.GetFileName(tmpFile), "pending attachment carries the chosen synthetic file name");
            var bar = (FrameworkElement)main.FindName("AttachmentBar")!;
            Assert(bar.Visibility == Visibility.Visible, "AttachmentBar appears after native picker selection");
            Assert(prompt.Text == "picker-draft-123", "native picker selection keeps the typed draft");

            // ---- 2) real left click remove the attachment ----
            var remove = Descendants<Button>(bar).First(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "AttachmentRemove" && b.IsVisible && b.ActualWidth > 0);
            RealInputNative.LeftClick(RealInputNative.Center(remove));
            Pump(400);
            Assert(pending.Count == 0 && bar.Visibility != Visibility.Visible, "real left click cancels the picked attachment");

            // ---- 3) open native picker again and press Esc -> no new attachment ----
            var opened2 = OpenAndDrive(false, 8, out var info2);
            Console.WriteLine("INFO picker#2 " + info2);
            Assert(opened2, "owned native 选择文件 dialog was located and Esc was sent for cancel");
            Assert(pending.Count == 0, "cancelling the native picker adds no attachment (pending=" + pending.Count + ")");
            Assert(bar.Visibility != Visibility.Visible, "AttachmentBar stays hidden after picker cancel");
            Assert(prompt.Text == "picker-draft-123", "picker cancel keeps the typed draft");

            // ---- zero sends: no conversation/message was created, nothing is waiting to send ----
            Assert(entries.Count == beforeEntries, "picker add/remove/cancel sent nothing (entries unchanged " + beforeEntries + " -> " + entries.Count + ")");
            Assert(GetField(main, "pendingSend") == null, "no pending send exists after picker add/remove/cancel");
            Console.WriteLine("INFO zero sends confirmed: entriesCount=" + entries.Count + " pendingSend=null promptDraftKept=true");
            Console.WriteLine("INFO only this test process/this window-owned dialog was inspected or sent keys; typed path was the synthetic temp file only; no folder listing or screenshot read.");
        }
        finally
        {
            try { session?.Dispose(); } catch { }
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            RealInputNative.RestoreCursor(savedCursor);
        }
    }
}
