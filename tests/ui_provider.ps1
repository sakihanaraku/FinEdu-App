# Custom provider dialog UI smoke. Run after a Release build, with FinEdu closed.
# Starts the real Release client against tests/key_mock.py in an isolated sandbox:
# no network, fake credentials only, isolated LOCALAPPDATA, screenshots written to -EvidenceDir.
# This script is ASCII-only: UI states are matched through AutomationId / HelpText assertions.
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
$base = (New-UiSandboxRoot 'finedu-provider').FullName
$data = New-Item -ItemType Directory -Force -Path (Join-Path $base 'data')
$null = Initialize-UiSandboxFiles $data.FullName
$sandbox = Join-Path $base 'sandbox'
if (!$EvidenceDir) { $EvidenceDir = Join-Path $repo 'desktop\obj\provider-ui' }
$EvidenceDir = [IO.Path]::GetFullPath($EvidenceDir)
$null = New-Item -ItemType Directory -Force -Path $EvidenceDir

$mask = -join (1..8 | ForEach-Object { [char]0x2022 })
$customKey = 'sk-cus-unit-test-only-001'
$deepSeekKey = 'sk-ds1-unit-test-only-001'
$baseUrl = 'https://api.mock-provider.local'
$displayName = 'Mock Provider'
$goodPassword = 'study-test'
$forbidden = @('unit-test-only', $customKey)
$app = $null
$root = $null
$settingsWindow = $null
$dialog = $null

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

function Get-DialogWindow {
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'ProviderNameInput')
    # The dialog controls also show up under their owner in the UIA tree, so the main and the
    # settings window must be skipped by handle to get the modal window itself.
    $known = @()
    foreach ($element in @($root, $settingsWindow)) {
        if (!$element) { continue }
        try { $handle = $element.Current.NativeWindowHandle } catch [ElementNotAvailableException] { $handle = $null }
        if ($handle) { $known += [IntPtr]$handle }
    }
    $candidates = @()
    foreach ($window in (Get-AppWindows)) {
        try {
            if (!$window.FindFirst([TreeScope]::Descendants, $condition)) { continue }
            $handle = $window.Current.NativeWindowHandle
            if ($handle -and ($known -contains [IntPtr]$handle)) { continue }
            $candidates += $window
        } catch [ElementNotAvailableException] { continue }
    }
    if ($candidates.Count -eq 0) { return $null }
    $chosen = if ($candidates.Count -eq 1) { $candidates[0] }
              else { $candidates | Sort-Object { $_.Current.BoundingRectangle.Width } | Select-Object -First 1 }
    $rect = $chosen.Current.BoundingRectangle
    Write-Host ("dialog window: name='{0}' rect={1}x{2} handle={3}" -f $chosen.Current.Name, [int]$rect.Width, [int]$rect.Height, $chosen.Current.NativeWindowHandle)
    return $chosen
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

function Click($id) { (Find-Control $id).GetCurrentPattern([InvokePattern]::Pattern).Invoke() }

function Toggle($id) { (Find-Control $id).GetCurrentPattern([TogglePattern]::Pattern).Toggle() }

function Is-On($id) {
    $control = Find-Control $id
    if (!$control) { return $false }
    try {
        return [bool]($control.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq [ToggleState]::On)
    } catch { return $false }
}

function Find-MenuItem($id) {
    $filter = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id)
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id)
    foreach ($window in [AutomationElement]::RootElement.FindAll([TreeScope]::Children, $filter)) {
        $item = $window.FindFirst([TreeScope]::Descendants, $condition)
        if ($item -and !$item.Current.IsOffscreen) { return $item }
    }
}

function Click-Menu($id) { (Find-MenuItem $id).GetCurrentPattern([InvokePattern]::Pattern).Invoke() }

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
    if ('FinEduProviderMouse' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduProviderMouse {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
'@ -ReferencedAssemblies System.Drawing
}

function Send-Keys([string]$keys, $targetHandle = $null) {
    Ensure-Native
    $handle = if ($targetHandle) { [IntPtr]$targetHandle } else { [IntPtr]$root.Current.NativeWindowHandle }
    [FinEduProviderMouse]::SetForegroundWindow($handle) | Out-Null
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
    if (!('FinEduProviderPreview' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduProviderPreview {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window, out System.Drawing.Rectangle rect);
}
'@ -ReferencedAssemblies System.Drawing
    }
    Start-Sleep -Milliseconds 400
    # A window handle can go stale between the automation read and the capture, so re-acquire the
    # element and retry instead of capturing whatever window happens to answer.
    $handle = $null
    $bounds = [Drawing.Rectangle]::Empty
    $deadline = [DateTime]::UtcNow.AddSeconds(6)
    while ([DateTime]::UtcNow -lt $deadline) {
        $element = if ($target) { $target } else { Get-Root }
        if ($element) {
            try { $candidate = $element.Current.NativeWindowHandle } catch [ElementNotAvailableException] { $candidate = $null }
            if ($candidate) {
                $probe = [Drawing.Rectangle]::Empty
                if ([FinEduProviderPreview]::GetClientRect([IntPtr]$candidate, [ref]$probe) -and $probe.Width -gt 0 -and $probe.Height -gt 0) {
                    $handle = [IntPtr]$candidate
                    $bounds = $probe
                    break
                }
            }
        }
        Start-Sleep -Milliseconds 200
    }
    if (!$handle) { throw "No window handle for the screenshot: $path" }
    Write-Host ("shot {0} {1}x{2} handle={3}" -f (Split-Path $path -Leaf), $bounds.Width, $bounds.Height, $handle)
    $image = [Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
    $graphics = [Drawing.Graphics]::FromImage($image)
    $dc = $graphics.GetHdc()
    try {
        if (![FinEduProviderPreview]::PrintWindow($handle, $dc, 2)) { throw 'Capture failed.' }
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

function Get-SettingsHandle {
    $window = Get-SettingsWindow
    if (!$window) { $window = $settingsWindow }
    if (!$window) { throw 'Settings window not found.' }
    $script:settingsWindow = $window
    try { $handle = $window.Current.NativeWindowHandle } catch [ElementNotAvailableException] { $handle = $null }
    if (!$handle) { throw 'Settings window has no handle.' }
    return [IntPtr]$handle
}

function Save-SettingsEvidence($name) {
    # Re-acquire the window: the element captured before the modal dialog can go stale.
    $window = Get-SettingsWindow
    if (!$window) { throw "Settings window not found for $name." }
    $script:settingsWindow = $window
    $rect = $window.Current.BoundingRectangle
    Write-Host ("settings window: name='{0}' rect={1}x{2} handle={3}" -f $window.Current.Name, [int]$rect.Width, [int]$rect.Height, $window.Current.NativeWindowHandle)
    Save-Evidence $name $window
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
    if (!(Wait-Until { !(Test-SettingsShown) } 8)) { throw 'Timeout: settings closed' }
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
    Write-Host 'step: launch and register'
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name) { $w } } 'login window'
    $null = Wait-For { (Control-Enabled LoginButton) -and (Control-Enabled ToggleRegistration) } 'local backend'
    Click ToggleRegistration
    $null = Wait-For { (Is-Shown EmailBox) -and (Is-Shown ConfirmPassword) } 'registration form'
    Set-Text AccountBox 'prov_01'
    Set-Text EmailBox 'prov@example.org'
    Set-Text Password $goodPassword
    Set-Text ConfirmPassword $goodPassword
    Click LoginButton
    $null = Wait-For { (Control-Name RegistrationSuccess).Length -gt 0 -and !(Is-Shown ConfirmPassword) } 'registration succeeded'
    Sign-In 'prov_01' $goodPassword
    Open-Main 'prov_01'

    Write-Host 'step: custom panel is unconfigured'
    Open-Settings
    Click ProviderCustomTab
    $null = Wait-For { (Control-Help CustomStateLabel) -eq 'unconfigured' -and (Is-Shown ConfigureCustomButton) } 'custom panel unconfigured'
    if (Is-Shown TestCustomButton) { throw 'Test button is shown before a provider is configured.' }
    Save-SettingsEvidence '01-settings-custom-unconfigured.png'

    Write-Host 'step: open the dialog'
    Click ConfigureCustomButton
    $script:dialog = Wait-For { Get-DialogWindow } 'provider dialog' 15
    $null = Wait-For { (Is-Shown ProviderNameInput) -and (Is-Shown ProviderBaseUrlInput) -and (Is-Shown ProviderKeyInput) -and (Is-Shown ProviderPassword) } 'dialog fields'
    if (Control-Enabled SaveProviderButton) { throw 'Save must stay disabled until the model list is fetched.' }
    Save-Evidence '02-dialog-empty.png' $dialog
    $dialogHandle = [IntPtr]$dialog.Current.NativeWindowHandle

    Set-Text ProviderNameInput $displayName
    Set-Text ProviderBaseUrlInput $baseUrl
    Set-KeyText ProviderKeyInput $customKey $dialogHandle
    if (!(Wait-Until { (Control-Value ProviderKeyInput) -eq ('sk' + $mask) } 8)) {
        Save-Evidence '02b-dialog-key-unexpected.png' $dialog
        throw "Unexpected masked key preview: '$((Control-Value ProviderKeyInput))'"
    }
    Set-Text ProviderPassword $goodPassword
    Assert-NoKeyLeak

    Write-Host 'step: fetch the model list'
    Click FetchModelsButton
    $null = Wait-For { (Find-Control 'ModelEnable:mock-text-1') -and (Control-Enabled SaveProviderButton) } 'model rows and enabled save' 20
    if (Control-Enabled 'ModelText:mock-text-1') { throw 'Text input must be mandatory and locked.' }
    if (!(Is-On 'ModelText:mock-text-1')) { throw 'Text input must stay checked.' }
    Save-Evidence '03-dialog-models.png' $dialog
    Assert-NoKeyLeak

    Write-Host 'step: changing the address discards the fetched list'
    Set-Text ProviderBaseUrlInput ($baseUrl + '/v1')
    $null = Wait-For { !(Find-Control 'ModelEnable:mock-text-1') -and !(Control-Enabled SaveProviderButton) } 'stale rows discarded'
    Save-Evidence '04-dialog-invalidated.png' $dialog
    Set-Text ProviderBaseUrlInput $baseUrl
    Click FetchModelsButton
    $null = Wait-For { (Find-Control 'ModelEnable:mock-text-1') -and (Control-Enabled SaveProviderButton) } 'model rows after re-fetch' 20

    Write-Host 'step: enable models and declare input modalities'
    Toggle 'ModelEnable:mock-text-1'
    Toggle 'ModelEnable:mock-vision-1'
    Toggle 'ModelImage:mock-vision-1'
    Toggle 'ModelEnable:mock-doc-1'
    Toggle 'ModelFile:mock-doc-1'
    $null = Wait-For { (Is-On 'ModelEnable:mock-vision-1') -and (Is-On 'ModelImage:mock-vision-1') -and (Is-On 'ModelFile:mock-doc-1') } 'selection applied'
    Save-Evidence '05-dialog-selected.png' $dialog

    Write-Host 'step: save'
    Click SaveProviderButton
    $null = Wait-For { !(Find-Control ProviderNameInput) -and (Control-Help CustomStateLabel) -eq 'configured' } 'provider saved' 20
    if ((Control-Name CustomSummary) -notlike "*$baseUrl*") { throw "Summary does not mention the base URL: $(Control-Name CustomSummary)" }
    if (!(Is-Shown TestCustomButton) -or !(Is-Shown UseCustomButton) -or !(Is-Shown RemoveCustomButton)) { throw 'Custom actions are missing after saving.' }
    Assert-NoKeyLeak
    Save-SettingsEvidence '06-settings-custom-configured.png'

    Write-Host 'step: switch to the custom provider'
    Click UseCustomButton
    $null = Wait-For { Is-Shown CustomActiveBadge } 'custom provider active' 15
    Save-SettingsEvidence '07-settings-custom-active.png'

    Write-Host 'step: switch back to DeepSeek'
    # Switching back needs a configured DeepSeek key: the backend refuses with 409 otherwise.
    Click ProviderDeepSeekTab
    $null = Wait-For { (Is-Shown KeyInput) -and (Is-Shown KeyPassword) -and (Is-Shown SaveKeyButton) } 'deepseek save editor' 15
    $settingsHandle = Get-SettingsHandle
    Set-KeyText KeyInput $deepSeekKey $settingsHandle
    $null = Wait-For { (Control-Value KeyInput) -eq ('sk-ds1' + $mask) } 'deepseek key masked'
    Set-Text KeyPassword $goodPassword
    Click SaveKeyButton
    $null = Wait-For { (Control-Help KeyStateLabel) -eq 'configured' -and (Is-Shown UseDeepSeekButton) } 'deepseek key saved' 20
    Assert-NoKeyLeak
    Click UseDeepSeekButton
    $null = Wait-For { (Is-Shown DeepSeekActiveBadge) -and !(Is-Shown CustomActiveBadge) } 'deepseek provider active' 15
    Save-SettingsEvidence '08-settings-deepseek-active.png'
    Close-Settings
    Stop-TestApp

    'Custom provider dialog UI smoke passed.'
} finally {
    if ($app -and !$app.HasExited) { $null = $app.CloseMainWindow(); Start-Sleep -Milliseconds 800 }
    if ($app -and !$app.HasExited) { $app.Kill() }
}
