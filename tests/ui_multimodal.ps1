# Multimodal composer UI smoke. Run after a Release build, with FinEdu closed.
# Starts the real Release client against tests/multimodal_mock.py in an isolated sandbox:
# no network, no real key, isolated LOCALAPPDATA.
using namespace System.Windows.Automation
param([string]$EvidenceDir)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing

$repo = Split-Path $PSScriptRoot
$exe = Join-Path $repo 'desktop\bin\Release\net8.0-windows\FinEduApp.exe'
if (!(Test-Path $exe)) { throw 'Release build missing: run dotnet build desktop/FinEduApp.csproj -c Release first.' }
$repoBin = (Join-Path $repo 'desktop\bin').TrimEnd('\') + '\'
$running = @(Get-Process FinEduApp -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and $_.Path.StartsWith($repoBin, [System.StringComparison]::OrdinalIgnoreCase) })
if ($running.Count -gt 0) { throw 'Close the FinEdu instance started from this checkout before testing.' }
if ($EvidenceDir) {
    $EvidenceDir = [IO.Path]::GetFullPath($EvidenceDir)
    $null = New-Item -ItemType Directory -Force -Path $EvidenceDir
}
. (Join-Path $PSScriptRoot 'ui_sandbox.ps1')
$base = (New-UiSandboxRoot 'finedu-mm').FullName

function Start-TestApp([string]$suffix = '') {
    $data = New-Item -ItemType Directory -Force -Path (Join-Path $base "data$suffix")
    $null = Initialize-UiSandboxFiles $data.FullName
    $sandbox = Join-Path $base "sandbox$suffix"
    $null = New-Item -ItemType Directory -Path "$sandbox\backend", "$sandbox\.venv\Scripts" -Force
    Copy-Item (Split-Path $exe) "$sandbox\bin" -Recurse
    Copy-Item "$repo\.venv\Scripts\python.exe" "$sandbox\.venv\Scripts"
    Copy-Item "$repo\.venv\pyvenv.cfg" "$sandbox\.venv"
    Copy-Item "$repo\backend\__init__.py" "$sandbox\backend"
    Copy-Item "$repo\tests\multimodal_mock.py" "$sandbox\backend\__main__.py"
    $info = [Diagnostics.ProcessStartInfo]::new("$sandbox\bin\FinEduApp.exe")
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $sandbox
    $info.EnvironmentVariables['LOCALAPPDATA'] = $data.FullName
    $info.EnvironmentVariables['__COMPAT_LAYER'] = 'DPIUNAWARE'
    $info.EnvironmentVariables['FINEDU_DEEPSEEK_KEY'] = 'sk-unit-test-only'
    $info.EnvironmentVariables['FINEDU_TEST_ROOT'] = $repo
    if ($suffix -eq '2') { $info.EnvironmentVariables['FINEDU_TEST_NO_VISION'] = '1' }
    $info.EnvironmentVariables['TEMP'] = $sandbox
    $info.EnvironmentVariables['TMP'] = $sandbox
    return [Diagnostics.Process]::Start($info)
}

function Wait-For([scriptblock]$check, $message, [int]$seconds = 30) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        if ($app.HasExited) { throw "Unexpected exit: $message" }
        try { $result = & $check; if ($result) { return $result } } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $deadline)
    $names = @((Get-AppWindows) | ForEach-Object { $_.Current.Name }) -join ' | '
    throw "Timeout: $message (windows: $names)"
}

function Get-AppWindows {
    $filter = [AndCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id),
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Window))
    return @([AutomationElement]::RootElement.FindAll([TreeScope]::Descendants, $filter))
}

function Get-Root {
    $filter = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id)
    $windows = @([AutomationElement]::RootElement.FindAll([TreeScope]::Children, $filter) | Where-Object {
        $_.Current.ControlType -eq [ControlType]::Window -and $_.Current.Name })
    if ($windows.Count -eq 1) { return $windows[0] }
}

function Find-Control($id) {
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id)
    try { $found = $root.FindFirst([TreeScope]::Descendants, $condition) } catch [ElementNotAvailableException] { $found = $null }
    if ($found -and !$found.Current.IsOffscreen) { return $found }
    foreach ($window in (Get-AppWindows)) {
        try { $found = $window.FindFirst([TreeScope]::Descendants, $condition) } catch [ElementNotAvailableException] { continue }
        if ($found -and !$found.Current.IsOffscreen) { return $found }
    }
    return $null
}

function Find-ControlAnywhere($id) {
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id)
    if ($root) {
        try { $found = $root.FindFirst([TreeScope]::Descendants, $condition) } catch [ElementNotAvailableException] { $found = $null }
        if ($found) { return $found }
    }
    return $null
}

function Is-Shown($id) {
    $control = Find-Control $id
    if (!$control) { return $false }
    $rect = $control.Current.BoundingRectangle
    return ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$control.Current.IsOffscreen)
}

function Click($id) {
    $control = Find-Control $id
    if (!$control) { $control = Find-ControlAnywhere $id }
    $control.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

function Find-MenuItem($id) {
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id)
    $filter = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id)
    foreach ($window in [AutomationElement]::RootElement.FindAll([TreeScope]::Children, $filter)) {
        try { $item = $window.FindFirst([TreeScope]::Descendants, $condition) } catch [ElementNotAvailableException] { continue }
        if ($item -and !$item.Current.IsOffscreen) { return $item }
    }
}

function Ensure-Native {
    if ('FinEduMmMouse' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public class FinEduMmMouse {
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);
    public static IntPtr FindWindowByTitle(uint pid, string part) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) => {
            uint owner; GetWindowThreadProcessId(h, out owner);
            if (owner != pid || !IsWindowVisible(h)) return true;
            var sb = new StringBuilder(512); GetWindowText(h, sb, sb.Capacity);
            if (sb.ToString().IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
'@ -ReferencedAssemblies System.Drawing
}

function Send-KeysTo([IntPtr]$handle, [string]$keys) {
    Ensure-Native
    [FinEduMmMouse]::SetForegroundWindow($handle) | Out-Null
    Start-Sleep -Milliseconds 300
    [System.Windows.Forms.SendKeys]::SendWait($keys)
    Start-Sleep -Milliseconds 300
}

function Sign-In($name, $password) {
    $account = Find-Control AccountBox
    $account.GetCurrentPattern([ValuePattern]::Pattern).SetValue($name)
    Start-Sleep -Milliseconds 150
    Ensure-Native
    [FinEduMmMouse]::SetForegroundWindow([IntPtr]$root.Current.NativeWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 200
    $secret = Find-Control Password
    $rect = $secret.Current.BoundingRectangle
    $x = [int]($rect.Left + $rect.Width / 2); $y = [int]($rect.Top + $rect.Height / 2)
    [FinEduMmMouse]::SetCursorPos($x, $y) | Out-Null
    Start-Sleep -Milliseconds 120
    [FinEduMmMouse]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [FinEduMmMouse]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 200
    [System.Windows.Forms.SendKeys]::SendWait($password)
    Start-Sleep -Milliseconds 250
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    Start-Sleep -Milliseconds 250
}

function Set-Prompt([string]$text) {
    (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).SetValue($text)
    Start-Sleep -Milliseconds 150
}

function Wait-Dialog([string]$title) {
    Ensure-Native
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $handle = [FinEduMmMouse]::FindWindowByTitle([uint32]$app.Id, $title)
        if ($handle -ne [IntPtr]::Zero) { return [AutomationElement]::FromHandle($handle) }
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "File dialog not found: $title"
}

function Add-ViaMenu([string]$itemId, [string]$dialogTitle, [string]$path, [int]$expectedChips) {
    Click ChatActions
    $item = Wait-For { Find-MenuItem $itemId } "menu item $itemId"
    if (!$item.Current.IsEnabled) { throw "Menu item $itemId is disabled unexpectedly." }
    Ensure-Native
    [FinEduMmMouse]::SetForegroundWindow([IntPtr]$root.Current.NativeWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 250
    $downs = if ($itemId -eq 'AttachImageItem') { 1 } else { 2 }
    [System.Windows.Forms.SendKeys]::SendWait((('{DOWN}' * $downs) + '{ENTER}'))
    $dialog = Wait-Dialog $dialogTitle
    $edit = $null
    try {
        $edit = $dialog.FindFirst([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, '1148'))
    } catch [ElementNotAvailableException] { }
    if (!$edit) {
        try {
            $edit = $dialog.FindFirst([TreeScope]::Descendants,
                [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Edit))
        } catch [ElementNotAvailableException] { }
    }
    if ($edit) {
        $edit.GetCurrentPattern([ValuePattern]::Pattern).SetValue($path)
        Start-Sleep -Milliseconds 200
    } else {
        [System.Windows.Forms.SendKeys]::SendWait($path)
        Start-Sleep -Milliseconds 200
    }
    [FinEduMmMouse]::SetForegroundWindow([IntPtr]$dialog.Current.NativeWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 200
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    $null = Wait-For { [FinEduMmMouse]::FindWindowByTitle([uint32]$app.Id, $dialogTitle) -eq [IntPtr]::Zero } 'dialog closed' 15
    $null = Wait-For {
        $list = Find-ControlAnywhere AttachmentList
        if (!$list) { return $false }
        $buttons = @($list.FindAll([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'AttachmentRemove')))
        $buttons.Count -ge $expectedChips
    } "attachment chip $expectedChips"
}

function Add-Type-SaveShot {
    if ('FinEduMmPreview' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduMmPreview {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window, out System.Drawing.Rectangle rect);
}
'@ -ReferencedAssemblies System.Drawing
}

function Save-Evidence([string]$name) {
    if (!$EvidenceDir) { return }
    Add-Type-SaveShot
    Start-Sleep -Milliseconds 300
    $window = [IntPtr]$root.Current.NativeWindowHandle
    $bounds = [Drawing.Rectangle]::Empty
    if (![FinEduMmPreview]::GetClientRect($window, [ref]$bounds)) { return }
    $image = [Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
    $graphics = [Drawing.Graphics]::FromImage($image)
    $dc = $graphics.GetHdc()
    try { if (![FinEduMmPreview]::PrintWindow($window, $dc, 2)) { return } }
    finally { $graphics.ReleaseHdc($dc); $graphics.Dispose() }
    try { $image.Save((Join-Path $EvidenceDir $name), [Drawing.Imaging.ImageFormat]::Png) }
    finally { $image.Dispose() }
}

function Stop-App {
    if ($app -and !$app.HasExited) {
        $null = $app.CloseMainWindow()
        if (!$app.WaitForExit(10000)) { $app.Kill() }
    }
}

function Has-VisibleText([string]$needle) {
    try {
        $all = $root.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)
        foreach ($element in $all) {
            try { if ($element.Current.Name -like "*$needle*") { return $true } } catch [ElementNotAvailableException] { }
        }
    } catch [ElementNotAvailableException] { }
    return $false
}

$app = $null
try {
    # 1. Online model reporting image + file capabilities: attach an image and a document, then send.
    $app = Start-TestApp ''
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name) { $w } } 'login window'
    $null = Wait-For { (Find-Control LoginButton).Current.IsEnabled } 'local backend'
    Sign-In teacher teacher
    Start-Sleep -Milliseconds 1000
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name -like '*教育工作台*') { $w } } 'main window'
    $null = Wait-For { (Find-Control Account).Current.Name -like '*teacher*' } 'teacher session'

    $pngPath = Join-Path $base 'photo.png'
    $txtPath = Join-Path $base 'note.txt'
    [IO.File]::WriteAllBytes($pngPath, [byte[]](0x89,0x50,0x4E,0x47,0x0D,0x0A,0x1A,0x0A,0,0,0,0,0,0,0,0))
    [IO.File]::WriteAllText($txtPath, '这是测试文本附件。', [Text.Encoding]::UTF8)

    Add-ViaMenu 'AttachImageItem' '选择图片' $pngPath 1
    Add-ViaMenu 'AttachFileItem' '选择文件' $txtPath 2
    $null = Wait-For { Is-Shown AttachmentBar } 'attachment bar visible'
    Save-Evidence '01-multimodal-attachments.png'

    Set-Prompt '请识别这两个附件。'
    $null = Wait-For { (Find-Control Run).Current.IsEnabled } 'run enabled with attachments'
    Click Run
    $null = Wait-For { Has-VisibleText '已收到附件：图片 1 个，文件 1 个。' } 'multimodal answer' 30
    $null = Wait-For { !(Find-ControlAnywhere AttachmentRemove) } 'attachment chips cleared after send' 10
    Save-Evidence '02-multimodal-answer.png'
    Stop-App

    # 2. API reports a text-only model: attach actions stay disabled and the menu explains why.
    $app = Start-TestApp '2'
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name) { $w } } 'login window (text-only)'
    $null = Wait-For { (Find-Control LoginButton).Current.IsEnabled } 'local backend (text-only)'
    Sign-In teacher teacher
    Start-Sleep -Milliseconds 1000
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name -like '*教育工作台*') { $w } } 'main window (text-only)'
    $null = Wait-For { (Find-Control Account).Current.Name -like '*teacher*' } 'teacher session (text-only)'
    $null = Wait-For { (Find-Control ModelPill).Current.Name -like '*Mock 多模态*' } 'model catalog loaded'
    Click ChatActions
    $imageItem = Wait-For { Find-MenuItem 'AttachImageItem' } 'image menu item'
    $fileItem = Wait-For { Find-MenuItem 'AttachFileItem' } 'file menu item'
    $notice = Wait-For { Find-MenuItem 'AttachNoticeItem' } 'capability notice'
    if ($imageItem.Current.IsEnabled) { throw 'Image upload enabled although API reported no image modality.' }
    if ($fileItem.Current.IsEnabled) { throw 'File upload enabled although API reported no file capability.' }
    if ($notice.Current.Name -notlike '*未声明*') { throw "Unexpected capability notice: $($notice.Current.Name)" }
    Save-Evidence '03-multimodal-capability-gated.png'
    Stop-App
    $app = $null
    'Multimodal UI smoke passed.'
} finally {
    if ($app -and !$app.HasExited) { $null = $app.CloseMainWindow(); Start-Sleep -Milliseconds 800 }
    if ($app -and !$app.HasExited) { $app.Kill() }
}
