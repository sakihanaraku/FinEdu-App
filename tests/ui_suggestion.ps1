# Smart input suggestion (ghost text) UI smoke. Run after a Release build, with FinEdu closed.
# Starts the real Release client against tests/suggestion_mock.py in an isolated sandbox:
# no network, no real key, isolated LOCALAPPDATA, screenshots written to -EvidenceDir.
using namespace System.Windows.Automation
param([string]$EvidenceDir, [switch]$SubmissionCheck,
      [ValidateSet('Release','Verified')][string]$Configuration = 'Release')

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing

$repo = Split-Path $PSScriptRoot
$exe = Join-Path $repo "desktop\bin\$Configuration\net8.0-windows\FinEduApp.exe"
if (!(Test-Path $exe)) { throw 'Release build missing: run dotnet build desktop\FinEduApp.csproj -c Release first.' }
# Never disturb a FinEdu the user started from this checkout.
$repoBin = (Join-Path $repo 'desktop\bin').TrimEnd('\') + '\'
$running = @(Get-Process FinEduApp -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and $_.Path.StartsWith($repoBin, [System.StringComparison]::OrdinalIgnoreCase) })
# SubmissionCheck uses only process-scoped UIA, no global keyboard or mouse events.
if (!$SubmissionCheck -and $running.Count -gt 0) { throw 'Close the FinEdu instance started from this checkout before testing.' }

. (Join-Path $PSScriptRoot 'ui_sandbox.ps1')
$base = (New-UiSandboxRoot 'finedu-suggest').FullName
$data = New-Item -ItemType Directory -Force -Path (Join-Path $base 'data')
$null = Initialize-UiSandboxFiles $data.FullName
$sandbox = Join-Path $base 'sandbox'
if (!$EvidenceDir) { $EvidenceDir = Join-Path $repo 'desktop\obj\suggestion-ui' }
$EvidenceDir = [IO.Path]::GetFullPath($EvidenceDir)
$null = New-Item -ItemType Directory -Force -Path $EvidenceDir

function Start-TestApp {
    $null = New-Item -ItemType Directory -Path "$sandbox\backend", "$sandbox\.venv\Scripts" -Force
    Copy-Item (Split-Path $exe) "$sandbox\bin" -Recurse
    Copy-Item "$repo\.venv\Scripts\python.exe" "$sandbox\.venv\Scripts"
    Copy-Item "$repo\.venv\pyvenv.cfg" "$sandbox\.venv"
    Copy-Item "$repo\backend\__init__.py" "$sandbox\backend"
    Copy-Item "$repo\tests\suggestion_mock.py" "$sandbox\backend\__main__.py"
    $info = [Diagnostics.ProcessStartInfo]::new("$sandbox\bin\FinEduApp.exe")
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $sandbox
    $info.EnvironmentVariables['LOCALAPPDATA'] = $data.FullName
    $info.EnvironmentVariables['__COMPAT_LAYER'] = 'DPIUNAWARE'
    $info.EnvironmentVariables.Remove('FINEDU_DEEPSEEK_KEY')
    $info.EnvironmentVariables['FINEDU_DEEPSEEK_KEY'] = 'sk-unit-test-only'
    $info.EnvironmentVariables['FINEDU_TEST_ROOT'] = $repo
    $info.EnvironmentVariables['FINEDU_TEST_SLOW'] = 'SLOWTASK'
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

function Get-AppWindows {
    $filter = [AndCondition]::new(
        [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $app.Id),
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Window))
    if ($SubmissionCheck) { return @([AutomationElement]::RootElement.FindAll([TreeScope]::Children, $filter)) }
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
    $rect = $control.Current.BoundingRectangle
    return ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$control.Current.IsOffscreen)
}

function Get-SettingsWindow {
    # The settings window can hang off the main window in the UIA tree (owned WPF window),
    # so pick the window that owns SettingsNav AND is not the main window itself.
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, 'SettingsNav')
    $candidates = @()
    $candidates += (Get-AppWindows)
    try {
        $candidates += @($root.FindAll([TreeScope]::Descendants,
            [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Window)))
    } catch [ElementNotAvailableException] { }
    $rootHandle = [IntPtr]$root.Current.NativeWindowHandle
    foreach ($window in $candidates) {
        try {
            if ([IntPtr]$window.Current.NativeWindowHandle -eq $rootHandle) { continue }
            $nav = $window.FindFirst([TreeScope]::Descendants, $condition)
        } catch [ElementNotAvailableException] { continue }
        if ($nav) { return $window }
    }
    return $null
}

function Test-SettingsShown {
    # Judge by visibility, not existence: a closed window can leave a stale node behind.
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

function Wait-Until([scriptblock]$check, [int]$seconds = 8) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($app.HasExited) { throw 'Unexpected exit while waiting.' }
        try { if (& $check) { return $true } } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 150
    }
    return $false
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


function Sign-In($name, $password) {
    (Find-Control AccountBox).GetCurrentPattern([ValuePattern]::Pattern).SetValue($name)
    (Find-Control Password).GetCurrentPattern([ValuePattern]::Pattern).SetValue($password)
    Click LoginButton
}

function Ensure-Native {
    if ('FinEduMouse' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduMouse {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
'@ -ReferencedAssemblies System.Drawing
}

function Send-Keys([string]$keys) {
    Ensure-Native
    [FinEduMouse]::SetForegroundWindow([IntPtr]$root.Current.NativeWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 250
    [System.Windows.Forms.SendKeys]::SendWait($keys)
    Start-Sleep -Milliseconds 250
}

function Click-Mouse($id) {
    $element = Find-Control $id
    $rect = $element.Current.BoundingRectangle
    $x = [int]($rect.Left + $rect.Width / 2)
    $y = [int]($rect.Top + $rect.Height / 2)
    [FinEduMouse]::SetForegroundWindow([IntPtr]$root.Current.NativeWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 200
    [FinEduMouse]::SetCursorPos($x, $y) | Out-Null
    Start-Sleep -Milliseconds 120
    $owner = [uint32]0
    $under = [FinEduMouse]::WindowFromPoint((New-Object System.Drawing.Point($x, $y)))
    [FinEduMouse]::GetWindowThreadProcessId($under, [ref]$owner) | Out-Null
    if ($owner -ne $app.Id) { throw "The click point is not over the FinEdu window (pid $owner)." }
    [FinEduMouse]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 80
    [FinEduMouse]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 200
}

function Save-Shot($path, $target = $null) {
    if (!('FinEduPreview' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduPreview {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window, out System.Drawing.Rectangle rect);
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

function Save-Evidence($name, $target = $null) { Save-Shot (Join-Path $EvidenceDir $name) $target }

function Assert-NoMarker {
    foreach ($window in (Get-AppWindows)) {
        try {
            foreach ($element in $window.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)) {
                $name = $element.Current.Name
                if ($name -and $name -like '*FINEDU_SUGGESTION*') { throw 'Suggestion marker leaked into the UI.' }
            }
        } catch [ElementNotAvailableException] { }
    }
}

function Set-Prompt([string]$text) {
    (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).SetValue($text)
    Start-Sleep -Milliseconds 150
}

function Prompt-Value { (Find-Control Prompt).GetCurrentPattern([ValuePattern]::Pattern).Current.Value }

function Submit-Turn([string]$text) {
    Set-Prompt $text
    $null = Wait-For { (Find-Control Run).Current.IsEnabled } 'run enabled'
    Click Run
}

function Wait-Idle {
    $null = Wait-For { !(Is-Shown ChatStop) -and !(Is-Shown Stop) } 'job finished' 40
}

function Test-Submission([string]$modeName, [bool]$chat, [string]$question, [switch]$Cancel) {
    $root = Get-Root
    $buttons = @($root.FindAll([TreeScope]::Descendants, [PropertyCondition]::new(
        [AutomationElement]::ControlTypeProperty, [ControlType]::RadioButton)) | Where-Object { $_.Current.BoundingRectangle.Width -gt 0 })
    $mode = $buttons | Where-Object { $_.Current.Name -eq $modeName } | Select-Object -First 1
    if (!$mode) { throw "Missing mode: $modeName, visible: $(($buttons | ForEach-Object {$_.Current.Name}) -join ',')" }
    $mode.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 380
    $run = Find-Control Run
    $rect = $run.Current.BoundingRectangle
    $slot = (Find-Control SendStopSlot)
    $width = $rect.Width
    if ($slot) { $width = [Math]::Min($width, $slot.Current.BoundingRectangle.Width) }
    Write-Output "$modeName button width=$width name=$($run.Current.Name)"
    if ($chat) {
        if ($width -lt 30 -or $width -gt 55) { throw 'Incorrect chat action size' }
    } elseif ($width -lt 95 -or $run.Current.Name -notlike '*提交任务*') {
        throw "Task button is clipped in $modeName"
    }
    $before = (Find-Control History).FindAll([TreeScope]::Children, [PropertyCondition]::new(
        [AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)).Count
    Submit-Turn $question
    $null = Wait-For { (Is-Shown StudyAccept) -or (Is-Shown ResultStatus) } "$modeName submitted" 12
    if (Is-Shown StudyAccept) { Click StudyAccept }
    if ($Cancel) {
        $null = Wait-For { Is-Shown ChatStop } 'cancel action' 10
        Click ChatStop
    }
    $expected = if ($Cancel) { '已取消' } else { '已完成' }
    $null = Wait-For { (Find-Control ResultStatus).Current.Name -eq $expected } "$modeName $expected" 18
    $after = (Find-Control History).FindAll([TreeScope]::Children, [PropertyCondition]::new(
        [AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)).Count
    if ($after -lt 1 -or !$app.Responding) { throw "No history or unresponsive after $modeName" }
    if (!$Cancel -and !(Find-Control Copy).Current.IsEnabled) { throw "Missing result for $modeName" }
    if ($modeName -eq '练习生成') {
        $null = Wait-For { (Is-Shown DeliveryOpen_markdown) -and (Is-Shown DeliveryOpen_docx) -and
            (Is-Shown DeliveryOpen_png_1) } 'background delivery of all three formats' 15
    }
    Write-Output "PASS $modeName $expected history=$before->$after"
}

try {
    $app = Start-TestApp
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name) { $w } } 'login window'
    $null = Wait-For { (Find-Control LoginButton).Current.IsEnabled } 'local backend'
    if ($SubmissionCheck) {
        Sign-In student student
        $root = Wait-For { $w = Get-Root; if ($w -and $w.FindFirst([TreeScope]::Descendants,[PropertyCondition]::new([AutomationElement]::AutomationIdProperty,'Prompt'))) { $w } } 'student main window'
        $null = Wait-For { (Find-Control Account).Current.Name -like '*student*' } 'student session'
        Click StudyArchiveButton
        $null = Wait-For { (Find-Control ArchiveTab_skill).Current.IsEnabled } 'archive ready'
        Click ArchiveTab_skill
        $null = Wait-For { (Find-Control SkillBody).Current.Name -like '*批改 Rubric*' } 'methodology body'
        Click SidebarToggle
        Start-Sleep -Milliseconds 420
        Click SidebarToggle
        Start-Sleep -Milliseconds 420
        Click ArchiveTab_profile
        Click ArchiveTab_skill
        $null = Wait-For { Is-Shown SkillBody } 'reopen methodology'
        Click StudyArchiveClose
        $null = Wait-For { Is-Shown CoachHomeClose } 'return from archive to today plan'
        Click CoachHomeClose
        $null = Wait-For { Is-Shown Prompt } 'enter coach from today plan'
        Write-Output 'PASS archive, methodology, sidebar, reopen'
        Test-Submission '练习生成' $false 'Generate a quiz on fractions'
        Test-Submission '作业点评' $false 'Review this answer 2+2=4'
        Test-Submission '学习教练' $true 'Explain fractions'
        Test-Submission '学习教练' $true 'Give another example'
        Test-Submission '学习教练' $true 'SLOWTASK test cancellation' -Cancel
        Test-Submission '练习生成' $false 'Generate a second quiz'
        Logout
        $null = Wait-For { Find-Control Password } 'switch account'
        Sign-In teacher teacher
        $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name -and !(Find-Control Password)) { $w } } 'teacher main window'
        $null = Wait-For { (Find-Control Account).Current.Name -like '*teacher*' } 'teacher session'
        Test-Submission '备课讨论' $true 'Discuss lesson ideas'
        Test-Submission '备课设计' $false 'Design a lesson'
        Test-Submission '练习生成' $false 'Generate a teacher quiz'
        Test-Submission '作业点评' $false 'Review the answer 2+2=4'
        $null = $app.CloseMainWindow()
        if (!$app.WaitForExit(10000)) { throw 'Test instance did not exit cleanly' }
        'Submission UI smoke passed.'
        return
    }
    Sign-In teacher teacher
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name -and !(Find-Control Password)) { $w } } 'main window'
    $null = Wait-For { (Find-Control Account).Current.Name -like '*teacher*' } 'teacher session'

    # 1. Normal suggestion, ghost state.
    Submit-Turn 'How do I introduce linear functions with a real-life scenario?'
    $null = Wait-For { Is-Shown SuggestionGhost } 'ghost text after the first answer'
    $ghostText = (Find-Control SuggestionGhost).Current.Name
    if (!$ghostText) { throw 'Ghost text has no accessible name.' }
    if ((Prompt-Value) -ne '') { throw 'Composer is not empty while the ghost text shows.' }
    if (!(Is-Shown SuggestionKeycap)) { throw 'Tab keycap is not visible.' }
    Assert-NoMarker
    Save-Evidence '01-suggestion-ghost.png'

    # 2. Typing hides it, clearing brings it back (never written into the real text).
    Set-Prompt 'x'
    $null = Wait-For { !(Is-Shown SuggestionGhost) } 'ghost hidden while typing'
    if ((Prompt-Value) -ne 'x') { throw 'Ghost text leaked into the composer.' }
    Set-Prompt ''
    $null = Wait-For { Is-Shown SuggestionGhost } 'ghost restored when empty'

    # 3. Tab fills the suggestion without sending.
    (Find-Control Prompt).SetFocus()
    Send-Keys '{TAB}'
    $null = Wait-For { (Prompt-Value) -eq $ghostText } 'tab filled the suggestion'
    Start-Sleep -Milliseconds 900
    if ((Is-Shown ChatStop) -or (Is-Shown Stop)) { throw 'Accepting a suggestion started a job.' }
    Save-Evidence '02-suggestion-tab-filled.png'
    Set-Prompt ''
    $null = Wait-For { !(Is-Shown SuggestionGhost) } 'accepted suggestion does not come back'

    # 4. Esc dismisses for this turn.
    Submit-Turn 'Give me one short classroom activity for the same topic.'
    $null = Wait-For { Is-Shown SuggestionGhost } 'ghost after the second answer'
    (Find-Control Prompt).SetFocus()
    Send-Keys '{ESC}'
    $null = Wait-For { !(Is-Shown SuggestionGhost) } 'esc hides the ghost'
    Set-Prompt ''
    Start-Sleep -Milliseconds 700
    if (Is-Shown SuggestionGhost) { throw 'Dismissed suggestion came back.' }

    # 5. Mouse click on the keycap fills it too.
    Submit-Turn 'Summarize the key teaching points of this lesson.'
    $null = Wait-For { Is-Shown SuggestionGhost } 'ghost after the third answer'
    $clickText = (Find-Control SuggestionGhost).Current.Name
    Click-Mouse SuggestionKeycap
    $null = Wait-For { (Prompt-Value) -eq $clickText } 'keycap click filled the suggestion'
    Set-Prompt ''

    # 6. Cancelled job must not leave a stale suggestion.
    Submit-Turn 'SLOWTASK design a worksheet for this lesson.'
    $null = Wait-For { (Is-Shown ChatStop) -or (Is-Shown Stop) } 'slow job running'
    if (Is-Shown ChatStop) { Click ChatStop } else { Click Stop }
    Wait-Idle
    Start-Sleep -Milliseconds 1500
    if (Is-Shown SuggestionGhost) { throw 'A cancelled job left a suggestion.' }

    # 7. Single-task mode (teacher lesson design) also gets a standalone suggestion.
    $modes = @($root.FindAll([TreeScope]::Descendants,
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::RadioButton)) |
        Where-Object { $_.Current.BoundingRectangle.Width -gt 0 })
    if ($modes.Count -lt 4) { throw "Unexpected teacher mode count: $($modes.Count)" }
    $modes[1].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 400
    Submit-Turn 'Design a 45 minute lesson about linear functions.'
    Wait-Idle
    Set-Prompt ''
    $null = Wait-For { Is-Shown SuggestionGhost } 'single-task suggestion'
    $lessonText = (Find-Control SuggestionGhost).Current.Name
    if ($lessonText -eq $ghostText) { throw 'Single-task suggestion repeated the conversation one.' }
    Assert-NoMarker
    Save-Evidence '03-teacher-suggestion.png'

    # 8. Switching accounts clears every suggestion of the previous account.
    Logout
    $null = Wait-For { Find-Control Password } 'account dialog'
    Sign-In student student
    $root = Wait-For { $w = Get-Root; if ($w -and $w.Current.Name -and !(Find-Control Password)) { $w } } 'student window'
    $null = Wait-For { (Find-Control Account).Current.Name -like '*student*' } 'student session'
    Start-Sleep -Milliseconds 600
    if (Is-Shown SuggestionGhost) { throw 'A suggestion survived the account switch.' }
    Submit-Turn 'Explain the difference between simple and compound interest.'
    $null = Wait-For { (Is-Shown StudyAccept) -or (Is-Shown SuggestionGhost) } 'coach send permission or answer'
    if (Is-Shown StudyAccept) {
        Click StudyAccept
        $null = Wait-For { Is-Shown SuggestionGhost } 'student suggestion'
    }
    $studentText = (Find-Control SuggestionGhost).Current.Name
    if ($studentText -eq $ghostText -or $studentText -eq $lessonText) { throw 'Student suggestion repeated a teacher one.' }
    Assert-NoMarker
    Save-Evidence '04-student-suggestion.png'

    # 9. Settings page and the toggle (settings opens from the account button's menu).
    Click Account
    $null = Wait-For { Find-MenuItem AccountMenuSettings } 'account menu'
    Click-Menu AccountMenuSettings
    $null = Wait-For { Find-Control SettingsNav } 'settings window'
    $settingsWindow = Wait-For { Get-SettingsWindow } 'settings window element' 15
    $windowInfo = @((Get-AppWindows) | ForEach-Object { "$($_.Current.Name)#$($_.Current.NativeWindowHandle)" }) -join ' | '
    Write-Host "app windows: $windowInfo"
    Write-Host "main handle: $($root.Current.NativeWindowHandle); settings handle: $($settingsWindow.Current.NativeWindowHandle)"
    $items = @((Find-Control SettingsNav).FindAll([TreeScope]::Children,
        [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem)))
    if ($items.Count -lt 3) { throw "Unexpected settings nav count: $($items.Count)" }
    $items[1].GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    $null = Wait-For { (Is-Shown SuggestionPageTitle) -and (Is-Shown SuggestionToggle) } 'suggestion settings page'
    $toggle = (Find-Control SuggestionToggle).GetCurrentPattern([TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne [ToggleState]::On) { throw 'Suggestion setting is not on by default.' }
    Save-Evidence '05-settings-toggle.png' $settingsWindow
    $toggle.Toggle()
    $null = Wait-For { $toggle.Current.ToggleState -eq [ToggleState]::Off } 'toggle off'
    $settingsFile = Join-Path $data.FullName 'FinEduApp\suggestion-settings.json'
    if (!(Test-Path $settingsFile)) { throw 'Suggestion setting was not persisted.' }
    if ((Get-Content -LiteralPath $settingsFile -Raw) -notmatch 'false') { throw 'Suggestion setting was not saved as disabled.' }
    try { $settingsWindow.GetCurrentPattern([WindowPattern]::Pattern).Close() } catch [ElementNotAvailableException] { }
    if (!(Wait-Until { !(Test-SettingsShown) } 8)) {
        Ensure-Native
        $handle = [IntPtr]$settingsWindow.Current.NativeWindowHandle
        if ($handle -eq [IntPtr]$root.Current.NativeWindowHandle) { throw 'Settings window handle equals the main window handle.' }
        [FinEduMouse]::SetForegroundWindow($handle) | Out-Null
        Start-Sleep -Milliseconds 400
        [System.Windows.Forms.SendKeys]::SendWait('%{F4}')
        if (!(Wait-Until { !(Test-SettingsShown) } 8)) {
            $names = ((Get-AppWindows | ForEach-Object { $_.Current.Name }) -join ' | ')
            throw "Timeout: settings closed (windows: $names)"
        }
    }
    $null = Wait-For { Find-Control Prompt } 'main window after settings'
    if (Is-Shown SuggestionGhost) { throw 'Suggestion still visible after disabling the setting.' }
    Submit-Turn 'Give me one more practice question.'
    $null = Wait-For { (Is-Shown StudyAccept) -or (Is-Shown ChatStop) } 'student turn started'
    if (Is-Shown StudyAccept) { Click StudyAccept }
    Wait-Idle
    Start-Sleep -Milliseconds 1500
    if (Is-Shown SuggestionGhost) { throw 'Suggestion appeared while the setting is off.' }
    Save-Evidence '06-disabled.png'

    $null = $app.CloseMainWindow()
    if (!$app.WaitForExit(10000)) { throw 'App did not exit cleanly.' }
    if (Get-CimInstance Win32_Process -Filter "ParentProcessId=$($app.Id) AND Name='python.exe'") {
        throw 'Backend still running.'
    }
    'Smart suggestion UI smoke passed.'
} finally {
    if ($app -and !$app.HasExited) { $null = $app.CloseMainWindow(); Start-Sleep -Milliseconds 800 }
    if ($app -and !$app.HasExited) { $app.Kill() }
}
