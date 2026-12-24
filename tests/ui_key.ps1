# DeepSeek key management UI smoke. Run after a Release build, with FinEdu closed.
# Starts the real Release client against tests/key_mock.py in an isolated sandbox:
# no network, fake keys only, isolated LOCALAPPDATA, screenshots written to -EvidenceDir.
# This script is ASCII-only: Chinese UI states are matched via \uXXXX regex escapes and
# AutomationId / HelpText / fixed-mask assertions.
using namespace System.Windows.Automation
param([string]$EvidenceDir)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing

$repo = Split-Path $PSScriptRoot
$exe = Join-Path $repo 'desktop\bin\Release\net8.0-windows\FinEduApp.exe'
if (!(Test-Path $exe)) { throw 'Release build missing: run dotnet build desktop\FinEduApp.csproj -c Release first.' }
# Never disturb a FinEdu the user started from this checkout.
$repoBin = (Join-Path $repo 'desktop\bin').TrimEnd('\') + '\'
$running = @(Get-Process FinEduApp -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and $_.Path.StartsWith($repoBin, [System.StringComparison]::OrdinalIgnoreCase) })
if ($running.Count -gt 0) { throw 'Close the FinEdu instance started from this checkout before testing.' }

. (Join-Path $PSScriptRoot 'ui_sandbox.ps1')
$base = (New-UiSandboxRoot 'finedu-key').FullName
$data = New-Item -ItemType Directory -Force -Path (Join-Path $base 'data')
$null = Initialize-UiSandboxFiles $data.FullName
$sandbox = Join-Path $base 'sandbox'
if (!$EvidenceDir) { $EvidenceDir = Join-Path $repo 'desktop\obj\key-ui' }
$EvidenceDir = [IO.Path]::GetFullPath($EvidenceDir)
$null = New-Item -ItemType Directory -Force -Path $EvidenceDir

$mask = -join (1..8 | ForEach-Object { [char]0x2022 })
$keyA = 'sk-reg-unit-test-only-001'
$keyB = 'sk-aaa-unit-test-only-111'
$keyC = 'sk-bbb-unit-test-only-222'
$keyTyped = 'sk-typ-unit-test-only-333'
$goodPassword = 'study-test'
$stateConfigured = '\u5df2\u914d\u7f6e'
$stateUnconfigured = '\u5c1a\u672a\u914d\u7f6e'
$sourceDatabase = '\u6570\u636e\u5e93'
$forbidden = @('unit-test-only', $keyA, $keyB, $keyC, $keyTyped)
$app = $null
$root = $null
$settingsWindow = $null

function Initialize-Sandbox {
    $null = New-Item -ItemType Directory -Path "$sandbox\backend", "$sandbox\.venv\Scripts" -Force
    Copy-Item (Split-Path $exe) "$sandbox\bin" -Recurse
    Copy-Item "$repo\.venv\Scripts\python.exe" "$sandbox\.venv\Scripts"
    Copy-Item "$repo\.venv\pyvenv.cfg" "$sandbox\.venv"
    Copy-Item "$repo\backend\__init__.py" "$sandbox\backend"
    Copy-Item "$repo\tests\key_mock.py" "$sandbox\backend\__main__.py"
}

function Start-TestApp {
    $info = [Diagnostics.ProcessStartInfo]::new("$sandbox\bin\FinEduApp.exe")
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $sandbox
    $info.EnvironmentVariables['LOCALAPPDATA'] = $data.FullName
    $info.EnvironmentVariables['__COMPAT_LAYER'] = 'DPIUNAWARE'
    $info.EnvironmentVariables.Remove('FINEDU_DEEPSEEK_KEY')
    $info.EnvironmentVariables['FINEDU_TEST_ROOT'] = $repo
    # .NET processes cannot write to the default %TEMP% in this sandbox.
    $info.EnvironmentVariables['TEMP'] = $sandbox
    $info.EnvironmentVariables['TMP'] = $sandbox
    return [Diagnostics.Process]::Start($info)
}

function Wait-For([scriptblock]$check, $message, [int]$seconds = 30) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        if ($app.HasExited) { throw "Unexpected exit: $message" }
        try {
            $result = & $check
            if ($result) { return $result }
        } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timeout: $message"
}

function Wait-Until([scriptblock]$check, [int]$seconds = 8) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($app.HasExited) { throw 'Unexpected exit while waiting.' }
        try { if (& $check) { return $true } } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 150
    }
    return $false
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
    if ($found) { return $found }
    foreach ($window in (Get-AppWindows)) {
        try { $found = $window.FindFirst([TreeScope]::Descendants, $condition) } catch [ElementNotAvailableException] { continue }
        if ($found) { return $found }
    }
    return $null
}

function Is-Shown($id) {
    $control = Find-Control $id
    if (!$control) { return $false }
    try {
        $rect = $control.Current.BoundingRectangle
        return ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$control.Current.IsOffscreen)
    } catch [ElementNotAvailableException] { return $false }
}

function Control-Name($id) {
    $control = Find-Control $id
    if (!$control) { return '' }
    try { return [string]$control.Current.Name } catch [ElementNotAvailableException] { return '' }
}

function Control-Enabled($id) {
    $control = Find-Control $id
    if (!$control) { return $false }
    try { return [bool]$control.Current.IsEnabled } catch [ElementNotAvailableException] { return $false }
}

function Control-Help($id) {
    $control = Find-Control $id
    if (!$control) { return '' }
    try { return [string]$control.Current.HelpText } catch [ElementNotAvailableException] { return '' }
}

function Control-Value($id) {
    $control = Find-Control $id
    if (!$control) { return '' }
    try { return [string]$control.GetCurrentPattern([ValuePattern]::Pattern).Current.Value } catch { return '' }
}

function Get-SettingsWindow {
    # The settings page is hosted in its own modal window (820x560). Walk up from the nav
    # control to the nearest window ancestor that owns a real handle and is not the main
    # window, so a screenshot can never silently fall back to the main window.
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'SettingsNav')
    $nav = $null
    try { $nav = $root.FindFirst([TreeScope]::Descendants, $condition) } catch [ElementNotAvailableException] { $nav = $null }
    if (!$nav) {
        foreach ($window in (Get-AppWindows)) {
            try { $nav = $window.FindFirst([TreeScope]::Descendants, $condition) } catch [ElementNotAvailableException] { continue }
            if ($nav) { break }
        }
    }
    if (!$nav) { return $null }
    $rootHandle = $null
    try {
        $handle = $root.Current.NativeWindowHandle
        if ($handle) { $rootHandle = [IntPtr]$handle }
    } catch [ElementNotAvailableException] { }
    $walker = [TreeWalker]::ControlViewWalker
    $node = $nav
    while ($node) {
        try { $parent = $walker.GetParent($node) } catch [ElementNotAvailableException] { $parent = $null }
        if (!$parent) { break }
        try {
            if ($parent.Current.ControlType -eq [ControlType]::Window) {
                $handle = $parent.Current.NativeWindowHandle
                if ($handle -and (!$rootHandle -or ([IntPtr]$handle -ne $rootHandle))) { return $parent }
            }
        } catch [ElementNotAvailableException] { }
        $node = $parent
    }
    return $null
}

function Save-SettingsEvidence($name) {
    $window = Get-SettingsWindow
    if (!$window) { throw "Settings window not found for $name." }
    $script:settingsWindow = $window
    $rect = $window.Current.BoundingRectangle
    Write-Host ("settings window: name='{0}' rect={1}x{2} handle={3}" -f $window.Current.Name, [int]$rect.Width, [int]$rect.Height, $window.Current.NativeWindowHandle)
    Save-Evidence $name $window
}

function Get-SettingsHandle {
    $window = Get-SettingsWindow
    if (!$window) { $window = $settingsWindow }
    if (!$window) { throw 'Settings window not found.' }
    $script:settingsWindow = $window
    try { $handle = $window.Current.NativeWindowHandle } catch [ElementNotAvailableException] { $handle = $null }
    if (!$handle) { throw 'Settings window has no handle.' }
    return [IntPtr]$handle
}

function Test-SettingsShown {
    $window = Get-SettingsWindow
    if (!$window) { return $false }
    try {
        $nav = $window.FindFirst([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'SettingsNav'))
        if (!$nav) { return $false }
        $rect = $nav.Current.BoundingRectangle
        return ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$nav.Current.IsOffscreen)
    } catch [ElementNotAvailableException] { return $false }
}

function Click($id) { (Find-Control $id).GetCurrentPattern([InvokePattern]::Pattern).Invoke() }

function Find-MenuItem($id) {
    $filter = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id)
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id)
    foreach ($window in [AutomationElement]::RootElement.FindAll([TreeScope]::Children, $filter)) {
        $item = $window.FindFirst([TreeScope]::Descendants, $condition)
        if ($item -and !$item.Current.IsOffscreen) { return $item }
    }
}

function Click-Menu($id) {
    (Find-MenuItem $id).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

function Logout {
    # Settings and sign-out live in the account button's popup menu; signing out reopens the login dialog.
    Click Account
    $null = Wait-For { Find-MenuItem AccountMenuLogout } 'account menu logout'
    Click-Menu AccountMenuLogout
}


function Set-Text([string]$id, [string]$text) {
    $control = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($app.HasExited) { throw "Unexpected exit waiting for input $id" }
        try {
            $candidate = Find-Control $id
            if ($candidate -and $candidate.Current.IsEnabled) { $control = $candidate; break }
        } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    }
    if (!$control) { throw "Timeout: input $id" }
    $control.GetCurrentPattern([ValuePattern]::Pattern).SetValue($text)
    Start-Sleep -Milliseconds 80
}

function Sign-In($name, $password) {
    Set-Text AccountBox $name
    Set-Text Password $password
    Click LoginButton
}

function Ensure-Native {
    if ('FinEduKeyMouse' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduKeyMouse {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
'@ -ReferencedAssemblies System.Drawing
}

function Send-Keys([string]$keys, $targetHandle = $null) {
    Ensure-Native
    $handle = if ($targetHandle) { [IntPtr]$targetHandle } else { [IntPtr]$root.Current.NativeWindowHandle }
    [FinEduKeyMouse]::SetForegroundWindow($handle) | Out-Null
    Start-Sleep -Milliseconds 250
    [System.Windows.Forms.SendKeys]::SendWait($keys)
    Start-Sleep -Milliseconds 250
}

function Set-KeyText([string]$id, [string]$text, $targetHandle = $null) {
    $element = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($app.HasExited) { throw "Unexpected exit waiting for key input $id" }
        try {
            $candidate = Find-Control $id
            if ($candidate -and $candidate.Current.IsEnabled) { $element = $candidate; break }
        } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    }
    if (!$element) { throw "Timeout: key input $id" }
    $element.SetFocus()
    Start-Sleep -Milliseconds 150
    [System.Windows.Forms.Clipboard]::SetText($text)
    Start-Sleep -Milliseconds 100
    Send-Keys '^v' $targetHandle
    Start-Sleep -Milliseconds 250
}

function Save-Shot($path, $target = $null) {
    if (!('FinEduKeyPreview' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduKeyPreview {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window, out System.Drawing.Rectangle rect);
}
'@ -ReferencedAssemblies System.Drawing
    }
    Start-Sleep -Milliseconds 400
    # A window handle can go stale between the automation read and the capture, so re-acquire the
    # element and retry instead of capturing whatever window happens to answer.
    $window = $null
    $bounds = [Drawing.Rectangle]::Empty
    $deadline = [DateTime]::UtcNow.AddSeconds(6)
    while ([DateTime]::UtcNow -lt $deadline) {
        $element = if ($target) { $target } else { Get-Root }
        if ($element) {
            try { $candidate = $element.Current.NativeWindowHandle } catch [ElementNotAvailableException] { $candidate = $null }
            if ($candidate) {
                $probe = [Drawing.Rectangle]::Empty
                if ([FinEduKeyPreview]::GetClientRect([IntPtr]$candidate, [ref]$probe) -and $probe.Width -gt 0 -and $probe.Height -gt 0) {
                    $window = [IntPtr]$candidate
                    $bounds = $probe
                    break
                }
            }
        }
        Start-Sleep -Milliseconds 200
    }
    if (!$window) { throw "No window handle for the screenshot: $path" }
    Write-Host ("shot {0} {1}x{2} handle={3}" -f (Split-Path $path -Leaf), $bounds.Width, $bounds.Height, $window)
    $image = [Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
    $graphics = [Drawing.Graphics]::FromImage($image)
    $dc = $graphics.GetHdc()
    try {
        if (![FinEduKeyPreview]::PrintWindow($window, $dc, 2)) { throw 'Capture failed.' }
    } finally {
        $graphics.ReleaseHdc($dc)
        $graphics.Dispose()
    }
    try { $image.Save($path, [Drawing.Imaging.ImageFormat]::Png) }
    finally { $image.Dispose() }
}

function Save-Evidence($name, $target = $null) { Save-Shot (Join-Path $EvidenceDir $name) $target }

function Assert-NoKeyLeak {
    foreach ($window in (Get-AppWindows)) {
        try {
            foreach ($element in $window.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)) {
                $name = $element.Current.Name
                if ($name) {
                    foreach ($secret in $forbidden) {
                        if ($name.Contains($secret)) { throw 'A full test key appeared in a UI element name.' }
                    }
                }
                try {
                    $value = [string]$element.GetCurrentPattern([ValuePattern]::Pattern).Current.Value
                    if ($value) {
                        foreach ($secret in $forbidden) {
                            if ($value.Contains($secret)) { throw 'A full test key appeared in a UI value.' }
                        }
                    }
                } catch [InvalidOperationException] { } catch [ElementNotAvailableException] { }
            }
        } catch [ElementNotAvailableException] { }
    }
}

function Open-Settings {
    Click Account
    $null = Wait-For { Find-MenuItem AccountMenuSettings } 'account menu'
    Click-Menu AccountMenuSettings
    $null = Wait-For { (Is-Shown SettingsNav) -and (Is-Shown KeyStateLabel) } 'key settings page' 20
    $script:settingsWindow = Wait-For { Get-SettingsWindow } 'settings window element' 15
}

function Close-Settings {
    $window = Get-SettingsWindow
    if (!$window) { $window = $settingsWindow }
    if (!$window) { throw 'Settings window not found for closing.' }
    $script:settingsWindow = $window
    try { $window.GetCurrentPattern([WindowPattern]::Pattern).Close() } catch [ElementNotAvailableException] { }
    if (!(Wait-Until { !(Test-SettingsShown) } 8)) {
        Ensure-Native
        $handle = Get-SettingsHandle
        $rootHandle = $null
        try { $candidate = $root.Current.NativeWindowHandle; if ($candidate) { $rootHandle = [IntPtr]$candidate } } catch [ElementNotAvailableException] { }
        if ($rootHandle -and $handle -eq $rootHandle) { throw 'Settings window handle equals the main window handle.' }
        [FinEduKeyMouse]::SetForegroundWindow($handle) | Out-Null
        Start-Sleep -Milliseconds 400
        [System.Windows.Forms.SendKeys]::SendWait('%{F4}')
        if (!(Wait-Until { !(Test-SettingsShown) } 8)) { throw 'Timeout: settings closed' }
    }
    $null = Wait-For { Find-Control Prompt } 'main window after settings'
}

function Stop-TestApp {
    $null = $app.CloseMainWindow()
    if (!$app.WaitForExit(10000)) { throw 'App did not exit cleanly.' }
    if (Get-CimInstance Win32_Process -Filter "ParentProcessId=$($app.Id) AND Name='python.exe'") {
        throw 'Backend still running.'
    }
    $script:app = $null
    $script:root = $null
    $script:settingsWindow = $null
}

function Open-Main([string]$account) {
    $script:root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name -and !(Find-Control Password)) { $w } } "main window for $account"
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($app.HasExited) { throw "Unexpected exit waiting for session $account" }
        $name = Control-Name Account
        if ($name -like "*$account*") { break }
        Start-Sleep -Milliseconds 120
    }
    if ((Control-Name Account) -notlike "*$account*") { throw "Session $account did not appear: $(Control-Name Account)" }
    $null = Wait-For { Control-Enabled Account } 'account button enabled'
}

Initialize-Sandbox
try {
    Write-Host 'step: launch 1 (keyless account)'
    # ---- Launch 1: keyless account registers and signs in, unconfigured by default.
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name) { $w } } 'login window'
    $null = Wait-For { (Control-Enabled LoginButton) -and (Control-Enabled ToggleRegistration) } 'local backend'
    Click ToggleRegistration
    $null = Wait-For { (Is-Shown EmailBox) -and (Is-Shown ConfirmPassword) -and (Is-Shown RegistrationKey) -and (Is-Shown GetKeyLink) } 'registration form with key field'
    Set-Text AccountBox 'nokey_01'
    Set-Text EmailBox 'nokey@example.org'
    Set-Text Password $goodPassword
    Set-Text ConfirmPassword $goodPassword
    Save-Evidence '00-register-keyless.png'
    Click LoginButton
    $null = Wait-For { (Control-Name RegistrationSuccess).Length -gt 0 -and !(Is-Shown RegistrationKey) -and !(Is-Shown ConfirmPassword) } 'keyless registration succeeded'
    Sign-In 'nokey_01' $goodPassword
    Open-Main 'nokey_01'
    $null = Wait-For { (Control-Name KeyState) -match $stateUnconfigured } 'keyless account is unconfigured'
    if ((Control-Name KeyState) -match $stateConfigured) { throw 'Keyless account reported a configured key.' }
    Save-Evidence '01-main-unconfigured.png'
    Write-Host 'step: keyless account ok'
    Stop-TestApp

    Write-Host 'step: launch 2 (register with key)'
    # ---- Launch 2: register with a key, verify masking and settings operations.
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name) { $w } } 'login window 2'
    $null = Wait-For { (Control-Enabled LoginButton) -and (Control-Enabled ToggleRegistration) } 'local backend 2'
    Click ToggleRegistration
    $null = Wait-For { (Is-Shown EmailBox) -and (Is-Shown RegistrationKey) -and (Is-Shown GetKeyLink) -and (Is-Shown KeyHint) } 'registration form widgets'
    Set-Text AccountBox 'keyuser_01'
    Set-Text EmailBox 'keyuser@example.org'
    Set-Text Password $goodPassword
    Set-Text ConfirmPassword $goodPassword

    # Step 1: paste trims whitespace, shows only the first 6 characters plus a fixed 8-bullet mask.
    Set-KeyText RegistrationKey ('   ' + $keyA + '   ')
    $null = Wait-For { (Control-Value RegistrationKey) -eq ('sk-reg' + $mask) } 'pasted key masked on registration form'
    if ((Control-Value RegistrationKey).Length -ne 14) { throw 'Masked preview is not 6 + fixed 8.' }
    Assert-NoKeyLeak
    Write-Host 'step: paste mask ok'

    # Copy is blocked: select all then Ctrl+C must not put the full key on the clipboard.
    [System.Windows.Forms.Clipboard]::Clear()
    (Find-Control RegistrationKey).SetFocus()
    Send-Keys '^a'
    Send-Keys '^c'
    Start-Sleep -Milliseconds 150
    $clip = [string][System.Windows.Forms.Clipboard]::GetText()
    if ($clip.Contains('unit-test-only')) { throw 'Copying the key into the clipboard succeeded.' }
    Send-Keys '{DELETE}'
    $null = Wait-For { (Control-Value RegistrationKey) -eq '' } 'select all + delete clears the key input'
    Write-Host 'step: copy/delete guard ok'

    # Real typing also goes through the masked control (never the TextBox text).
    Send-Keys $keyTyped
    $null = Wait-For { (Control-Value RegistrationKey) -eq ('sk-typ' + $mask) } 'typed key masked'
    Assert-NoKeyLeak
    (Find-Control RegistrationKey).SetFocus()
    Send-Keys '^a'
    Send-Keys '{DELETE}'
    $null = Wait-For { (Control-Value RegistrationKey) -eq '' } 'typed key cleared'
    Write-Host 'step: typed key ok'

    # Switching forms clears the key input.
    Set-KeyText RegistrationKey $keyA
    $null = Wait-For { (Control-Value RegistrationKey) -eq ('sk-reg' + $mask) } 'key typed before switching forms'
    Click ToggleRegistration
    $null = Wait-For { !(Is-Shown EmailBox) -and !(Is-Shown RegistrationKey) } 'back to sign-in'
    Click ToggleRegistration
    $null = Wait-For { (Is-Shown EmailBox) -and (Is-Shown RegistrationKey) } 'registration reopened'
    if ((Control-Value RegistrationKey) -ne '') { throw 'Key input was not cleared when switching forms.' }

    Set-Text AccountBox 'keyuser_01'
    Set-Text EmailBox 'keyuser@example.org'
    Set-Text Password $goodPassword
    Set-Text ConfirmPassword $goodPassword
    Set-KeyText RegistrationKey $keyA
    $null = Wait-For { (Control-Value RegistrationKey) -eq ('sk-reg' + $mask) } 'registration key masked'
    Assert-NoKeyLeak
    Save-Evidence '01-register-key.png'
    Write-Host 'step: register screenshot saved'
    Click LoginButton
    $null = Wait-For { (Control-Name RegistrationSuccess).Length -gt 0 -and !(Is-Shown RegistrationKey) -and !(Is-Shown ConfirmPassword) } 'registration with key succeeded'
    Assert-NoKeyLeak
    Write-Host 'step: registration with key succeeded'

    Sign-In 'keyuser_01' $goodPassword
    Open-Main 'keyuser_01'
    $null = Wait-For { (Control-Name KeyState) -match $stateConfigured } 'main window shows configured key' 20

    Write-Host 'step: main window configured'
    # Step 2: settings page shows configured state, masked summary and source.
    Open-Settings
    $null = Wait-For { (Control-Help KeyStateLabel) -eq 'configured' } 'settings shows configured'
    if ((Control-Name KeyMasked) -ne ('sk-reg' + $mask)) { throw "Unexpected masked summary: $(Control-Name KeyMasked)" }
    if ((Control-Help KeySourceMeta) -ne 'database') { throw "Unexpected source: $(Control-Help KeySourceMeta)" }
    if ((Control-Name KeySourceMeta) -notmatch $sourceDatabase) { throw 'Source label does not mention the database.' }
    if (!(Is-Shown ChangeKeyButton) -or !(Is-Shown RemoveKeyButton) -or !(Is-Shown TestKeyButton) -or (Is-Shown SaveKeyButton)) { throw 'Configured actions do not match.' }
    Assert-NoKeyLeak
    Save-SettingsEvidence '02-settings-configured.png'
    Write-Host 'step: settings configured shown'

    # Test connection shows the Chinese message returned by the mock backend.
    $beforeMessage = Control-Name KeyMessage
    Click TestKeyButton
    $null = Wait-For { (Control-Enabled TestKeyButton) -and (Control-Name KeyMessage).Length -gt 0 -and (Control-Name KeyMessage) -ne $beforeMessage } 'test connection message' 15
    if ((Control-Name KeyError).Length -gt 0) { throw "Test connection reported an error: $(Control-Name KeyError)" }
    Write-Host ('step: test connection -> ' + (Control-Name KeyMessage))

    # Step 4: wrong current password is rejected and the old summary stays.
    Click ChangeKeyButton
    $null = Wait-For { (Is-Shown KeyInput) -and (Is-Shown KeyPassword) -and (Is-Shown ConfirmChangeButton) } 'change key editor'
    $settingsHandle = Get-SettingsHandle
    Set-KeyText KeyInput $keyC $settingsHandle
    $null = Wait-For { (Control-Value KeyInput) -eq ('sk-bbb' + $mask) } 'new key masked in settings'
    Write-Host 'step: change editor key masked'
    Set-Text KeyPassword 'wrong-pass'
    Click ConfirmChangeButton
    $null = Wait-For { (Control-Name KeyError).Length -gt 0 -and (Control-Enabled ConfirmChangeButton) } 'wrong password rejected'
    if ((Control-Name KeyMasked) -ne ('sk-reg' + $mask)) { throw 'Masked summary changed after a rejected password.' }
    if ((Control-Help KeyStateLabel) -ne 'configured') { throw 'State changed after a rejected password.' }
    if ((Control-Value KeyInput) -ne ('sk-bbb' + $mask)) { throw 'New key input was lost after a rejected password.' }
    Assert-NoKeyLeak
    Write-Host 'step: wrong password rejected'

    # Step 3: correct current password changes the key and the summary.
    Set-Text KeyPassword $goodPassword
    Click ConfirmChangeButton
    $null = Wait-For { (Is-Shown ChangeKeyButton) -and !(Is-Shown ConfirmChangeButton) -and (Control-Name KeyMasked) -eq ('sk-bbb' + $mask) } 'key changed'
    if ((Control-Help KeyStateLabel) -ne 'configured') { throw 'State is not configured after changing the key.' }
    if ((Control-Help KeySourceMeta) -ne 'database') { throw 'Source is not database after changing the key.' }
    Assert-NoKeyLeak
    Save-SettingsEvidence '03-settings-changed.png'
    Write-Host 'step: key changed'

    # Step 5: remove key with the current password.
    Click RemoveKeyButton
    $null = Wait-For { (Is-Shown ConfirmRemoveButton) -and (Is-Shown KeyPassword) -and !(Is-Shown KeyInput) } 'remove key editor'
    Set-Text KeyPassword $goodPassword
    Click ConfirmRemoveButton
    $null = Wait-For { (Is-Shown SaveKeyButton) -and !(Is-Shown ChangeKeyButton) -and (Control-Help KeyStateLabel) -eq 'unconfigured' } 'key removed'
    if (Is-Shown KeyMasked) { throw 'Masked summary is still shown after removal.' }
    if ((Control-Help KeySourceMeta) -ne 'none') { throw "Unexpected source after removal: $(Control-Help KeySourceMeta)" }
    Assert-NoKeyLeak
    Save-SettingsEvidence '04-settings-removed.png'
    Write-Host 'step: key removed'
    Close-Settings
    $null = Wait-For { (Control-Name KeyState) -match $stateUnconfigured } 'main window updates after settings closes' 15
    Stop-TestApp

    Write-Host 'step: launch 3 (restart after removal)'
    # ---- Launch 3: removed key stays removed after restart; saving from settings works.
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name) { $w } } 'login window 3'
    $null = Wait-For { (Control-Enabled LoginButton) -and (Control-Enabled ToggleRegistration) } 'local backend 3'
    Sign-In 'keyuser_01' $goodPassword
    Open-Main 'keyuser_01'
    $null = Wait-For { (Control-Name KeyState) -match $stateUnconfigured } 'removed key stays removed after restart' 20
    Open-Settings
    $null = Wait-For { (Control-Help KeyStateLabel) -eq 'unconfigured' -and (Is-Shown SaveKeyButton) -and (Is-Shown KeyInput) -and (Is-Shown KeyPassword) } 'unconfigured settings after restart'
    $settingsHandle = Get-SettingsHandle
    Set-KeyText KeyInput $keyA $settingsHandle
    $null = Wait-For { (Control-Value KeyInput) -eq ('sk-reg' + $mask) } 'save key masked in settings'
    Set-Text KeyPassword $goodPassword
    Click SaveKeyButton
    $null = Wait-For { (Control-Help KeyStateLabel) -eq 'configured' -and (Control-Name KeyMasked) -eq ('sk-reg' + $mask) -and (Is-Shown ChangeKeyButton) } 'key saved from settings'
    if ((Control-Help KeySourceMeta) -ne 'database') { throw 'Source is not database after saving from settings.' }
    Assert-NoKeyLeak
    Save-SettingsEvidence '05-settings-saved.png'
    Write-Host 'step: key saved from settings'
    Close-Settings
    Stop-TestApp

    Write-Host 'step: launch 4 (restart after saving)'
    # ---- Launch 4: configured key survives restart; demo account shows the risk hint.
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name) { $w } } 'login window 4'
    $null = Wait-For { (Control-Enabled LoginButton) -and (Control-Enabled ToggleRegistration) } 'local backend 4'
    Sign-In 'keyuser_01' $goodPassword
    Open-Main 'keyuser_01'
    $null = Wait-For { (Control-Name KeyState) -match $stateConfigured } 'configured key survives restart' 20
    Open-Settings
    $null = Wait-For { (Control-Help KeyStateLabel) -eq 'configured' -and (Control-Name KeyMasked) -eq ('sk-reg' + $mask) -and (Control-Help KeySourceMeta) -eq 'database' } 'settings after restart'
    Assert-NoKeyLeak
    Save-SettingsEvidence '06-settings-restarted.png'
    Write-Host 'step: configured key survived restart'
    Close-Settings

    # Built-in demo account (teacher/teacher, public password) shows the personal-key risk hint.
    Logout
    $null = Wait-For { (Is-Shown AccountBox) -and (Is-Shown Password) } 'login dialog after logout'
    Sign-In 'teacher' 'teacher'
    Open-Main 'teacher'
    Open-Settings
    $null = Wait-For { (Is-Shown KeyDemoWarning) -and (Control-Help KeyStateLabel) -eq 'unconfigured' -and (Is-Shown SaveKeyButton) } 'demo warning shown'
    Save-SettingsEvidence '07-settings-demo-warning.png'
    Write-Host 'step: demo warning shown'
    Close-Settings
    Stop-TestApp

    'DeepSeek key management UI smoke passed.'
} finally {
    if ($app -and !$app.HasExited) { $null = $app.CloseMainWindow(); Start-Sleep -Milliseconds 800 }
    if ($app -and !$app.HasExited) { $app.Kill() }
}
