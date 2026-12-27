# Run in Windows PowerShell after a Release build, with other FinEdu instances closed.
using namespace System.Windows.Automation
param([switch]$UpdatePreviews, [switch]$PreviewOnly, [switch]$StudyPreview, [string]$EvidenceDir, [switch]$ApprovalPreview, [switch]$SharingPreview, [switch]$OfflineCheck)

$ErrorActionPreference = 'Stop'
if ($PreviewOnly -and !$UpdatePreviews) { throw '-PreviewOnly requires -UpdatePreviews.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$repo = Split-Path $PSScriptRoot
$exe = Join-Path $repo 'desktop\bin\Release\net8.0-windows\FinEduApp.exe'
# Only a FinEduApp running from THIS checkout's build output conflicts with the test (another reviewer's
# isolated copy under %TEMP% is a separate app instance); a user's regular FinEdu from this bin must be closed.
$repoBin = (Join-Path $repo 'desktop\bin').TrimEnd('\') + '\'
$running = @(Get-Process FinEduApp -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($repoBin, [System.StringComparison]::OrdinalIgnoreCase) })
if ($running.Count -gt 0) { throw 'Close FinEdu before testing.' }
. (Join-Path $PSScriptRoot 'ui_sandbox.ps1')
$data = New-UiSandboxRoot 'FinEdu-login'
# No shared reminder file here on purpose: a registered account must use its own profile copy.
$null = Initialize-UiSandboxFiles $data.FullName -SkipReminders
if ($UpdatePreviews) {
    # Seed deterministic test-only demo accounts for screenshot refreshes. This avoids first-run
    # database creation side effects in restricted test environments; no real user data is copied.
    $seedDatabase = @'
import hashlib, os, sqlite3, sys
from pathlib import Path
root = Path(sys.argv[1]) / 'FinEduApp'
root.mkdir(parents=True, exist_ok=True)
db = sqlite3.connect(root / 'account.sqlite3')
db.execute('PRAGMA foreign_keys = ON')
db.execute('''CREATE TABLE accounts (
    username TEXT PRIMARY KEY NOT NULL,
    algorithm TEXT NOT NULL,
    iterations INTEGER NOT NULL,
    salt BLOB NOT NULL CHECK(length(salt) = 16),
    password_hash BLOB NOT NULL CHECK(length(password_hash) = 32),
    email TEXT COLLATE NOCASE UNIQUE
)''')
db.execute('''CREATE TABLE account_credentials (
    username TEXT NOT NULL,
    provider TEXT NOT NULL,
    encrypted_key BLOB,
    encryption_version INTEGER NOT NULL DEFAULT 1,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    PRIMARY KEY (username, provider),
    FOREIGN KEY (username) REFERENCES accounts(username) ON DELETE CASCADE
)''')
for username in ('teacher', 'student'):
    salt = os.urandom(16)
    digest = hashlib.pbkdf2_hmac('sha256', username.encode(), salt, 600000, dklen=32)
    db.execute('INSERT INTO accounts VALUES (?, ?, ?, ?, ?, NULL)',
               (username, 'pbkdf2_sha256', 600000, salt, digest))
db.execute('PRAGMA user_version = 3')
db.commit()
db.close()
'@
    $python = Join-Path $repo '.venv\Scripts\python.exe'
    & $python -c $seedDatabase $data.FullName
    if ($LASTEXITCODE -ne 0) { throw 'Could not prepare isolated screenshot account data.' }
}
$extraEnv = @{}
if ($EvidenceDir) {
    $EvidenceDir = [IO.Path]::GetFullPath($EvidenceDir)
    $null = New-Item -ItemType Directory -Force -Path $EvidenceDir
}

function Start-TestApp {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $repo
    $launchEnv = @{ LOCALAPPDATA = $data.FullName; __COMPAT_LAYER = 'DPIUNAWARE' }
    if ($ApprovalPreview -or $SharingPreview) {
        # Start the actual Release client against a test-only backend entry point in a private tree.
        $sandbox = $data.FullName
        $null = New-Item -ItemType Directory -Path "$sandbox\backend","$sandbox\.venv\Scripts"
        Copy-Item (Split-Path $exe) "$sandbox\bin" -Recurse
        Copy-Item "$repo\.venv\Scripts\python.exe" "$sandbox\.venv\Scripts"
        Copy-Item "$repo\.venv\pyvenv.cfg" "$sandbox\.venv"
        Copy-Item "$repo\backend\__init__.py" "$sandbox\backend"
        Copy-Item "$repo\tests\approval_mock.py" "$sandbox\backend\__main__.py"
        $info.FileName = "$sandbox\bin\FinEduApp.exe"
        $info.WorkingDirectory = $sandbox
        $launchEnv.FINEDU_TEST_ROOT = $repo
        if ($SharingPreview) { $launchEnv.FINEDU_TEST_SHARING = '1' }
        else { $launchEnv.FINEDU_DEEPSEEK_KEY = 'sk-unit-test-only' }
    }
    $environmentNames = @('LOCALAPPDATA', '__COMPAT_LAYER', 'FINEDU_DEEPSEEK_KEY', 'FINEDU_TEST_ROOT',
        'FINEDU_TEST_SHARING', 'FINEDU_MANAGED_POLICY', 'FINEDU_MANAGED_TRUST_KEY', 'FINEDU_REQUIRE_MANAGED')
    $previousEnv = @{}
    foreach ($name in $environmentNames) {
        $previousEnv[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        if ($name -eq 'FINEDU_DEEPSEEK_KEY') { [Environment]::SetEnvironmentVariable($name, $null, 'Process') }
    }
    foreach ($name in $launchEnv.Keys) { [Environment]::SetEnvironmentVariable($name, $launchEnv[$name], 'Process') }
    foreach ($name in $extraEnv.Keys) { [Environment]::SetEnvironmentVariable($name, $extraEnv[$name], 'Process') }
    try { return [Diagnostics.Process]::Start($info) }
    finally {
        foreach ($name in $environmentNames) { [Environment]::SetEnvironmentVariable($name, $previousEnv[$name], 'Process') }
        foreach ($name in $launchEnv.Keys) {
            if ($name -notin $environmentNames) { [Environment]::SetEnvironmentVariable($name, $null, 'Process') }
        }
        foreach ($name in $extraEnv.Keys) {
            if ($name -notin $environmentNames -and $name -notin $launchEnv.Keys) { [Environment]::SetEnvironmentVariable($name, $null, 'Process') }
        }
    }
}

function Wait-For([scriptblock]$check, $message) {
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    do {
        if ($app.HasExited) { throw "Unexpected exit: $message" }
        try {
            $result = & $check
            if ($result) { return $result }
        } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timeout: $message (window: $($app.MainWindowTitle), root: $($root.Current.Name), account: $((Find-Control Account).Current.Name))"
}

function Get-Root {
    $filter = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id)
    # Input-method status windows (for example Sogou's SoPY_Status pane) can share the app PID
    # and appear as top-level UIA elements. Only real titled windows identify the app window.
    $windows = @([AutomationElement]::RootElement.FindAll([TreeScope]::Children, $filter) | Where-Object {
        $_.Current.ControlType -eq [ControlType]::Window -and $_.Current.Name
    })
    if ($windows.Count -eq 1) { return $windows[0] }
}

function Find-Control($id) {
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id)
    $root.FindFirst([TreeScope]::Descendants, $condition)
}

function Click($id) {
    (Find-Control $id).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

function Click-Menu($id) {
    (Find-MenuItem $id).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

function Logout {
    # Settings and sign-out live in the account button's popup menu; signing out reopens the login dialog.
    Focus-Window
    Click Account
    $null = Wait-For { Find-MenuItem AccountMenuLogout } 'account menu logout'
    Click-Menu AccountMenuLogout
}

function Find-MenuItem($id) {
    $filter = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id)
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id)
    foreach ($window in [AutomationElement]::RootElement.FindAll([TreeScope]::Children, $filter)) {
        $item = $window.FindFirst([TreeScope]::Descendants, $condition)
        if ($item -and !$item.Current.IsOffscreen) { return $item }
    }
}

function Enable-Delegation {
    Focus-Window
    Click ModelPill
    $switch = Wait-For { Find-MenuItem AutoDelegate } 'model menu delegation switch'
    $toggle = $switch.GetCurrentPattern([TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [ToggleState]::Off) { throw 'Delegation was not off by default.' }
    $toggle.Toggle()
    $null = Wait-For { $toggle.Current.ToggleState -eq [ToggleState]::On -and
        (Find-MenuItem WorkflowCost).Current.Name -like '*8 个子代理*10 次请求*' } 'workflow request count'
    Click ModelPill
    $null = Wait-For { (Is-Shown PillWorkflow) -and !(Is-Shown WorkflowClose) } 'workflow enabled without sidebar'
}

function Click-Mouse($id) {
    # A real mouse click. UIA Invoke bypasses hit-testing, so a control that lives inside the
    # window-chrome caption band would pass the smoke test while the user cannot click it.
    if (!('FinEduMouse' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduMouse {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll")] public static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
'@ -ReferencedAssemblies System.Drawing
    }
    $element = Find-Control $id
    $rect = $element.Current.BoundingRectangle
    $x = [int]($rect.Left + $rect.Width / 2)
    $y = [int]($rect.Top + $rect.Height / 2)
    # Focus the top-level window: WPF children have no native handle of their own.
    [FinEduMouse]::SetForegroundWindow([IntPtr]$root.Current.NativeWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 200
    $window = $root.Current.BoundingRectangle
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        # Leave the control first: a tooltip that opened while the pointer rested on it would
        # swallow the click.
        [FinEduMouse]::SetCursorPos([int]($window.Left + 400), [int]($window.Top + 20)) | Out-Null
        Start-Sleep -Milliseconds 250
        [FinEduMouse]::SetCursorPos($x, $y) | Out-Null
        Start-Sleep -Milliseconds 80
        # Never click blind: the point must still belong to this app's window.
        $owner = [uint32]0
        $under = [FinEduMouse]::WindowFromPoint((New-Object System.Drawing.Point($x, $y)))
        [FinEduMouse]::GetWindowThreadProcessId($under, [ref]$owner) | Out-Null
        if ($owner -ne $app.Id) { throw "The click point is not over the FinEdu window (pid $owner)." }
        $class = New-Object System.Text.StringBuilder 256
        [FinEduMouse]::GetClassName($under, $class, 256) | Out-Null
        if ($class.ToString() -like '*ToolWindow*') { Start-Sleep -Milliseconds 400; continue }
        [FinEduMouse]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 80
        [FinEduMouse]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
        return
    }
    throw "A tooltip covered the click target: $id"
}

function Sign-In($name, $password) {
    (Find-Control AccountBox).GetCurrentPattern([ValuePattern]::Pattern).SetValue($name)
    (Find-Control Password).GetCurrentPattern([ValuePattern]::Pattern).SetValue($password)
    Click LoginButton
}

function Dismiss-TodayLanding {
    # Online students land on 今日学习 (the daily plan page) right after sign-in or account switch.
    $null = Wait-For { (Is-Shown CoachHomeClose) -and !(Is-Shown Prompt) } 'student default 今日学习 landing'
    Click CoachHomeClose
    $null = Wait-For { (Is-Shown Prompt) -and !(Is-Shown CoachHomeClose) } 'return from 今日学习 landing'
}

# The mode options moved into the top-bar dropdown (ModeDropdownPopup): they only exist in the
# automation tree while the dropdown is open, and the dropdown closes itself as soon as the window
# is deactivated. Activate the window first, read the rows at once and never keep the elements.
function Focus-Window {
    if (!('FinEduFocus' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduFocus {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
'@
    }
    [FinEduFocus]::SetForegroundWindow([IntPtr]$root.Current.NativeWindowHandle) | Out-Null
}

function Get-ModeRadios {
    $filter = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::RadioButton)
    $buttons = @()
    foreach ($element in $root.FindAll([TreeScope]::Descendants, $filter)) {
        try { if ($element.Current.BoundingRectangle.Width -gt 0) { $buttons += $element } }
        catch [ElementNotAvailableException] { }
    }
    return $buttons
}

function Open-Modes {
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $deadline) {
        $buttons = Get-ModeRadios
        if ($buttons.Count -gt 0) { return $buttons }
        $selector = Find-Control ModeSelectorButton
        if (!$selector) { throw 'Mode selector is not available.' }
        Focus-Window
        Start-Sleep -Milliseconds 120
        try { $selector.GetCurrentPattern([InvokePattern]::Pattern).Invoke() } catch { }
        Start-Sleep -Milliseconds 150
    }
    throw 'Mode dropdown did not open.'
}

function Close-Modes {
    $deadline = [DateTime]::UtcNow.AddSeconds(6)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ((Get-ModeRadios).Count -eq 0) { return }
        $selector = Find-Control ModeSelectorButton
        if (!$selector) { return }
        try { $selector.GetCurrentPattern([InvokePattern]::Pattern).Invoke() } catch { }
        Start-Sleep -Milliseconds 150
    }
    throw 'Mode dropdown did not close.'
}

# Returns the automation ids of the visible rows, in display order.
function Assert-Modes([string[]]$expected) {
    $buttons = Open-Modes
    if ($buttons.Count -ne $expected.Count) { Close-Modes; throw 'Unexpected mode count.' }
    $first = $buttons[0].Current.BoundingRectangle
    $ids = @()
    for ($i = 0; $i -lt $buttons.Count; $i++) {
        $rect = $buttons[$i].Current.BoundingRectangle
        # One column now: every row shares the left edge and the width, and rows stack downwards.
        if ($buttons[$i].Current.Name -ne $expected[$i] -or [math]::Abs($rect.Width - $first.Width) -gt 1 -or
            [math]::Abs($rect.Left - $first.Left) -gt 1 -or
            ($i -gt 0 -and $rect.Top -le $buttons[$i - 1].Current.BoundingRectangle.Top)) {
            Close-Modes
            throw "Unexpected mode layout at $i."
        }
        $ids += $buttons[$i].Current.AutomationId
    }
    Close-Modes
    return $ids
}

function Select-Mode($id) {
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $deadline) {
        $null = Open-Modes
        $radio = Find-Control $id
        if ($radio) {
            $name = $radio.Current.Name
            $radio.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
            # Picking a row closes the dropdown; wait for it so the next step never races it.
            $closed = [DateTime]::UtcNow.AddSeconds(5)
            while ((Get-ModeRadios).Count -gt 0 -and [DateTime]::UtcNow -lt $closed) { Start-Sleep -Milliseconds 100 }
            return $name
        }
        Close-Modes
        Start-Sleep -Milliseconds 150
    }
    throw "Mode option not found: $id"
}

function Test-ModeSelected($id) {
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $deadline) {
        $null = Open-Modes
        $radio = Find-Control $id
        if ($radio) {
            $selected = $radio.GetCurrentPattern([SelectionItemPattern]::Pattern).Current.IsSelected
            Close-Modes
            return $selected
        }
        Close-Modes
        Start-Sleep -Milliseconds 150
    }
    throw "Mode option not found: $id"
}

function Assert-Sidebar([bool]$collapsed) {
    $handle = Find-Control SidebarToggle
    $expectedName = if ($collapsed) { '展开侧栏' } else { '收起侧栏' }
    $expectedWidth = if ($collapsed) { 76 } else { 258 }
    $null = Wait-For {
        $r = $handle.Current.BoundingRectangle
        $window = $root.Current.BoundingRectangle
        $scale = $r.Height / 104
        $handle.Current.Name -eq $expectedName -and
            [math]::Abs($r.Left - $window.Left - $expectedWidth * $scale) -le 2 -and
            [math]::Abs($r.Top + $r.Height/2 - $window.Top - $window.Height/2) -le 2
    } "sidebar width and vertical center: $expectedName"
    if ($collapsed) {
        # The collapsed rail is icon-only: labels leave, glyphs stay and every button fits the rail.
        $window = $root.Current.BoundingRectangle
        $scale = $handle.Current.BoundingRectangle.Height / 104
        $rail = $window.Left + $expectedWidth * $scale
        foreach ($id in 'NewTaskText','AccountName','SharingLabel','Counter','ApiTitle','KeyState') {
            if (Is-Shown $id) { throw "Sidebar label still visible while collapsed: $id" }
        }
        if (!(Is-Shown NewTaskGlyph)) { throw 'Collapsed sidebar lost the new-task glyph.' }
        foreach ($id in 'NewTaskButton','Account','SharingButton') {
            $rect = (Find-Control $id).Current.BoundingRectangle
            if ($rect.Width -le 0 -or $rect.Left -lt $window.Left -or $rect.Left + $rect.Width -gt $rail + 1) {
                throw "Sidebar button does not fit the collapsed rail: $id"
            }
        }
    }
}

function Assert-Exit {
    if (!$app.WaitForExit(7000) -or $app.ExitCode -ne 0) { throw 'App did not exit cleanly.' }
    if (Get-CimInstance Win32_Process -Filter "ParentProcessId=$($app.Id) AND Name='python.exe'") {
        throw 'Backend still running.'
    }
}

function Save-Shot($path, $target = $null) {
    if (!('FinEduPreview' -as [type])) {
        Add-Type -AssemblyName System.Drawing
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduPreview {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window, out System.Drawing.Rectangle rect);
    public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out RECT rect);
}
'@ -ReferencedAssemblies System.Drawing
    }
    Start-Sleep -Milliseconds 400
    $window = if ($target) { $target.Current.NativeWindowHandle } else { $root.Current.NativeWindowHandle }
    $bounds = [Drawing.Rectangle]::Empty
    if (![FinEduPreview]::GetClientRect($window, [ref]$bounds)) { throw 'No bounds.' }
    $image = [Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
    $graphics = [Drawing.Graphics]::FromImage($image)
    $dc = $graphics.GetHdc()
    try {
        if (![FinEduPreview]::PrintWindow($window, $dc, 2)) { throw 'Capture failed.' }
    } finally {
        $graphics.ReleaseHdc($dc)
        $graphics.Dispose()
    }
    try { $image.Save($path, [Drawing.Imaging.ImageFormat]::Png) }
    finally { $image.Dispose() }
}

function Save-ScreenShot($path, $target = $null) {
    if (!('FinEduPreview' -as [type])) { throw 'Save-Shot must initialize FinEduPreview first.' }
    Start-Sleep -Milliseconds 400
    $window = if ($target) { [IntPtr]$target.Current.NativeWindowHandle } else { [IntPtr]$root.Current.NativeWindowHandle }
    $bounds = New-Object FinEduPreview+RECT
    if (![FinEduPreview]::GetWindowRect($window, [ref]$bounds)) { throw 'No window bounds.' }
    $width = $bounds.Right - $bounds.Left
    $height = $bounds.Bottom - $bounds.Top
    if ($width -le 0 -or $height -le 0) { throw 'Invalid window bounds.' }
    $image = [Drawing.Bitmap]::new($width, $height)
    $graphics = [Drawing.Graphics]::FromImage($image)
    try { $graphics.CopyFromScreen($bounds.Left, $bounds.Top, 0, 0, [Drawing.Size]::new($width, $height)) }
    finally { $graphics.Dispose() }
    try { $image.Save($path, [Drawing.Imaging.ImageFormat]::Png) }
    finally { $image.Dispose() }
}

function Save-PreviewScreen($name) {
    if (!$UpdatePreviews) { return }
    $target = Join-Path $repo $name
    $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target)
    Save-ScreenShot $target
}

function Save-PreviewWindow($name, $window) {
    if (!$UpdatePreviews) { return }
    $target = Join-Path $repo $name
    $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target)
    Save-Shot $target $window
}

function Save-Preview($name) {
    if (!$UpdatePreviews -and !($StudyPreview -and $name -match 'FinEdu-(student|workspace|coach|archive)\.png$')) { return }
    $target = Join-Path $repo $name
    $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target)
    Save-Shot $target
}

function Save-Evidence($name) {
    if (!$EvidenceDir) { return }
    Start-Sleep -Milliseconds 150
    Save-Shot (Join-Path $EvidenceDir $name)
}

function Is-Shown($id) {
    $control = Find-Control $id
    if (!$control) { return $false }
    $rect = $control.Current.BoundingRectangle
    return ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$control.Current.IsOffscreen)
}

function Find-VisibleText($name) {
    $condition = [AndCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text),
        [PropertyCondition]::new([AutomationElement]::NameProperty, $name))
    foreach ($element in $root.FindAll([TreeScope]::Descendants, $condition)) {
        $rect = $element.Current.BoundingRectangle
        if ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$element.Current.IsOffscreen) { return $element }
    }
}

function Find-VisibleByName($name) {
    $condition = [PropertyCondition]::new([AutomationElement]::NameProperty, $name)
    foreach ($element in $root.FindAll([TreeScope]::Descendants, $condition)) {
        $rect = $element.Current.BoundingRectangle
        if ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$element.Current.IsOffscreen) { return $element }
    }
}

function Assert-VisibleTextLike($pattern, $message) {
    $condition = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text)
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    do {
        $found = $false
        foreach ($element in $root.FindAll([TreeScope]::Descendants, $condition)) {
            $rect = $element.Current.BoundingRectangle
            if ($rect.Width -gt 0 -and !$element.Current.IsOffscreen -and $element.Current.Name -like $pattern) { $found = $true; break }
        }
        if ($found) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw $message
}

function Get-AppWindows {
    # The archive and report preview are in-window views now; this is only used to prove that no
    # separate Window (学习档案 / 周报 · …) is ever created while they are open.
    $filter = [AndCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id),
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Window))
    return @([AutomationElement]::RootElement.FindAll([TreeScope]::Descendants, $filter))
}

# MarkdownView (UserControl → FlowDocumentScrollViewer) is exposed to UIA as ONE Custom element whose
# Name is the whole raw markdown document; regular TextBlocks are Text elements. Archive/report bodies
# are MarkdownView, so the window text helpers below scan EVERY descendant's Name (pass the main window)
# and keep only elements that are actually laid out on screen (a collapsed page has zero-size / offscreen elements).
function Find-WindowText($window, [string]$name) {
    try {
        foreach ($element in $window.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)) {
            if ($element.Current.Name -ne $name) { continue }
            $rect = $element.Current.BoundingRectangle
            if ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$element.Current.IsOffscreen) { return $element }
        }
    } catch [ElementNotAvailableException] { }
}

function Assert-WindowTextLike($window, [string]$pattern, [string]$message) {
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        $found = $false
        try {
            foreach ($element in $window.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)) {
                $name = $element.Current.Name
                if (!$name -or $name -notlike $pattern) { continue }
                $rect = $element.Current.BoundingRectangle
                if ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$element.Current.IsOffscreen) { $found = $true; break }
            }
        } catch [ElementNotAvailableException] { }
        if ($found) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw $message
}

function Assert-WindowTextEquals($window, [string]$name, [string]$message) {
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        $found = $false
        try {
            foreach ($element in $window.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)) {
                if ($element.Current.Name -ne $name) { continue }
                $rect = $element.Current.BoundingRectangle
                if ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$element.Current.IsOffscreen) { $found = $true; break }
            }
        } catch [ElementNotAvailableException] { }
        if ($found) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw $message
}

function Assert-WindowTextAbsent($window, [string]$pattern, [string]$message) {
    try {
        foreach ($element in $window.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)) {
            $name = $element.Current.Name
            if (!$name -or $name -notlike $pattern) { continue }
            $rect = $element.Current.BoundingRectangle
            if ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$element.Current.IsOffscreen) { throw $message }
        }
    } catch [ElementNotAvailableException] { }
}

function Get-ComboSelection($id) {
    $combo = Find-Control $id
    $selected = $combo.GetCurrentPattern([SelectionPattern]::Pattern).Current.GetSelection()
    if ($selected.Count -ne 1) { return $null }
    return $selected[0].Current.Name
}

function Select-Combo($id, $itemName) {
    $combo = Find-Control $id
    $expand = $combo.GetCurrentPattern([ExpandCollapsePattern]::Pattern)
    $expand.Expand()
    $itemCondition = [AndCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem),
        [PropertyCondition]::new([AutomationElement]::NameProperty, $itemName))
    $item = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(6)
    while (!$item -and [DateTime]::UtcNow -lt $deadline) {
        $item = $combo.FindFirst([TreeScope]::Descendants, $itemCondition)
        if (!$item) {
            foreach ($window in [AutomationElement]::RootElement.FindAll([TreeScope]::Children,
                [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id))) {
                $candidate = $window.FindFirst([TreeScope]::Descendants, $itemCondition)
                if ($candidate) { $item = $candidate; break }
            }
        }
        if (!$item) { Start-Sleep -Milliseconds 100 }
    }
    if (!$item) { throw "Missing combo item: $itemName" }
    try { $item.GetCurrentPattern([SelectionItemPattern]::Pattern).Select() }
    finally { try { if ($expand.Current.ExpandCollapseState -eq [ExpandCollapseState]::Expanded) { $expand.Collapse() } } catch { } }
    $null = Wait-For { (Get-ComboSelection $id) -eq $itemName } "combo selection: $itemName"
}

function Assert-ReportDocx([string]$path) {
    if (!(Test-Path -LiteralPath $path)) { throw "Exported report docx missing: $path" }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $names = @($zip.Entries | ForEach-Object { $_.FullName })
        if ($names -notcontains 'word/document.xml') { throw 'Exported report docx has no word/document.xml.' }
        $texts = @{}
        foreach ($name in $names) {
            if ($name -like 'word/document.xml' -or $name -like 'word/header*.xml' -or $name -like 'word/footer*.xml') {
                $reader = [IO.StreamReader]::new($zip.GetEntry($name).Open(), [Text.Encoding]::UTF8)
                try { $texts[$name] = $reader.ReadToEnd() } finally { $reader.Dispose() }
            }
        }
    } finally { $zip.Dispose() }
    $doc = $texts['word/document.xml']
    $all = ($texts.Values -join "`n")
    foreach ($needle in '2026-W51 学习周报','完成率','正确率','薄弱点','错题回顾','下周建议') {
        if ($doc -notlike "*$needle*") { throw "Exported report docx is missing text: $needle" }
    }
    if ($doc -notlike '*<w:tbl>*' -and $doc -notlike '*<w:tbl *') { throw 'Exported report docx has no table.' }
    if ($doc -notlike '*<m:oMath*') { throw 'Exported report docx has no OMML formula.' }
    foreach ($forbidden in '练习卷','姓名','班级','日期') {
        if ($all -like "*$forbidden*") { throw "Exported report docx still contains worksheet wording: $forbidden" }
    }
    return @{ Entries = $names; Length = (Get-Item -LiteralPath $path).Length }
}

function Test-Sharing {
    Sign-In teacher teacher
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name -like '*教育工作台*') { $w } } 'teacher window'
    Click SharingButton
    $null = Wait-For { (Is-Shown Download_lesson) -and (Is-Shown Withdraw_lesson) } 'teacher resources'
    if ((Is-Shown Withdraw_notes) -or (Is-Shown Prompt)) { throw 'Wrong teacher actions or layered views.' }
    Save-Evidence 'sharing-teacher.png'
    Click ShareNew
    $null = Wait-For { Is-Shown SharePick } 'inline upload'
    Click SharePublish
    $null = Wait-For { (Find-Control SharingStatus).Current.Name -like '*请选择文件*' } 'missing file validation'
    Save-Evidence 'sharing-publish.png'
    Click ShareCancel
    (Find-Control ShareMine).GetCurrentPattern([TogglePattern]::Pattern).Toggle()
    $null = Wait-For { (Is-Shown Download_lesson) -and !(Is-Shown Download_notes) } 'teacher only'
    Logout
    $null = Wait-For { Find-Control Password } 'switch user'
    Sign-In student student
    $null = Wait-For { (Find-Control Account).Current.Name -eq '已登录：student' } 'student'
    Dismiss-TodayLanding
    Click SharingButton
    $null = Wait-For { (Is-Shown Download_lesson) -and (Is-Shown Withdraw_notes) } 'student resources'
    if (Is-Shown Withdraw_lesson) { throw 'Wrong student actions.' }
    Save-Evidence 'sharing-student.png'
    (Find-Control ShareSkills).GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    $null = Wait-For { (Is-Shown Download_recall) -and !(Is-Shown Download_lesson) } 'skills only'
    (Find-Control ShareAll).GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    $null = Wait-For { Is-Shown Download_notes } 'all resources'
    $search = (Find-Control ShareQuery).GetCurrentPattern([ValuePattern]::Pattern)
    $search.SetValue('主动回忆')
    Click ShareSearch
    $null = Wait-For { (Is-Shown Download_recall) -and !(Is-Shown Download_notes) } 'search'
    $search.SetValue('')
    Click ShareRefresh
    $null = Wait-For { Is-Shown Withdraw_notes } 'refreshed'
    Click Withdraw_notes
    $null = Wait-For { Is-Shown ConfirmWithdraw } 'inline removal confirmation'
    Click ConfirmWithdraw
    $null = Wait-For { (Find-Control SharingStatus).Current.Name -like '已撤回*' -and !(Is-Shown Download_notes) } 'removed own resource'
    Click SharingBack
    $null = Wait-For { (Is-Shown Prompt) -and !(Is-Shown ShareQuery) } 'return to chat'
    $null = $app.CloseMainWindow()
    Assert-Exit
    'Sharing UI smoke passed.'
}

function Test-Approval {
    Sign-In student student
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name -like '*教育工作台*') { $w } } 'main window'
    Dismiss-TodayLanding
    $modes = Assert-Modes @('学习教练','练习生成','作业点评')
    $null = Select-Mode $modes[0]
    $prompt = (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern)
    $example = '请帮我安排一周的一次函数复习计划，每天 20 分钟。'
    $prompt.SetValue($example)
    $null = Wait-For { (Find-Control Run).Current.IsEnabled } 'ready'
    Click Run
    $null = Wait-For { (Is-Shown StudyAccept) -and !(Find-Control Run).Current.IsEnabled } 'send permission'
    Save-Evidence '01-send.png'
    Click StudyDecline
    $null = Wait-For { (Find-Control Run).Current.IsEnabled -and $prompt.Current.Value -eq $example } 'decline preserves input'
    Click Run
    $null = Wait-For { Is-Shown StudyAccept } 'second request'
    $prompt.SetValue('修改后需要重新授权')
    $null = Wait-For { !(Is-Shown StudyAccept) -and (Find-Control Run).Current.IsEnabled } 'edit invalidates request'
    $file = Join-Path $data.FullName 'FinEduApp\workspaces\student\study-coach\plan\plan.md'
    foreach ($button in 'StudyDecline','StudyAccept') {
        $prompt.SetValue($example)
        Click Run
        $null = Wait-For { (Is-Shown StudyAccept) -and (Find-Control StudyAccept).Current.Name -eq '仅本次允许' } 'send card'
        Click StudyAccept
        $null = Wait-For { (Is-Shown DraftPreview) -and (Find-Control StudyAccept).Current.Name -eq '确认写入' } 'inline draft'
        if (Test-Path $file) { throw 'Premature write.' }
        if ($button -eq 'StudyDecline') {
            Save-Evidence '02-review.png'
            Click DeferArchive
            $null = Wait-For { !(Is-Shown DraftPreview) -and (Is-Shown ApproveArchive) } 'deferred'
            $prompt.SetValue('继续提问')
            if ((Find-Control Run).Current.IsEnabled) { throw 'Deferred draft did not block follow-up.' }
            Click NewTaskButton
            $null = Wait-For { !(Is-Shown ApproveArchive) -and !(Is-Shown DraftPreview) } 'new chat isolation'
            $row = (Find-Control History).FindFirst([TreeScope]::Descendants,
                [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem))
            $row.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
            $null = Wait-For { Is-Shown ApproveArchive } 'original chat'
            Click ApproveArchive
            $null = Wait-For { Is-Shown DraftPreview } 'reopened draft'
        }
        Click $button
        $null = Wait-For { !(Is-Shown StudyAccept) -and (Is-Shown PermissionResult) } 'decision result'
        if ($button -eq 'StudyAccept') {
            if (!(Test-Path $file) -or (Find-Control PermissionResult).Current.Name -notlike '*已保存*') { throw 'Not saved.' }
            Save-Evidence '03-saved.png'
        } elseif (Test-Path $file) { throw 'Rejected draft was saved.' }
    }
    Click NewTaskButton
    $null = Wait-For { (Find-Control PermissionLabel).Current.Name -eq '每次询问' } 'permission default'
    Click PermissionPill
    $null = Wait-For { Is-Shown AllowAll } 'permission menu'
    Click-Mouse AllowAll
    $null = Wait-For { Is-Shown ApplyPermission } 'full permission confirmation'
    Click ApplyPermission
    $null = Wait-For { (Find-Control PermissionLabel).Current.Name -eq '完全允许' } 'full permission'
    Click PermissionPill
    $null = Wait-For { Is-Shown AllowAll } 'selected access'
    Save-Evidence '04-permissions.png'
    Click PermissionPill
    $prompt.SetValue($example)
    Click Run
    $null = Wait-For { (Find-Control PermissionResult).Current.Name -like '*已按本对话权限自动保存*' } 'automatic send and write'
    Click NewTaskButton
    $null = Wait-For { (Find-Control PermissionLabel).Current.Name -eq '每次询问' } 'grants do not transfer'
    Click PermissionPill
    $null = Wait-For { Is-Shown Custom } 'custom row'
    Click-Mouse Custom
    $null = Wait-For { Is-Shown AutoSend } 'custom controls'
    (Find-Control AutoSend).GetCurrentPattern([TogglePattern]::Pattern).Toggle()
    Save-Evidence '05-custom.png'
    Click ApplyPermission
    $null = Wait-For { (Find-Control PermissionLabel).Current.Name -eq '自定义' } 'send only'
    $prompt.SetValue($example)
    Click Run
    $null = Wait-For { Is-Shown DraftPreview } 'send without write grant'
    Click PermissionPill
    $null = Wait-For { Is-Shown AllowAll } 'permission on an existing draft'
    (Find-Control AllowAll).GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    $null = Wait-For { !(Is-Shown AutoSend) -and (Is-Shown ApplyPermission) } 'full confirmation'
    Click ApplyPermission
    $null = Wait-For { (Is-Shown DraftPreview) -and (Find-Control PermissionLabel).Current.Name -eq '完全允许' } 'no retroactive grant'
    Click StudyDecline
    $null = Wait-For { (Find-Control PermissionResult).Current.Name -like '*已拒绝*' } 'manual decision retained'
    $null = $app.CloseMainWindow()
    Assert-Exit
    'Inline approval UI smoke passed.'
}

try {
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name) { $w } } 'standalone login'
    if ($root.Current.Name -ne 'FinEdu 账户登录' -or (Find-Control Prompt)) { throw 'Main window visible before login.' }
    $null = Wait-For { (Find-Control LoginButton).Current.IsEnabled } 'local backend'
    if ((Find-Control LoginButton).Current.Name -ne '登录') { throw "Startup failed: $((Find-Control Error).Current.Name)" }
    if ($ApprovalPreview) { Test-Approval; return }
    if ($SharingPreview) { Test-Sharing; return }
    if ($OfflineCheck) {
        # Managed-mode fixture with an unreachable authority endpoint and a valid local
        # offline grant: automatic login must fall back to offline without user choice.
        $fixture = @'
import shutil, sys, time
from pathlib import Path
shutil.rmtree = lambda *args, **kwargs: None
from authority_py import ed25519
from authority_py.tokens import BINDING, POLICY, b64url_encode, key_id, sign_token
from backend.accounts import AccountStore
from backend.offline import OfflineGrants
from backend.remote_authority import RemoteAuthority

data = Path(sys.argv[1])
root = data / 'FinEduApp'
seed = bytes.fromhex('9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60')
public = ed25519.public_key(seed)
kid = key_id(public)
issuer = 'finedu-authority'
url = 'http://127.0.0.1:9'
store = AccountStore(root / 'account.sqlite3')
store.ensure()
salt = store.get('student')['salt']
policy = sign_token(seed, {'v': 1, 'typ': POLICY, 'issuer': issuer, 'kid': kid,
                           'authorityUrl': url, 'publicKey': b64url_encode(public)})
(data / 'pilot.token').write_text(policy, encoding='utf-8')
authority = RemoteAuthority(issuer=issuer, public_key=public, url=url, root=root, timeout=0.5)
now = int(time.time())
binding = {'v': 1, 'typ': BINDING, 'iss': issuer, 'kid': kid, 'sub': 'usr_' + 'a' * 24,
           'device': 'dev_' + 'b' * 24, 'role': 'student', 'iat': now}
authority._write_binding('student', salt, sign_token(seed, binding), 's' * 32)
subject = authority.subject('student', salt)
grants = OfflineGrants(root, authority)
grants._save(grants.path('student'), grants._entropy('student', b'student', salt, subject), now + 16, now)
print(b64url_encode(public))
'@
        $trust = ($fixture | & "$repo\.venv\Scripts\python.exe" - $data.FullName)
        if ($LASTEXITCODE -ne 0) { throw 'Offline UI fixture failed.' }
        $extraEnv = @{
            FINEDU_MANAGED_POLICY = (Join-Path $data.FullName 'pilot.token')
            FINEDU_MANAGED_TRUST_KEY = "$trust".Trim()
            FINEDU_REQUIRE_MANAGED = '1'
        }
        $null = $app.CloseMainWindow()
        Assert-Exit
        $app = Start-TestApp
        $root = Wait-For { Get-Root } 'offline restart'
        $null = Wait-For { (Find-Control LoginButton).Current.IsEnabled } 'backend restart'
        if (Find-Control LoginMode) { throw 'Login mode selector is still present.' }
        Sign-In 'student' 'student'
        $root = Wait-For { $w = Get-Root; if ($w.Current.Name -like 'FinEdu v*') { $w } } 'offline student'
        $null = Wait-For { (Find-Control ApiTitle).Current.Name -like '离线 · 剩余*' } 'offline countdown'
        $null = Assert-Modes @('本地问答')
        $initial = (Find-Control ApiTitle).Current.Name
        $null = Wait-For { (Find-Control ApiTitle).Current.Name -ne $initial } 'countdown tick'
        $null = Wait-For { (Is-Shown StudyArchiveButton) -and !(Is-Shown CoachHomeButton) } 'offline study archive button'
        Click StudyArchiveButton
        $null = Wait-For { (Is-Shown ArchiveTab_profile) -and (Find-Control ArchiveTab_profile).Current.IsEnabled } 'offline study archive'
        $null = Wait-For { Find-VisibleText '还没有学习者画像；和教练完成目标诊断后请确认写入。' } 'offline study archive content'
        if (Is-Shown ArchiveRetry) { throw 'Offline study archive failed to load.' }
        Click StudyArchiveClose
        $null = Wait-For { !(Is-Shown ArchiveTab_profile) -and (Is-Shown StudyArchiveButton) } 'return from offline archive'
        Click SharingButton
        $null = Wait-For { (Find-Control LibraryTitle).Current.Name -eq '我的资源' } 'personal resources'
        if ((Is-Shown ShareNew) -or (Find-Control Run).Current.IsEnabled) { throw 'Offline actions available.' }
        $null = Wait-For { (Find-Control Account).Current.Name -eq '离线已锁定' } 'offline expiry'
        if ((Is-Shown LibraryTitle) -or (Is-Shown StudyButton) -or (Is-Shown StudyArchiveButton) -or (Is-Shown CoachHomeButton)) { throw 'Account content still visible.' }
        $null = $app.CloseMainWindow()
        Assert-Exit
        'Offline login and expiry UI smoke passed.'
        return
    }
    Save-Preview 'images\FinEdu-login.png'
    Save-Evidence 'login.png'
    $loginHandle = $root.Current.NativeWindowHandle
    Click ToggleRegistration
    $null = Wait-For { (Is-Shown EmailBox) -and (Is-Shown ConfirmPassword) -and (Find-Control LoginButton).Current.Name -eq '注册' } 'registration form'
    if ((Get-Root).Current.NativeWindowHandle -ne $loginHandle) { throw 'Registration opened a new window.' }
    Save-Preview 'images\FinEdu-register.png'
    Save-Evidence 'register.png'
    Click ToggleRegistration
    $null = Wait-For { !(Is-Shown EmailBox) -and (Find-Control LoginButton).Current.Name -eq '登录' } 'back to sign-in'
    Click ToggleRegistration
    $null = Wait-For { Is-Shown ConfirmPassword } 'reopen registration'
    (Find-Control AccountBox).GetCurrentPattern([ValuePattern]::Pattern).SetValue('小林_01')
    (Find-Control EmailBox).GetCurrentPattern([ValuePattern]::Pattern).SetValue('invalid')
    Click LoginButton
    $null = Wait-For { (Find-Control Error).Current.Name -like '*邮箱*' } 'invalid email'
    (Find-Control EmailBox).GetCurrentPattern([ValuePattern]::Pattern).SetValue('lin@example.org')
    (Find-Control Password).GetCurrentPattern([ValuePattern]::Pattern).SetValue('study-test')
    (Find-Control ConfirmPassword).GetCurrentPattern([ValuePattern]::Pattern).SetValue('different')
    Click LoginButton
    $null = Wait-For { (Find-Control Error).Current.Name -like '*不一致*' } 'mismatched passwords'
    (Find-Control ConfirmPassword).GetCurrentPattern([ValuePattern]::Pattern).SetValue('study-test')
    Click LoginButton
    $null = Wait-For { (Find-Control RegistrationSuccess).Current.Name -like '注册成功*' -and (Find-Control LoginButton).Current.Name -eq '登录' } 'registration succeeded'
    if ((Find-Control AccountBox).GetCurrentPattern([ValuePattern]::Pattern).Current.Value -ne '小林_01' -or
        (Is-Shown ConfirmPassword) -or (Get-Root).Current.NativeWindowHandle -ne $loginHandle) { throw 'Registration did not return to sign-in.' }
    Click LoginButton
    $null = Wait-For { (Find-Control Error).Current.Name -eq '请输入密码。' } 'password cleared'
    Sign-In '小林_01' 'study-test'
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name -and $w.Current.Name -ne 'FinEdu 账户登录') { $w } } 'registered account window'
    Dismiss-TodayLanding
    $null = Wait-For { (Find-Control Account).Current.Name -eq '已登录：小林_01' -and (Is-Shown StudyButton) -and (Is-Shown StudyArchiveButton) } 'registered student'
    $null = Assert-Modes @('学习教练','练习生成','作业点评')
    if (!(Test-Path "$data\FinEduApp\profiles\*\student-reminders.json") -or (Test-Path "$data\FinEduApp\student-reminders.json")) { throw 'Registered student used demo reminders.' }
    $null = $app.CloseMainWindow()
    Assert-Exit
    'Registration UI smoke passed.'
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name -eq 'FinEdu 账户登录') { $w } } 'relaunch after registration'
    $null = Wait-For { (Find-Control LoginButton).Current.IsEnabled } 'local backend after registration'
    Sign-In teacher wrong
    $loginError = Wait-For { (Find-Control Error).Current.Name } 'bad password'
    if ($loginError -ne '账号或密码不正确。') { throw "Unexpected login result: $loginError" }
    if ((Get-Root).Current.Name -ne 'FinEdu 账户登录') { throw 'Invalid login changed windows.' }
    Sign-In teacher teacher
    $root = Wait-For {
        $window = Get-Root
        if ($window -and $window.Current.Name -and $window.Current.Name -ne 'FinEdu 账户登录') { $window }
    } 'main window'
    $null = Wait-For { (Find-Control Account).Current.Name -eq '已登录：teacher' } 'teacher session'
    if (!(Find-Control Prompt) -or (Find-Control Password) -or (Find-Control KeyState).Current.Name -notlike '尚未配置*') {
        throw 'Expected only the signed-in, no-key workspace.'
    }
    Save-Preview 'images\FinEdu-preview.png'
    if ($UpdatePreviews) {
        # Capture the account popup with the real screen compositor (PrintWindow omits WPF Popup windows).
        Click Account
        $null = Wait-For { Find-MenuItem AccountMenuSettings } 'account menu preview'
        Save-PreviewScreen 'images\FinEdu-account-menu.png'
        Click-Menu AccountMenuSettings
        $settingsWindowCondition = [AndCondition]::new(
            [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Window),
            [PropertyCondition]::new([AutomationElement]::NameProperty, '设置'))
        $settingsPreview = Wait-For { $root.FindFirst([TreeScope]::Descendants, $settingsWindowCondition) } 'settings window preview'
        $settingsNav = $settingsPreview.FindFirst([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'SettingsNav'))
        $aboutItems = @($settingsNav.FindAll([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)))
        if ($aboutItems.Count -lt 5) { throw 'About navigation item missing.' }
        $aboutItems[$aboutItems.Count - 1].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
        $null = Wait-For { $settingsPreview.FindFirst([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'License0')) } 'About licenses preview'
        $settingsScroll = $settingsPreview.FindFirst([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'SettingsPageScroll'))
        $pageScroll = $settingsScroll.GetCurrentPattern([ScrollPattern]::Pattern)
        $pageScroll.SetScrollPercent([ScrollPattern]::NoScroll, 48)
        Save-PreviewWindow 'images\FinEdu-about-licenses.png' $settingsPreview
        $pageScroll.SetScrollPercent([ScrollPattern]::NoScroll, 100)
        Save-PreviewWindow 'images\FinEdu-license-list.png' $settingsPreview
        $settingsPreview.GetCurrentPattern([WindowPattern]::Pattern).Close()
        $null = Wait-For { Is-Shown Prompt } 'return from About preview'
        if ($PreviewOnly) {
            $null = $app.CloseMainWindow()
            Assert-Exit
            'README screenshots updated.'
            return
        }
    }
    Click SharingButton
    # The local backend serves the shared library itself now, so an unused account sees an empty library.
    $null = Wait-For {
        (Find-Control LibraryTitle).Current.Name -eq '共享平台' -and
        (Find-Control ShareEmpty).Current.Name -eq '暂无共享资源' -and
        (Find-Control SharingStatus).Current.Name -like '已显示 0 项*'
    } 'sharing library'
    Save-Evidence 'sharing-empty.png'
    Click SharingBack
    $null = Wait-For { Is-Shown Prompt } 'returned to tasks'
    Assert-Sidebar $false
    $win = $root.GetCurrentPattern([WindowPattern]::Pattern)
    $win.SetWindowVisualState([WindowVisualState]::Maximized)
    $null = Wait-For { $win.Current.WindowVisualState -eq [WindowVisualState]::Maximized } 'maximize'
    $null = Wait-For {
        $rect = (Find-Control SidebarToggle).Current.BoundingRectangle
        $bounds = $root.Current.BoundingRectangle
        [math]::Abs($rect.Top + $rect.Height/2 - $bounds.Top - $bounds.Height/2) -le 2
    } 'centered when maximized'
    $win.SetWindowVisualState([WindowVisualState]::Normal)
    Assert-Sidebar $false
    $toggle = Find-Control SidebarToggle
    $frame = $root.Current.BoundingRectangle
    $toggle.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $samples = foreach ($i in 1..12) {
        $moving = $toggle.Current.BoundingRectangle
        if ([math]::Abs($moving.Top + $moving.Height/2 - $frame.Top - $frame.Height/2) -gt 2) {
            throw 'Sidebar handle moved vertically.'
        }
        [math]::Round($moving.Left - $frame.Left)
        Start-Sleep -Milliseconds 10
    }
    Write-Output "Centered sidebar handle x samples: $samples"
    Assert-Sidebar $true
    Save-Preview 'desktop\obj\sidebar-compact.png'
    $size = $root.Current.BoundingRectangle
    $transform = $root.GetCurrentPattern([TransformPattern]::Pattern)
    $transform.Resize($size.Width, $size.Height - 100)
    Assert-Sidebar $true
    Click SidebarToggle
    Start-Sleep -Milliseconds 65
    Click SidebarToggle
    Assert-Sidebar $true
    Click SidebarToggle
    Assert-Sidebar $false
    $transform.Resize($size.Width, $size.Height)
    Assert-Sidebar $false
    $teacherModes = Assert-Modes @('备课讨论','备课设计','练习生成','作业点评')
    $null = Wait-For {
        (Find-VisibleText '今天想讨论哪节课？') -and
        (Find-Control Hint).Current.Name -eq '输入年级、课题或想讨论的教学问题…' -and
        (Find-VisibleByName '如何导入一次函数？')
    } 'teacher lesson discussion'
    Save-Evidence '18-teacher-discussion.png'
    Click TutorExample1
    $null = Wait-For { (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).Current.Value -like '*初二学生讲一次函数*' } 'discussion example'
    if ((Is-Shown WorkflowButton) -or (Is-Shown PillWorkflow)) { throw 'Standalone button or delegation active.' }
    # 备课设计 opens the dedicated teaching workbench instead of the shared chat composer.
    $null = Select-Mode $teacherModes[1]
    $null = Wait-For {
        (Is-Shown TeachingClose) -and (Find-Control TeachingClose).Current.Name -eq '返回备课讨论' -and
        !(Find-Control Prompt) -and (Is-Shown ModeSelectorButton) -and (Is-Shown AppMenuButton)
    } 'lesson workbench'
    Save-Evidence '19-teacher-workbench.png'
    Click TeachingClose
    $null = Wait-For {
        (Is-Shown Prompt) -and (Is-Shown ModeSelectorButton) -and
        (Find-Control ModeSelectorLabel).Current.Name -eq '备课讨论' -and !(Is-Shown TeachingClose)
    } 'back to lesson discussion'
    Enable-Delegation
    Click TutorExample2
    $null = Wait-For {
        (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).Current.Value -eq '怎样讲清浮力的方向？'
    } 'discussion example'
    Focus-Window
    Click Account
    $null = Wait-For { Find-MenuItem AccountMenuSettings } 'account menu'
    Click Account
    $null = Wait-For { !(Find-MenuItem AccountMenuSettings) } 'account menu dismissed'
    if ((Find-Control Account).Current.Name -ne '已登录：teacher') { throw 'Closing the account menu changed session.' }

    # Logout from the account menu cancels work, clears the key state and reopens the login dialog.
    Logout
    $null = Wait-For {
        (Is-Shown Password) -and (Find-Control LoginButton).Current.IsEnabled -and
            (Find-Control CancelButton).Current.IsEnabled -and !(Is-Shown LogoutButton) -and
            (Find-VisibleText '切换账户')
    } 'relogin after logout'
    Click CancelButton
    $null = Wait-For {
        (Find-Control Account).Current.IsEnabled -and (Find-Control Account).Current.Name -eq '未登录' -and
            !(Is-Shown Password)
    } 'logged out after cancel'
    $visibleModes = @($root.FindAll([TreeScope]::Descendants,
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::RadioButton)) | Where-Object {
            $_.Current.BoundingRectangle.Width -gt 0
        })
    if ($visibleModes.Count -ne 0) { throw "Mode buttons still visible after logout: $($visibleModes.Count)." }
    if ((Find-Control Run).Current.IsEnabled -or (Find-Control Prompt).Current.IsEnabled) { throw 'Composer still enabled after logout.' }
    if (!(Find-VisibleText '尚未登录，请点击左下角账户重新登录。')) { throw 'Signed-out hint missing.' }
    Click Account
    $null = Wait-For { (Is-Shown Password) -and (Is-Shown LoginButton) } 'reopen login after logout'
    Sign-In teacher teacher
    $null = Wait-For {
        (Find-Control Account).Current.IsEnabled -and (Find-Control Account).Current.Name -eq '已登录：teacher' -and
            (Find-Control ModeSelectorLabel).Current.Name -eq '备课讨论' -and (Find-Control Prompt).Current.IsEnabled
    } 'teacher session after relogin'
    Start-Sleep -Milliseconds 250
    $teacherAgainModes = Assert-Modes @('备课讨论','备课设计','练习生成','作业点评')
    if (!(Test-ModeSelected $teacherAgainModes[0]) -or
        (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).Current.Value) {
        throw 'Relogin did not restore the tutor composer.'
    }

    Logout
    $null = Wait-For { Find-Control Password } 'switch login'
    Sign-In student student
    $null = Wait-For { (Find-Control Account).Current.Name -eq '已登录：student' } 'student session'
    Dismiss-TodayLanding
    $studentModes = Assert-Modes @('学习教练','练习生成','作业点评')
    $null = Wait-For { !(Is-Shown PillWorkflow) } 'lesson delegation cleared on switch'
    if (!(Test-ModeSelected $studentModes[0]) -or
        (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).Current.Value) { throw 'Lesson draft still active.' }
    Save-Preview 'images\FinEdu-student.png'

    # Learning coach: the only student conversation, with both Q&A and planning examples.
    $null = Select-Mode $studentModes[0]
    $null = Wait-For {
        (Is-Shown CoachWelcomeTitle) -and
        (Is-Shown StudyArchiveButton) -and
        (Is-Shown CoachHomeButton) -and
        (Find-Control Hint).Current.Name -eq '直接提问、粘贴作答，或说说你的学习目标…' -and
        (Find-VisibleText '今天想弄懂什么？') -and
        (Find-VisibleText '可以直接提问，也可以从下面的示例开始') -and
        (Find-VisibleByName '帮我做一次目标诊断')
    } 'coach mode'
    if (!(Find-VisibleText '从一个问题开始，讲清思路，再一起安排练习和复习。')) {
        throw 'Coach welcome subtitle missing.'
    }
    if ((Find-Control EmptyText).Current.Name -ne '可以直接提问，也可以从下面的示例开始') { throw 'Unexpected coach empty text.' }
    foreach ($label in '帮我做一次目标诊断','生成本周学习计划','批改我的作答','今日学习卡','主动回忆','周复盘') {
        if (!(Find-VisibleByName $label)) { throw "Missing coach example: $label" }
    }
    if ((Find-Control Run).Current.Name -ne '以学习教练发送消息') { throw 'Coach composer is not a conversation composer.' }
    $chip = Find-VisibleByName '帮我做一次目标诊断'
    $chip.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-For { (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).Current.Value -like '【目标诊断】*' } 'coach example fills prompt'
    (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).SetValue('')
    $null = Wait-For { (Find-Control Hint).Current.Name -eq '直接提问、粘贴作答，或说说你的学习目标…' } 'coach hint restored'

    Enable-Delegation
    Save-Evidence '17-workflow.png'

    # 练习生成 opens the student practice loop workbench (never the chat composer); 返回今日学习 goes home,
    # then 进入学习教练 opens the coach conversation.
    $null = Select-Mode $studentModes[1]
    $null = Wait-For {
        !(Is-Shown StudyArchiveButton) -and
        !(Is-Shown CoachHomeButton) -and
        (Is-Shown PracticeClose) -and
        (Is-Shown PracticeStatus) -and
        (Find-VisibleText '一次练习，走完四步闭环')
    } 'student practice workbench outside coach'
    if ((Find-Control PracticeClose).Current.Name -ne '返回今日学习') { throw 'Practice close button is not 返回今日学习.' }
    Click PracticeClose
    $null = Wait-For {
        (Is-Shown CoachHomeClose) -and
        (Is-Shown CoachTab_today) -and
        !(Is-Shown PracticeClose)
    } 'practice back to today plan'
    Click CoachHomeClose
    $null = Wait-For {
        (Is-Shown CoachWelcomeTitle) -and
        (Is-Shown CoachHomeButton) -and
        (Find-Control ModeSelectorLabel).Current.Name -eq '学习教练'
    } 'enter coach from practice workbench'
    Click CoachQuestion
    $null = Wait-For { (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).Current.Value -like '*单利与复利*' } 'direct question in coach'
    (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).SetValue('')

    Click StudyButton
    $null = Wait-For { (Find-Control StudyCount).Current.Name -eq '共 0 次成绩' } 'empty student workspace'
    $null = Wait-For {
        (Find-Control MemoryCount).Current.Name -eq '共 0 条 · 偏好 0 · 薄弱点 0 · 目标 0 · 笔记 0' -and
        (Find-Control MemoryStatus).Current.Name -eq '尚未记录' -and
        (Is-Shown MemoryEmpty) -and (Is-Shown MemoryHint)
    } 'empty study memory list'
    if ((Find-Control MemoryList).Current.Name -ne '学习记忆列表') { throw 'Memory list is not reachable.' }
    if ((Find-Control MemoryHint).Current.Name -ne '学习记忆来自练习生成与作业点评，可逐条删除。学习教练使用独立的学习档案。') {
        throw 'Unexpected memory hint text.'
    }
    if ((Find-Control MemoryEmpty).Current.Name -ne '还没有学习记忆。练习中的学习偏好和作业点评发现的薄弱点会记录在这里。') {
        throw 'Unexpected empty memory text.'
    }
    # Memory is decided and recorded by the model: the workspace must not offer any manual add controls.
    foreach ($id in 'MemoryInput','MemorySubject','MemoryKind','SaveMemory','SubjectHint','InputHint') {
        if (Find-Control $id) { throw "Manual memory control still present: $id" }
    }
    Save-Evidence '01-memory-empty.png'
    Click BackToTasks
    $null = Wait-For { (Is-Shown CoachHomeClose) -and !(Is-Shown BackToTasks) } 'study workspace back to today plan'
    $null = Select-Mode $studentModes[1]
    $null = Wait-For {
        (Is-Shown PracticeClose) -and (Is-Shown PracticeStatus) -and
        (Find-VisibleText '一次练习，走完四步闭环')
    } 'student practice workbench'
    Logout
    $null = Wait-For { Find-Control Password } 'switch back'
    Sign-In teacher teacher
    $null = Wait-For { (Find-Control Account).Current.Name -eq '已登录：teacher' } 'teacher restored'
    if (Is-Shown StudyButton) { throw 'Student workspace visible to teacher.' }
    $teacherModes = Assert-Modes @('备课讨论','备课设计','练习生成','作业点评')
    # A new account starts on its own default action; the mode no longer survives a sign-out.
    if (!(Test-ModeSelected $teacherModes[0])) {
        throw 'Teacher session did not start on lesson discussion.'
    }
    $null = $app.CloseMainWindow()
    Assert-Exit

    # Use a synthetic, isolated fixture only. No network calls or user credentials.
    Push-Location $repo
    try {
        & .\.venv\Scripts\python.exe -m tests.study_fixture $data.FullName
        if ($LASTEXITCODE) { throw 'Could not prepare student fixture.' }
    } finally { Pop-Location }
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name -eq 'FinEdu 账户登录') { $w } } 'student relaunch'
    $null = Wait-For { (Find-Control LoginButton).Current.IsEnabled } 'student backend'
    Sign-In student student
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name -and $w.Current.Name -ne 'FinEdu 账户登录') { $w } } 'student main'
    $null = Wait-For { (Find-Control StudyPreview).Current.Name -like '*分配律*' } 'persistent report preview'
    Dismiss-TodayLanding
    # Learning coach in the seeded workspace: welcome, example chips, archive entry and preview.
    $studentModes = Assert-Modes @('学习教练','练习生成','作业点评')
    $selectorBefore = (Find-Control ModeSelectorButton).Current.BoundingRectangle
    $null = Select-Mode $studentModes[1]
    $null = Wait-For { !(Is-Shown StudyArchiveButton) -and (Is-Shown PracticeClose) } 'practice before coach'
    Click PracticeClose
    $null = Wait-For { (Is-Shown CoachHomeClose) -and (Is-Shown CoachTab_today) -and !(Is-Shown PracticeClose) } 'practice back to today plan before coach'
    Click CoachHomeClose
    $null = Wait-For { (Is-Shown CoachWelcomeTitle) -and (Is-Shown CoachHomeButton) } 'coach entered from today plan'
    $null = Wait-For {
        (Is-Shown CoachWelcomeTitle) -and
        (Is-Shown StudyArchiveButton) -and
        (Is-Shown CoachHomeButton) -and
        (Find-Control Hint).Current.Name -eq '直接提问、粘贴作答，或说说你的学习目标…' -and
        (Find-VisibleText '今天想弄懂什么？') -and
        (Find-VisibleText '可以直接提问，也可以从下面的示例开始') -and
        (Find-VisibleByName '帮我做一次目标诊断')
    } 'coach mode with seeded archive'
    if (!(Find-VisibleText '从一个问题开始，讲清思路，再一起安排练习和复习。')) { throw 'Coach welcome subtitle missing.' }
    if ((Find-Control EmptyText).Current.Name -ne '可以直接提问，也可以从下面的示例开始') { throw 'Unexpected coach empty text.' }
    foreach ($label in '帮我做一次目标诊断','生成本周学习计划','批改我的作答','今日学习卡','主动回忆','周复盘') {
        if (!(Find-VisibleByName $label)) { throw "Missing coach example: $label" }
    }
    if ((Find-Control Run).Current.Name -ne '以学习教练发送消息') { throw 'Coach composer is not a conversation composer.' }
    # The archive entry must not resize the header row: appearing may not move the mode bar.
    $selectorAfter = (Find-Control ModeSelectorButton).Current.BoundingRectangle
    if ([math]::Abs($selectorAfter.Top - $selectorBefore.Top) -gt 1 -or
        [math]::Abs($selectorAfter.Left - $selectorBefore.Left) -gt 1) {
        throw 'The mode selector moved when the coach mode appeared.'
    }
    Save-Preview 'images\FinEdu-coach.png'
    Save-Evidence '05-coach-welcome.png'

    # Learning archive is now an in-window view: default reports tab, six tabs, in-place report preview, Word export.
    if (@(Get-AppWindows | Where-Object { $_.Current.Name -eq '学习档案' -or $_.Current.Name -like '周报 · *' }).Count -gt 0) {
        throw 'Archive or report window exists before opening the archive view.'
    }
    Click-Mouse StudyArchiveButton
    $null = Wait-For {
        (Is-Shown ArchiveTab_reports) -and
        (Is-Shown ArchiveReportView_2026-W51) -and
        (Is-Shown StudyArchiveClose) -and
        (Is-Shown StudyArchiveRefresh) -and
        !(Is-Shown StudyArchiveButton) -and
        @(Get-AppWindows | Where-Object { $_.Current.Name -eq '学习档案' -or $_.Current.Name -like '周报 · *' }).Count -eq 0
    } 'embedded study archive'
    if ((Find-Control StudyArchiveClose).Current.Name -ne '返回今日学习') { throw 'Archive close button is not 返回今日学习.' }
    if ((Get-Root).Current.Name -eq '学习档案') { throw 'The main window was replaced by an archive window.' }
    if (!(Find-WindowText $root '2026-W51 学习周报')) { throw 'Archive report row title missing.' }
    Assert-WindowTextAbsent $root '*基线分*' 'Profile rendered on the default reports tab.'
    Save-Preview 'images\FinEdu-archive.png'
    Save-Evidence '06-archive-reports-default.png'

    Click ArchiveTab_skill
    # The page shows a short brief and keeps the full rules behind an expander.
    $null = Wait-For { (Is-Shown SkillDetailsExpander) -and (Is-Shown SkillBriefText) } 'skill page'
    Assert-WindowTextAbsent $root '*学习闭环教练*' 'Full methodology shown before expanding.'
    (Find-Control SkillDetailsExpander).GetCurrentPattern([ExpandCollapsePattern]::Pattern).Expand()
    Assert-WindowTextLike $root '*学习闭环教练*' 'Skill body missing.'
    Assert-WindowTextLike $root '*批改 Rubric*' 'Skill body rubric missing.'
    Assert-WindowTextLike $root '*文件更新规则*' 'Skill body update rules missing.'
    Start-Sleep -Milliseconds 250
    Save-Evidence '07-archive-skill.png'

    Click ArchiveTab_profile
    # The summary is always visible; the raw profile stays behind the details expander.
    Assert-WindowTextLike $root '*基线分：62 分*' 'Profile baseline missing.'
    $null = Wait-For { Is-Shown ProfileDetailsExpander } 'profile details expander'
    (Find-Control ProfileDetailsExpander).GetCurrentPattern([ExpandCollapsePattern]::Pattern).Expand()
    Assert-WindowTextLike $root '*提高初二数学成绩*' 'Profile markdown missing.'
    Start-Sleep -Milliseconds 250
    Save-Evidence '08-archive-profile.png'

    Click ArchiveTab_plan
    Assert-WindowTextLike $root '*2026-W51 周计划*' 'Plan markdown missing.'
    Assert-WindowTextLike $root '*分配律专项练习*' 'Plan task missing.'
    Start-Sleep -Milliseconds 250
    Save-Evidence '09-archive-plan.png'

    Click ArchiveTab_progress
    Assert-WindowTextEquals $root '本周 2026-W51  ·  连续学习 4 天  ·  本周任务 2 项（已完成 1 项）' 'Progress summary mismatch.'
    Assert-WindowTextLike $root '*分配律专项练习*' 'Progress task missing.'
    Assert-WindowTextLike $root '*一元一次方程错题重做*' 'Progress doing task missing.'
    Assert-WindowTextLike $root '*已完成*' 'Progress done status missing.'
    Assert-WindowTextLike $root '*进行中*' 'Progress doing status missing.'
    Assert-WindowTextLike $root '*80 分*' 'Progress score missing.'
    Assert-WindowTextLike $root '*62%*' 'Mastery 62% missing.'
    Assert-WindowTextLike $root '*78%*' 'Mastery 78% missing.'
    Click ExportProgress
    $null = Wait-For { (Find-Control ArchiveStatus).Current.Name -eq '已导出 Excel：progress/progress.xlsx' } 'Excel export'
    $xlsx = Join-Path $data.FullName 'FinEduApp\workspaces\student\study-coach\progress\progress.xlsx'
    if (!(Test-Path -LiteralPath $xlsx)) { throw 'Progress workbook missing.' }
    if ($EvidenceDir) { Copy-Item -LiteralPath $xlsx -Destination $EvidenceDir }
    Start-Sleep -Milliseconds 250
    Save-Evidence '10-archive-progress.png'

    Click ArchiveTab_mistakes
    Assert-WindowTextLike $root '*解不等式：2(x − 3) > 4*' 'Mistake question missing.'
    Assert-WindowTextLike $root '*错题 001*' 'Mistake id missing.'
    Assert-WindowTextLike $root '*错因：计算失误*' 'Mistake error type missing.'
    Assert-WindowTextLike $root '*我的作答：*x > 3.5*' 'Mistake my answer missing.'
    Assert-WindowTextLike $root '*正确答案：x > 5*' 'Mistake correct answer missing.'
    Assert-WindowTextLike $root '*第 2 阶段*下次复习 2026-12-20*' 'Mistake review plan missing.'
    Start-Sleep -Milliseconds 250
    Save-Evidence '11-archive-mistakes.png'

    Click ArchiveTab_reports
    Assert-WindowTextLike $root '*2026-W51 学习周报*' 'Report row missing.'
    Assert-WindowTextLike $root '*reports/2026-W51.md*' 'Report path hint missing.'
    Save-Evidence '12-archive-reports.png'

    # In-place report preview inside the main window (no 周报 window, no DocumentWindow).
    Click ArchiveReportView_2026-W51
    $null = Wait-For {
        (Is-Shown ArchiveReportPreview) -and
        (Is-Shown ArchiveReportBack) -and
        (Find-Control ArchiveReportTitle).Current.Name -eq '周报 · 2026-W51' -and
        (Find-Control ArchiveReportBody).Current.Name -like '*完成率 50%*' -and
        (Find-Control ArchiveReportBody).Current.Name -like '*下周建议*' -and
        (Find-WindowText $root '周报 · 2026-W51') -and
        !(Is-Shown ArchiveReportView_2026-W51) -and
        @(Get-AppWindows | Where-Object { $_.Current.Name -like '周报 · *' }).Count -eq 0
    } 'embedded report preview'
    if ((Find-Control ArchiveReportBody).Current.Name -notlike '*2026-W51 学习周报*') { throw 'Report preview body is not the weekly report markdown.' }
    Save-Evidence '13-report-view.png'

    Click ArchiveReportBack
    $null = Wait-For {
        (Is-Shown ArchiveReportView_2026-W51) -and
        (Is-Shown ArchiveReportExport_2026-W51) -and
        !(Is-Shown ArchiveReportPreview) -and
        !(Find-WindowText $root '周报 · 2026-W51') -and
        (Is-Shown ArchiveTab_reports)
    } 'report list restored from preview'
    Assert-WindowTextAbsent $root '*完成率 50%*' 'Report preview still visible after returning to the list.'
    Assert-WindowTextAbsent $root '*下周建议*' 'Report suggestions still visible after returning to the list.'

    # Switching tabs or refreshing from an open preview hides the preview and never leaves it behind.
    Click ArchiveReportView_2026-W51
    $null = Wait-For { (Is-Shown ArchiveReportPreview) -and (Find-WindowText $root '周报 · 2026-W51') } 'report preview reopened'
    Click ArchiveTab_profile
    Assert-WindowTextLike $root '*基线分：62 分*' 'Profile missing after switching tabs from the report preview.'
    if (Is-Shown ArchiveReportPreview) { throw 'Report preview still visible after switching tabs.' }
    Assert-WindowTextAbsent $root '*完成率 50%*' 'Report preview still visible after switching tabs.'
    Click ArchiveTab_reports
    $null = Wait-For { (Is-Shown ArchiveReportView_2026-W51) -and !(Is-Shown ArchiveReportPreview) -and (Find-Control StudyArchiveRefresh).Current.IsEnabled } 'reports tab after preview'
    Click ArchiveReportView_2026-W51
    $null = Wait-For { (Is-Shown ArchiveReportPreview) -and (Find-Control StudyArchiveRefresh).Current.IsEnabled } 'report preview before refresh'
    Click StudyArchiveRefresh
    $null = Wait-For {
        try {
            (Is-Shown ArchiveReportView_2026-W51) -and
            (Is-Shown ArchiveReportExport_2026-W51) -and
            !(Is-Shown ArchiveReportPreview) -and
            (Find-Control StudyArchiveRefresh).Current.IsEnabled
        } catch [ElementNotAvailableException] { $false }
    } 'refresh from report preview restores the list'
    if (Find-WindowText $root '周报 · 2026-W51') { throw 'Report preview title still visible after refresh.' }

    Click ArchiveReportExport_2026-W51
    $null = Wait-For {
        try { (Find-Control ArchiveStatus).Current.Name -eq '已导出 Word：reports/2026-W51.docx' } catch [ElementNotAvailableException] { $false }
    } 'report Word export'
    $docx = Join-Path $data.FullName 'FinEduApp\workspaces\student\study-coach\reports\2026-W51.docx'
    $reportCheck = Assert-ReportDocx $docx
    Write-Output "Exported report docx: $($reportCheck.Length) bytes, $($reportCheck.Entries.Count) zip entries."
    Click ArchiveReportSlides_2026-W51
    $null = Wait-For { (Find-Control ArchiveStatus).Current.Name -eq '已导出 PPT：reports/2026-W51.pptx' } 'PPT export'
    $pptx = Join-Path $data.FullName 'FinEduApp\workspaces\student\study-coach\reports\2026-W51.pptx'
    if (!(Test-Path -LiteralPath $pptx)) { throw 'Report slides missing.' }
    if ($EvidenceDir) { Copy-Item -LiteralPath $docx,$pptx -Destination $EvidenceDir }
    $toggle = (Find-Control ReminderSwitch).GetCurrentPattern([TogglePattern]::Pattern)
    $toggle.Toggle()
    $null = Wait-For { $toggle.Current.ToggleState -eq [ToggleState]::Off } 'disable reminders'
    $toggle.Toggle()
    $null = Wait-For { $toggle.Current.ToggleState -eq [ToggleState]::On } 'enable reminders'
    Start-Sleep -Milliseconds 250
    Save-Evidence '14-archive-exported.png'

    Click StudyArchiveRefresh
    Start-Sleep -Milliseconds 250
    $null = Wait-For {
        try {
            $refreshed = Find-Control ArchiveReportExport_2026-W51
            $refreshed -and $refreshed.Current.IsEnabled -and $refreshed.Current.BoundingRectangle.Width -gt 0 -and
                (Find-Control StudyArchiveRefresh).Current.IsEnabled
        } catch [ElementNotAvailableException] { $false }
    } 'archive refresh'
    if (!(Find-WindowText $root '2026-W51 学习周报')) { throw 'Report row missing after refresh.' }
    Save-Evidence '15-archive-refreshed.png'

    # Closing the archive from an open preview returns to 今日学习 (the student's home) and leaves no preview state behind.
    Click ArchiveReportView_2026-W51
    $null = Wait-For { (Is-Shown ArchiveReportPreview) -and (Find-WindowText $root '周报 · 2026-W51') } 'report preview before closing archive'
    Click StudyArchiveClose
    $null = Wait-For {
        try {
            (Is-Shown CoachHomeClose) -and
            (Is-Shown CoachTab_today) -and
            !(Is-Shown ArchiveTab_reports) -and
            !(Is-Shown ArchiveReportPreview) -and
            !(Is-Shown ArchiveReportView_2026-W51)
        } catch [ElementNotAvailableException] { $false }
    } 'return to today plan from archive'
    if (@(Get-AppWindows | Where-Object { $_.Current.Name -eq '学习档案' -or $_.Current.Name -like '周报 · *' }).Count -gt 0) { throw 'Archive or report window still open after returning to 今日学习.' }
    Save-Evidence '16-archive-returned.png'

    # Reopening the archive always re-reads and starts again on the report list, never the old preview.
    Click CoachHomeClose
    $null = Wait-For {
        try {
            (Is-Shown CoachWelcomeTitle) -and
            (Is-Shown StudyArchiveButton) -and
            (Find-VisibleText '今天想弄懂什么？')
        } catch [ElementNotAvailableException] { $false }
    } 'enter coach before reopening archive'
    Click-Mouse StudyArchiveButton
    $null = Wait-For {
        try {
            (Is-Shown ArchiveReportView_2026-W51) -and
            (Is-Shown ArchiveTab_reports) -and
            !(Is-Shown ArchiveReportPreview) -and
            !(Is-Shown StudyArchiveButton)
        } catch [ElementNotAvailableException] { $false }
    } 'archive reopened on report list'
    if (Find-WindowText $root '周报 · 2026-W51') { throw 'Stale report preview restored after reopening the archive.' }
    Click StudyArchiveClose
    $null = Wait-For { (Is-Shown CoachHomeClose) -and (Is-Shown CoachTab_today) -and !(Is-Shown ArchiveTab_reports) } 'archive closed again to today plan'
    Click CoachHomeClose
    $null = Wait-For { (Is-Shown CoachWelcomeTitle) -and (Is-Shown StudyArchiveButton) -and !(Is-Shown ArchiveTab_reports) } 'archive closed again'

    # 今日学习: an in-window plan page (never a separate window) with six tabs, a guided session and a way back.
    if (@(Get-AppWindows | Where-Object { $_.Current.Name -eq '今日学习' }).Count -gt 0) {
        throw '今日学习 must stay an in-window view.'
    }
    Click CoachHomeButton
    $null = Wait-For {
        try {
            (Is-Shown CoachTab_today) -and
            (Is-Shown CoachHeadline) -and
            (Is-Shown CoachInsight) -and
            (Is-Shown CoachStartToday) -and
            (Is-Shown CoachHomeClose) -and
            (Is-Shown CoachTask_review) -and
            (Is-Shown CoachTask_variant) -and
            (Is-Shown CoachTask_learn) -and
            (Is-Shown CoachTask_recall) -and
            !(Is-Shown CoachHomeButton)
        } catch [ElementNotAvailableException] { $false }
    } 'today plan'
    if ((Find-Control CoachHomeClose).Current.Name -ne '进入学习教练') { throw 'Today plan button is not 进入学习教练.' }
    if ((Find-Control CoachHeadline).Current.Name -notlike '*32 分钟*') { throw 'Unexpected coach headline.' }
    if (!(Is-Shown CoachNewSet)) { throw '换一组题 button missing on today plan.' }
    if ((Find-Control CoachInsight).Current.Name -notlike '*掌握得不错*') { throw 'Unexpected coach insight.' }
    Save-Evidence '18-today-plan.png'

    Click CoachTab_queue
    $null = Wait-For {
        try {
            (Is-Shown QueueSummary) -and
            (Find-Control QueueSummary).Current.Name -like '*共 4 项*' -and
            (Is-Shown 'CoachQueueReview_mistake:002') -and
            (Is-Shown 'CoachQueueVariant_mistake:002')
        } catch [ElementNotAvailableException] { $false }
    } 'review queue tab'

    Click CoachTab_graph
    $null = Wait-For { (Is-Shown 'CoachNode_分配律') } 'knowledge graph tab'
    Click 'CoachNode_分配律'
    $null = Wait-For { (Find-VisibleText '前置追溯：分配律') -and (Is-Shown CoachGraphVariant) -and (Is-Shown CoachGraphRecall) } 'graph focus trace'

    Click CoachTab_mastery
    $null = Wait-For { (Find-VisibleText '掌握度变化历史') -and (Find-VisibleText '一元一次方程') } 'mastery history tab'

    Click CoachTab_risk
    $null = Wait-For { (Is-Shown RiskHint) -and (Is-Shown 'CoachRiskReview_分配律') } 'forgetting risk tab'

    Click CoachTab_retest
    $null = Wait-For { (Is-Shown RetestHint) -and (Is-Shown CoachRetestStart) -and (Is-Shown RetestNext) } 'retest tab'

    # Guided session: today's first task is reviewing the two overdue mistakes.
    Click CoachTab_today
    $null = Wait-For { Is-Shown CoachStartToday } 'back to today tab'
    Click CoachStartToday
    $null = Wait-For { (Is-Shown CoachSessionTitle) -and (Find-Control CoachSessionTitle).Current.Name -eq '复习错题' -and (Is-Shown CoachRevealAnswer) } 'guided review card'
    Click CoachRevealAnswer
    $null = Wait-For { (Is-Shown CoachRate_good) -and (Is-Shown CoachRate_again) -and (Is-Shown CoachRate_easy) } 'review answer revealed'
    Click CoachRate_good
    $null = Wait-For {
        try {
            (Is-Shown CoachSessionTitle) -and
            (Find-Control CoachSessionTitle).Current.Name -eq '复习错题' -and
            (Is-Shown CoachRevealAnswer) -and
            (Find-VisibleText '分配律')
        } catch [ElementNotAvailableException] { $false }
    } 'second review card'
    Click CoachSessionExit
    $null = Wait-For { (Is-Shown CoachStartToday) -and (Is-Shown CoachHeadline) -and !(Is-Shown CoachSessionTitle) } 'exit guided session'

    Click CoachHomeClose
    $null = Wait-For {
        try {
            (Is-Shown CoachWelcomeTitle) -and
            (Is-Shown StudyArchiveButton) -and
            (Is-Shown CoachHomeButton) -and
            !(Is-Shown CoachTab_today)
        } catch [ElementNotAvailableException] { $false }
    } 'return to coach from today plan'

    # Reopening 今日学习 keeps a single way into 学习教练 (进入学习教练); the duplicate 自由提问 button is removed.
    Click CoachHomeButton
    $null = Wait-For { (Is-Shown CoachHeadline) -and (Is-Shown CoachNewSet) } 'today plan reopened'
    if (Is-Shown CoachAsk) { throw 'Duplicate 自由提问 button still present on today plan.' }
    Click CoachHomeClose
    $null = Wait-For {
        try {
            (Is-Shown CoachWelcomeTitle) -and
            (Is-Shown CoachHomeButton) -and
            !(Is-Shown CoachTab_today)
        } catch [ElementNotAvailableException] { $false }
    } 'return to coach after reopening today plan'

    # Leaving coach mode hides the archive entry.
    $null = Select-Mode $studentModes[1]
    $null = Wait-For {
        !(Is-Shown StudyArchiveButton) -and
        !(Is-Shown CoachHomeButton) -and
        (Is-Shown PracticeClose)
    } 'back to quiz mode'

    Click StudyButton
    $null = Wait-For { (Find-Control RoundTitle).Current.Name -eq '第 8 次  ·  92 分' } 'latest score'
    $null = Wait-For {
        (Find-Control MemoryCount).Current.Name -eq '共 2 条 · 偏好 1 · 薄弱点 1 · 目标 0 · 笔记 0' -and
        (Find-Control MemoryStatus).Current.Name -eq '已自动记录' -and
        (Is-Shown MemoryHint) -and
        (Find-VisibleText '在「分配律」相关题目上存在薄弱点，需要针对练习。') -and
        (Find-VisibleText '先给提示，再给完整步骤。')
    } 'persistent study memories'
    if (Is-Shown MemoryEmpty) { throw 'Empty memory hint visible with saved memories.' }
    if ((Find-Control MemoryHint).Current.Name -ne '学习记忆来自练习生成与作业点评，可逐条删除。学习教练使用独立的学习档案。') {
        throw 'Unexpected memory hint text.'
    }
    foreach ($id in 'MemoryInput','MemorySubject','MemoryKind','SaveMemory','SubjectHint','InputHint') {
        if (Find-Control $id) { throw "Manual memory control still present: $id" }
    }
    if (!(Find-VisibleText '薄弱点') -or !(Find-VisibleText '分配律') -or !(Find-VisibleText '#错题')) {
        throw 'Weakness badge, subject or tags missing.'
    }
    if (!(Find-VisibleText '偏好') -or !(Find-VisibleText '学习方法') -or !(Find-VisibleText '#习惯')) {
        throw 'Preference badge, subject or tags missing.'
    }
    Assert-VisibleTextLike '依据：作业点评第 4 轮（70 分）*漏乘*' 'Weakness evidence not visible.'
    Assert-VisibleTextLike '依据：用户原话*' 'Model-memory evidence not visible.'
    Assert-VisibleTextLike '*模型记忆*' 'Model-memory source not visible.'
    Assert-VisibleTextLike '*作业点评*' 'Review source not visible.'
    if (!(Find-Control 'MemoryDelete_mem_fixture01')) { throw 'Missing delete button for fixture memory.' }
    if (!(Find-VisibleByName '删除记忆：在「分配律」相关题目上存在薄弱点…')) { throw 'Unexpected fixture delete button name.' }
    if (!(Find-Control 'MemoryDelete_mem_fixture02')) { throw 'Missing delete button for preference memory.' }
    if (!(Find-VisibleByName '删除记忆：先给提示，再给完整步骤。')) { throw 'Unexpected preference delete button name.' }
    Click Grade_4
    $null = Wait-For { (Find-Control RoundMistakes).Current.Name -like '*漏乘*' } 'per-round mistake'
    if ((Find-Control ReportTitle).Current.Name -notlike '*1–5*') { throw 'Unexpected AI report range.' }
    Save-Preview 'images\FinEdu-workspace.png'
    Save-Evidence '02-memory-restarted.png'
    Click 'MemoryDelete_mem_fixture01'
    $null = Wait-For {
        (Find-Control MemoryStatus).Current.Name -eq '已删除'
    } 'deleted study memory'
    $null = Wait-For {
        (Find-Control MemoryCount).Current.Name -eq '共 1 条 · 偏好 1 · 薄弱点 0 · 目标 0 · 笔记 0' -and
        !(Find-Control 'MemoryDelete_mem_fixture01') -and
        !(Find-VisibleText '在「分配律」相关题目上存在薄弱点，需要针对练习。') -and
        (Find-VisibleText '先给提示，再给完整步骤。') -and
        (Is-Shown MemoryHint)
    } 'memory list after delete'
    if ((Find-Control MemoryCount).Current.Name -notlike '共 1 条 · 偏好 1 · 薄弱点 0 · 目标 0 · 笔记 0') { throw 'Unexpected memory count after delete.' }
    if ((Find-VisibleText '薄弱点') -or (Find-VisibleText '分配律') -or (Find-VisibleText '#错题')) { throw 'Deleted weakness details still visible.' }
    if (Is-Shown MemoryEmpty) { throw 'Empty hint visible with one memory left.' }
    if (!(Find-Control 'MemoryDelete_mem_fixture02')) { throw 'Preference delete button disappeared after delete.' }
    Save-Evidence '03-memory-deleted.png'
    $null = $app.CloseMainWindow()
    Assert-Exit

    # Relaunch after the delete: the remaining model-written memory must still be there.
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name -eq 'FinEdu 账户登录') { $w } } 'third launch'
    $null = Wait-For { (Find-Control LoginButton).Current.IsEnabled } 'student backend after delete'
    Sign-In student student
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name -and $w.Current.Name -ne 'FinEdu 账户登录') { $w } } 'student main after delete'
    $null = Wait-For { (Find-Control StudyPreview).Current.Name -like '*分配律*' } 'persistent report preview after delete'
    Dismiss-TodayLanding
    Click StudyButton
    $null = Wait-For {
        (Find-Control RoundTitle).Current.Name -eq '第 8 次  ·  92 分' -and
        (Find-Control StudyCount).Current.Name -eq '共 8 次成绩'
    } 'latest score after delete'
    $null = Wait-For {
        (Find-Control MemoryCount).Current.Name -eq '共 1 条 · 偏好 1 · 薄弱点 0 · 目标 0 · 笔记 0' -and
        (Find-VisibleText '先给提示，再给完整步骤。') -and
        !(Find-Control 'MemoryDelete_mem_fixture01') -and
        (Is-Shown MemoryHint)
    } 'deleted memory stays deleted after restart'
    if (Is-Shown MemoryEmpty) { throw 'Empty hint visible after restart with one memory.' }
    if ((Find-VisibleText '在「分配律」相关题目上存在薄弱点，需要针对练习。') -or (Find-VisibleText '分配律') -or (Find-VisibleText '薄弱点') -or (Find-VisibleText '#错题')) {
        throw 'Deleted weakness came back after restart.'
    }
    if ((Find-Control MemoryStatus).Current.Name -ne '已自动记录') { throw 'Unexpected memory status after restart.' }
    if (!(Find-Control 'MemoryDelete_mem_fixture02')) { throw 'Preference delete button missing after restart.' }
    Save-Evidence '04-memory-persisted.png'
    $null = $app.CloseMainWindow()
    Assert-Exit

    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name -eq 'FinEdu 账户登录') { $w } } 'relaunch'
    $null = Wait-For { Find-Control CancelButton } 'startup cancel'
    Click CancelButton
    Assert-Exit

    # Only replace the temporary fixture. An unreadable database must not open the workspace.
    $accountFile = Join-Path $data.FullName 'FinEduApp\account.sqlite3'
    [IO.File]::WriteAllText($accountFile, 'not a database')
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w.Current.Name -eq 'FinEdu 账户登录') { $w } } 'close login'
    $null = Wait-For { (Find-Control LoginButton).Current.Name -eq '重新连接' } 'retry after account load error'
    if ((Find-Control Error).Current.Name -notlike '账户数据不可用*' -or (Find-Control Prompt)) {
        throw 'Unexpected account error state.'
    }
    Remove-Item -LiteralPath $accountFile
    Click LoginButton
    $null = Wait-For { (Find-Control LoginButton).Current.Name -eq '登录' -and (Find-Control LoginButton).Current.IsEnabled } 'reconnected'
    $null = $app.CloseMainWindow()
    Assert-Exit
    'Login UI smoke passed.'
} finally {
    if ($app -and !$app.HasExited) {
        # A modal owned window (学习档案 / 周报预览) blocks CloseMainWindow; never leave an orphan app behind.
        try { $null = $app.CloseMainWindow() } catch { }
        if (!$app.WaitForExit(7000)) {
            try { $app.Kill() } catch { }
            $null = $app.WaitForExit(3000)
        }
    }
    $accountFile = Join-Path $data.FullName 'FinEduApp\account.sqlite3'
    if (Test-Path -LiteralPath $accountFile) { Remove-Item -LiteralPath $accountFile }
    $studyFile = Join-Path $data.FullName 'FinEduApp\workspaces\student\learning.sqlite3'
    if (Test-Path -LiteralPath $studyFile) { Remove-Item -LiteralPath $studyFile }
    foreach ($dir in 'FinEduApp\workspaces\student','FinEduApp\workspaces') {
        $folder = Join-Path $data.FullName $dir
        if (Test-Path -LiteralPath $folder) { [IO.Directory]::Delete($folder, $true) }
    }
    if (Test-Path -LiteralPath "$data\FinEduApp") { [IO.Directory]::Delete("$data\FinEduApp", $true) }
    [IO.Directory]::Delete($data.FullName, $true)
}
