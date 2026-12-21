using namespace System.Windows.Automation
<#
    Studio UI smoke test (real WPF app + real Python backend + mocked model transport only).

    It starts the already-built desktop executable against an isolated LOCALAPPDATA sandbox,
    logs in with the built-in demo identities, and drives the visible controls with UI Automation.
    No network, no real API key, no real user data, no paid model calls.

    Covered:
      * student: main-window coach entry -> permission -> same-session coach/practice/review,
        suggestion fill, archive draft confirmation (second round), delivery files, sidebar locate;
      * teacher: main-window lesson entry, four independent action entries in Studio, targeted
        follow-up, independent new topic, no student-only suggestion/notebook/excerpt affordances;
      * every visible text/value is checked for leaked hidden protocol or reasoning text, including
        snapshots taken while a streamed answer is still being generated.

    Usage (after building desktop/FinEduApp.csproj):
      powershell -NoProfile -ExecutionPolicy Bypass -File tests/ui_studio.ps1 -Configuration Release
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$ExePath = '',
    [string]$EvidenceDir = '',
    [switch]$OfflineCheck
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (!$ExePath) { $ExePath = Join-Path $repo "desktop\bin\$Configuration\net8.0-windows\FinEduApp.exe" }
$ExePath = (Resolve-Path $ExePath).Path
if (!$EvidenceDir) { $EvidenceDir = Join-Path $repo 'desktop\obj\studio-ui\evidence' }
$null = New-Item -ItemType Directory -Force -Path $EvidenceDir
$EvidenceDir = (Resolve-Path $EvidenceDir).Path
$script:steps = [System.Collections.Generic.List[string]]::new()
$script:app = $null
$script:main = $null
$script:studio = $null
$script:runState = $null

function Write-Step([string]$message) {
    $script:steps.Add($message)
    Write-Output ("[PASS] " + $message)
}

function Assert-True([bool]$condition, [string]$message) {
    if (!$condition) { throw ("Assertion failed: " + $message) }
}

function Wait-For([scriptblock]$check, [string]$message, [int]$seconds = 30) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        if ($script:app -and $script:app.HasExited) { throw ("App exited unexpectedly while waiting for: " + $message) }
        try {
            $result = & $check
            if ($result) { return $result }
        } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 160
    } while ([DateTime]::UtcNow -lt $deadline)
    throw ("Timeout waiting for: " + $message)
}

function Get-Windows {
    # UIA can raise a transient "Unrecognized error" while WPF rebuilds parts of the tree; retry next poll.
    try {
        $filter = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $script:app.Id)
        $found = [AutomationElement]::RootElement.FindAll([TreeScope]::Descendants, $filter)
    } catch { return @() }
    return @($found | Where-Object {
        try { $_.Current.ControlType -eq [ControlType]::Window -and $_.Current.Name } catch { $false }
    })
}

function Get-Window([scriptblock]$predicate) {
    foreach ($window in @(Get-Windows)) {
        try { if (& $predicate $window) { return $window } } catch { }
    }
    return $null
}

function Find-In($window, [string]$id) {
    if (!$window) { return $null }
    $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $id)
    try { return $window.FindFirst([TreeScope]::Descendants, $condition) } catch { return $null }
}

function Find-Prefix($window, [string]$prefix, [int]$limit = 100) {
    if (!$window) { return @() }
    try {
        $all = $window.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)
        $list = [System.Collections.Generic.List[object]]::new()
        foreach ($item in $all) {
            try {
                if ($item.Current.AutomationId -like ($prefix + '*')) {
                    $list.Add($item)
                    if ($list.Count -ge $limit) { break }
                }
            } catch { }
        }
        return @($list)
    } catch { return @() }
}

function Is-ShownIn($window, [string]$id) {
    $control = Find-In $window $id
    if (!$control) { return $false }
    try {
        $rect = $control.Current.BoundingRectangle
        return ($rect.Width -gt 0 -and $rect.Height -gt 0 -and !$control.Current.IsOffscreen)
    } catch { return $false }
}

function Get-Value($control) {
    try { return $control.GetCurrentPattern([ValuePattern]::Pattern).Current.Value } catch { return '' }
}

# Selects a visible phrase inside a rendered answer document via UIA TextPattern. Studio answer
# views are Selectable so even a single plain paragraph is a selectable FlowDocument.
function Select-StudioText([string]$needle, [int]$seconds = 12) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        try {
            $condition = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Document)
            foreach ($doc in @($script:studio.FindAll([TreeScope]::Descendants, $condition))) {
                try {
                    $tp = $doc.GetCurrentPattern([TextPattern]::Pattern)
                    if (!$tp) { continue }
                    $range = $tp.DocumentRange.FindText($needle, $false, $false)
                    if ($null -ne $range) {
                        $range.Select()
                        Start-Sleep -Milliseconds 350
                        return $true
                    }
                } catch { }
            }
        } catch { }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    throw ("Could not select Studio answer text via UIA TextPattern: " + $needle)
}

function Get-TextDump([string]$onlyId = '') {
    $builder = [System.Text.StringBuilder]::new()
    foreach ($window in @(Get-Windows)) {
        try { $all = $window.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition) } catch { continue }
        foreach ($item in $all) {
            try {
                if ($onlyId -and $item.Current.AutomationId -ne $onlyId) { continue }
                $type = $item.Current.ControlType
                if ($type -eq [ControlType]::Text -or $type -eq [ControlType]::Edit -or
                    $type -eq [ControlType]::Document -or $item.Current.AutomationId -like 'StudioAnswer_*') {
                    $name = $item.Current.Name
                    if ($name) { [void]$builder.AppendLine($name) }
                    try {
                        $vp = $item.GetCurrentPattern([ValuePattern]::Pattern)
                        if ($vp) { [void]$builder.AppendLine($vp.Current.Value) }
                    } catch { }
                    if ($type -eq [ControlType]::Document) {
                        try {
                            $tp = $item.GetCurrentPattern([TextPattern]::Pattern)
                            if ($tp) { [void]$builder.AppendLine($tp.DocumentRange.GetText(-1)) }
                        } catch { }
                    }
                }
            } catch { }
        }
    }
    return $builder.ToString()
}

$script:forbiddenUi = @('FINEDU_', 'THINK-SECRET', '隐藏思考内容', 'STUDIO_META', 'STUDIO_SUGGESTION',
    'STUDIO_STUDY', '记忆秘密', 'reasoning_content', 'FINEDU_STUDY', 'FINEDU_GRADE', 'FINEDU_MEMORY')

function Assert-NoLeak([string]$label) {
    $dump = Get-TextDump
    foreach ($needle in $script:forbiddenUi) {
        if ($dump.Contains($needle)) {
            throw ("Hidden protocol/reasoning leaked into visible UI during " + $label + ": " + $needle)
        }
    }
}

function Save-Shot([string]$name, $target = $null) {
    if (!('FinEduStudioUiShot' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class FinEduStudioUiShot {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window, out System.Drawing.Rectangle rect);
    }
'@ -ReferencedAssemblies System.Drawing
    }
    $window = if ($target) { $target.Current.NativeWindowHandle } else { $script:studio.Current.NativeWindowHandle }
    $bounds = [Drawing.Rectangle]::Empty
    if (![FinEduStudioUiShot]::GetClientRect($window, [ref]$bounds)) { throw 'Cannot read window bounds for screenshot.' }
    $image = [Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
    $graphics = [Drawing.Graphics]::FromImage($image)
    $dc = $graphics.GetHdc()
    try { if (![FinEduStudioUiShot]::PrintWindow($window, $dc, 2)) { throw 'PrintWindow failed.' } }
    finally { $graphics.ReleaseHdc($dc); $graphics.Dispose() }
    $path = Join-Path $EvidenceDir $name
    try { $image.Save($path, [Drawing.Imaging.ImageFormat]::Png) } finally { $image.Dispose() }
    return $path
}

function Start-TestApp([string]$label, [string]$ReuseBase = '', [switch]$OfflineOnly) {
    # A reused base simulates the same installation restarting without network: the DPAPI offline
    # grant and the independent local Studio/notebook databases created online must remain readable.
    if ($ReuseBase) { $base = $ReuseBase }
    else { $base = Join-Path $repo ("desktop\obj\studio-ui\runs\ui-$label-" + [guid]::NewGuid().ToString('N')) }
    $data = Join-Path $base 'data'
    $sandbox = Join-Path $base 'sandbox'
    if (!$ReuseBase) {
        $null = New-Item -ItemType Directory -Path $data, "$sandbox\backend", "$sandbox\.venv\Scripts" -Force
        Copy-Item (Split-Path $ExePath) "$sandbox\bin" -Recurse
        Copy-Item (Join-Path $repo '.venv\Scripts\python.exe') "$sandbox\.venv\Scripts"
        Copy-Item (Join-Path $repo '.venv\pyvenv.cfg') "$sandbox\.venv"
        Copy-Item (Join-Path $repo 'backend\__init__.py') "$sandbox\backend"
        Copy-Item (Join-Path $repo 'tests\studio_mock.py') "$sandbox\backend\__main__.py"
    }
    $log = Join-Path $base 'model-requests.jsonl'
    # The mock wrapper runs in the sandbox directory but imports the real backend from FINEDU_TEST_ROOT.
    $windowsPowerShellCompat = (Get-Command powershell.exe -ErrorAction SilentlyContinue)
    $script:runState = [pscustomobject]@{ Label = $label; Base = $base; Data = $data; Sandbox = $sandbox; Log = $log }
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $sandbox 'bin\FinEduApp.exe'))
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $sandbox
    $info.EnvironmentVariables['LOCALAPPDATA'] = $data
    $info.EnvironmentVariables['__COMPAT_LAYER'] = 'DPIUNAWARE'
    $info.EnvironmentVariables.Remove('FINEDU_DEEPSEEK_KEY')
    $info.EnvironmentVariables['FINEDU_DEEPSEEK_KEY'] = 'sk-unit-test-only'
    $info.EnvironmentVariables['FINEDU_TEST_ROOT'] = $repo
    $info.EnvironmentVariables['FINEDU_TEST_LOG'] = $log
    $info.EnvironmentVariables['FINEDU_TEST_SECOND_ROUND'] = '1'
    if ($OfflineOnly) { $info.EnvironmentVariables['FINEDU_OFFLINE_ONLY'] = '1' }
    else { $info.EnvironmentVariables.Remove('FINEDU_OFFLINE_ONLY') }
    $info.EnvironmentVariables['TEMP'] = $sandbox
    $info.EnvironmentVariables['TMP'] = $sandbox
    $script:app = [Diagnostics.Process]::Start($info)
    Write-Output ("Started " + $label + " app pid=" + $script:app.Id + " log=" + $log)
}

function Stop-TestApp {
    if (!$script:app) { return }
    try {
        if (!$script:app.HasExited) {
            $null = $script:app.CloseMainWindow()
            Start-Sleep -Milliseconds 900
        }
        if (!$script:app.HasExited) { $script:app.Kill() }
        $script:app.WaitForExit(5000) | Out-Null
    } catch { }
    try {
        Get-CimInstance Win32_Process -Filter "ParentProcessId=$($script:app.Id)" -ErrorAction SilentlyContinue |
            ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    } catch { }
    $script:app = $null
    $script:main = $null
    $script:studio = $null
}

function Login-Demo([string]$account) {
    $login = Wait-For {
        Get-Window { param($w) $w.Current.Name -eq 'FinEdu 账户登录' -and (Find-In $w 'LoginButton') }
    } 'login window' 30
    $null = Wait-For {
        $button = Find-In $login 'LoginButton'
        if ($button -and $button.Current.IsEnabled) { $button } else { $null }
    } 'local backend ready for login' 30
    (Find-In $login 'AccountBox').GetCurrentPattern([ValuePattern]::Pattern).SetValue($account)
    (Find-In $login 'Password').GetCurrentPattern([ValuePattern]::Pattern).SetValue($account)
    Start-Sleep -Milliseconds 250
    (Find-In $login 'LoginButton').GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $script:main = Wait-For {
        Get-Window { param($w) $w.Current.Name -like 'FinEdu v*' -and (Find-In $w 'Prompt') }
    } "main window after $account login" 30
    $null = Wait-For {
        $acct = Find-In $script:main 'Account'
        if ($acct -and $acct.Current.Name -like ("*" + $account + "*")) { $acct } else { $null }
    } ("account label " + $account) 20
    Start-Sleep -Milliseconds 500
    Write-Step ("logged in as demo " + $account)
}

function Get-MainModes {
    $condition = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::RadioButton)
    return @($script:main.FindAll([TreeScope]::Descendants, $condition) | Where-Object {
        try { $_.Current.BoundingRectangle.Width -gt 0 -and $_.Current.Name } catch { $false }
    } | ForEach-Object { $_.Current.Name })
}

function Select-MainMode([string]$name) {
    $radio = Wait-For {
        $condition = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::RadioButton)
        @($script:main.FindAll([TreeScope]::Descendants, $condition) | Where-Object {
            try { $_.Current.Name -eq $name -and $_.Current.BoundingRectangle.Width -gt 0 } catch { $false }
        }) | Select-Object -First 1
    } ("main mode " + $name) 15
    $radio.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 450
}

function Wait-StudioWindow {
    $script:studio = Wait-For {
        Get-Window { param($w) $w.Current.Name -like '*AI 学习空间*' -and (Find-In $w 'StudioStatus') }
    } 'Studio window' 30
    $null = Wait-For { Find-In $script:studio 'StudioStatus' } 'Studio status text' 15
}

function Save-MainShot([string]$name) { return Save-Shot $name $script:main }
function Save-StudioShot([string]$name) { return Save-Shot $name $script:studio }

# Polls the Studio status while a job is in flight and checks visible text for hidden markers on every poll.
function Wait-StudioDone([string]$action, [int]$seconds = 40) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        if ($script:app.HasExited) { throw 'App exited while waiting for Studio answer.' }
        $status = Find-In $script:studio 'StudioStatus'
        $text = ''
        if ($status) { try { $text = $status.Current.Name } catch { } }
        Assert-NoLeak ("streaming/preview " + $action)
        # 学生 practice 与教师 exercise 都会生成本地练习交付包；其余动作以普通保存状态收尾。
        if ($action -in @('practice', 'exercise')) {
            if ($text -like '*练习题交付已生成*') { return $text }
            if ($text -like '*交付*失败*' -or $text -like '*回答生成失败*' -or $text -like '*保存失败*') {
                throw ("Exercise delivery failed: " + $text)
            }
        } else {
            if ($text -like '*回答已生成并保存*') { return $text }
            if ($text -like '*失败*' -or $text -like '*超时*') { throw ("Studio job failed: " + $text) }
        }
        Start-Sleep -Milliseconds 180
    } while ([DateTime]::UtcNow -lt $deadline)
    throw ("Timeout waiting for Studio completion (" + $action + "); dump:`n" + (Get-TextDump))
}

function Select-StudioAction([string]$action) {
    $radio = Wait-For { Find-In $script:studio ("StudioAction_" + $action) } ("Studio action " + $action) 15
    $pattern = $radio.GetCurrentPattern([SelectionItemPattern]::Pattern)
    if (!$pattern.Current.IsSelected) { $pattern.Select() }
    Start-Sleep -Milliseconds 450
    $selected = (Find-In $script:studio ("StudioAction_" + $action)).GetCurrentPattern([SelectionItemPattern]::Pattern)
    Assert-True ([bool]$selected.Current.IsSelected) ("action selected: " + $action)
}

function Set-StudioPrompt([string]$text) {
    $box = Wait-For { Find-In $script:studio 'StudioPrompt' } 'Studio prompt box' 10
    $box.GetCurrentPattern([ValuePattern]::Pattern).SetValue($text)
    Start-Sleep -Milliseconds 300
}

function Send-Studio([string]$text) {
    Set-StudioPrompt $text
    $button = Wait-For {
        $b = Find-In $script:studio 'StudioSend'
        if ($b -and $b.Current.IsEnabled) { $b } else { $null }
    } 'Studio send button enabled' 15
    $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 250
}

function Assert-Contains([string]$needle, [string]$label) {
    $dump = Get-TextDump
    if (!$dump.Contains($needle)) {
        throw ("Missing visible text during " + $label + ": " + $needle + "`n--- visible dump ---`n" + $dump)
    }
}

function Run-StudentFlow {
    Start-TestApp 'student'
    Login-Demo 'student'
    $modes = @(Get-MainModes)
    Assert-True (($modes -join '|') -eq '学习教练|练习生成|作业点评') ("student modes mismatch: " + ($modes -join '|'))
    Write-Step 'student main window only shows the three student actions'

    Select-MainMode '学习教练'
    (Find-In $script:main 'Prompt').GetCurrentPattern([ValuePattern]::Pattern).SetValue('请帮我梳理一次函数的学习思路')
    Start-Sleep -Milliseconds 300
    $run = Wait-For { $b = Find-In $script:main 'Run'; if ($b -and $b.Current.IsEnabled) { $b } } 'main Run enabled' 15
    $run.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $accept = Wait-For { $b = Find-In $script:main 'StudyAccept'; if ($b -and $b.Current.IsEnabled) { $b } } 'coach permission prompt' 20
    Assert-NoLeak 'coach permission prompt'
    $null = Save-MainShot 'student-01-coach-permission.png'
    Write-Step 'main-window coach send asks for explicit permission before opening Studio'
    $accept.GetCurrentPattern([InvokePattern]::Pattern).Invoke()

    Wait-StudioWindow
    $status = Wait-StudioDone 'coach'
    Assert-Contains '【模拟回答】先把目标说清楚' 'coach answer'
    Assert-Contains '给我出两道由易到难的练习题' 'coach suggestion'
    Assert-True ((Find-In $script:studio 'StudioHeaderMeta').Current.Name -like '*共 1 个动作*') 'coach header count after first turn'
    Assert-NoLeak 'coach final answer'
    $null = Save-StudioShot 'student-02-coach-answer.png'
    Write-Step 'student coach answer, suggestion and auto title appear in Studio; no hidden content'

    $approve = Wait-For { $b = Find-In $script:studio 'StudioDraftApprove'; if ($b -and $b.Current.IsEnabled) { $b } } 'archive draft panel' 20
    Assert-Contains '学习者画像' 'archive draft preview'
    Assert-Contains '函数基础扎实' 'archive draft preview content'
    Assert-NoLeak 'archive draft panel'
    $null = Save-StudioShot 'student-03-archive-draft.png'
    $approve.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-For {
        $s = Find-In $script:studio 'StudioStatus'
        if ($s -and $s.Current.Name -like '*已确认写入学习档案*') { $s } else { $null }
    } 'archive draft confirmation' 20
    Assert-True (!(Is-ShownIn $script:studio 'StudioDraftApprove')) 'draft panel hidden after approval'
    Write-Step 'second-round profile/plan drafts require confirmation, then save'

    $suggestion = Wait-For {
        @(Find-Prefix $script:studio 'StudioUseSuggestion_') | Where-Object { $_.Current.IsEnabled } | Select-Object -First 1
    } 'suggestion button' 10
    $suggestion.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $expectedSuggestion = '给我出两道由易到难的练习题，先不要告诉我答案'
    $null = Wait-For {
        $box = Find-In $script:studio 'StudioPrompt'
        if ($box -and (Get-Value $box) -eq $expectedSuggestion) { $box } else { $null }
    } 'suggestion filled into prompt box' 10
    Assert-True (!(Is-ShownIn $script:studio 'StudioFollowUpChip')) 'no follow-up chip after coach turn'
    $null = Save-StudioShot 'student-04-suggestion-filled.png'
    Write-Step 'suggestion chip fills the input box without sending automatically'

    # Select a phrase from the coach answer and carry it as a pure-text quote into the practice turn.
    $null = Select-StudioText '先把目标说清楚'
    $studentQuote = Wait-For {
        @(Find-Prefix $script:studio 'StudioQuote_') | Where-Object { $_.Current.IsEnabled } | Select-Object -First 1
    } 'student quote button enabled' 10
    $studentQuote.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-For {
        $chip = Find-In $script:studio 'StudioQuoteChip'
        if ($chip -and $chip.Current.Name -like '*先把目标说清楚*') { $chip } else { $null }
    } 'student quote chip visible' 10
    Assert-NoLeak 'student quote chip'
    Write-Step 'student selects visible answer text and forms a pure-text quote card'

    Select-StudioAction 'practice'
    Send-Studio '请再出两道一次函数练习，难度由易到难'
    $null = Wait-StudioDone 'practice' 50
    Assert-Contains '第一题：求 y=2x+1 的截距' 'practice answer'
    Assert-Contains '第二题：比较两条直线的斜率' 'practice answer'
    Assert-Contains '引用原文' 'student practice history quote'
    Assert-True (!(Is-ShownIn $script:studio 'StudioQuoteChip')) 'student quote cleared after send'
    Assert-NoLeak 'practice final answer'
    $studentLog = @(Get-Content $script:runState.Log -Encoding UTF8 | Where-Object { $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json })
    $practiceRequest = @($studentLog | Where-Object { $_.role -eq 'student' -and $_.action -eq 'practice' }) | Select-Object -Last 1
    Assert-True (($practiceRequest.user -join "`n") -like '*【引用文本*先把目标说清楚*') 'student practice request carries the explicit quote'
    $deliveries = @(Get-ChildItem -Path $script:runState.Data -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.md', '.docx', '.png' })
    Assert-True (@($deliveries | Where-Object Extension -eq '.md').Count -ge 1) 'practice delivery markdown exists'
    Assert-True (@($deliveries | Where-Object Extension -eq '.docx').Count -ge 1) 'practice delivery docx exists'
    Assert-True (@($deliveries | Where-Object Extension -eq '.png').Count -ge 1) 'practice delivery png exists'
    $null = Save-StudioShot 'student-05-practice-delivery.png'
    Write-Step 'practice turn in the same session returns answer and local Markdown/Word/PNG delivery files'

    Select-StudioAction 'review'
    Send-Studio '请点评我对一次函数作业的作答，并记录成绩'
    $null = Wait-StudioDone 'review'
    Assert-Contains '本次成绩：88 / 100' 'review grade prefix'
    Assert-Contains '你的第二步漏乘了常数项' 'review answer'
    Assert-NoLeak 'review final answer'
    $null = Save-StudioShot 'student-06-review-grade.png'
    Write-Step 'review turn in the same session shows grade prefix and records via existing archive flow'

    $null = Wait-For {
        $count = Find-In $script:studio 'StudioSessionCount'
        if ($count -and $count.Current.Name -like '*共 1 个*') { $count } else { $null }
    } 'one session after three actions' 10
    $meta = (Find-In $script:studio 'StudioHeaderMeta').Current.Name
    Assert-True ($meta -like '*共 3 个动作*') ("three actions in one session header: " + $meta)
    $expand = Wait-For { Find-In $script:studio 'StudioSessionExpand_0' } 'session expand control' 10
    $expand.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $turn = Wait-For {
        @(Find-Prefix $script:studio 'StudioSessionTurn_0_') | Select-Object -First 1
    } 'sidebar turn locators' 15
    $turn.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-For {
        $s = Find-In $script:studio 'StudioStatus'
        if ($s -and $s.Current.Name -like '*已定位到所选记录*') { $s } else { $null }
    } 'sidebar locate notice' 15
    Assert-Contains '1. 学习教练 · 已生成' 'located sidebar card'
    $null = Save-StudioShot 'student-07-sidebar-locate.png'
    Write-Step 'three student actions share one session and sidebar locator jumps to a chosen turn'

    # Local export chooser (actual file writing is covered by StudioChecks + Python export tests).
    # Both roles may optionally attach independent results; the option must start unchecked.
    $exportButton = Wait-For {
        $b = Find-In $script:studio 'StudioExport'
        if ($b -and $b.Current.IsEnabled) { $b } else { $null }
    } 'student export button enabled' 10
    $exportButton.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $exportDialog = Wait-For {
        Get-Window { param($w) $w.Current.Name -eq '导出学习对话' -and (Find-In $w 'StudioExportIncludeResults') }
    } 'student export dialog' 15
    $exportInclude = Find-In $exportDialog 'StudioExportIncludeResults'
    Assert-True ($exportInclude -and $exportInclude.Current.IsEnabled) 'student export dialog exposes enabled optional results checkbox'
    Assert-True ($exportInclude.Current.Name -like '*练习生成、作业点评*默认不附带*') ("student export optional results label: " + $exportInclude.Current.Name)
    $exportToggle = $exportInclude.GetCurrentPattern([TogglePattern]::Pattern)
    Assert-True ($exportToggle.Current.ToggleState -eq [ToggleState]::Off) 'student export optional results unchecked by default'
    $exportToggle.Toggle()
    $null = Wait-For {
        $c = Find-In $exportDialog 'StudioExportIncludeResults'
        if ($c -and $c.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq [ToggleState]::On) { $c } else { $null }
    } 'student export optional results toggled on' 5
    $exportToggle.Toggle()
    $null = Wait-For {
        $c = Find-In $exportDialog 'StudioExportIncludeResults'
        if ($c -and $c.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -eq [ToggleState]::Off) { $c } else { $null }
    } 'student export optional results toggled off' 5
    $null = Save-Shot 'student-08-export-dialog.png' $exportDialog
    $cancelExport = $exportDialog.FindFirst([TreeScope]::Descendants,
        [PropertyCondition]::new([AutomationElement]::NameProperty, '取消'))
    Assert-True ($cancelExport -and $cancelExport.Current.ControlType -eq [ControlType]::Button) 'student export dialog cancel button'
    $cancelExport.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-For {
        $stillOpen = Get-Window { param($w) $w.Current.Name -eq '导出学习对话' }
        if (!$stillOpen) { $true } else { $null }
    } 'student export dialog cancelled' 10
    Write-Step 'student export dialog offers optional practice/review results (unchecked by default) and cancels cleanly'

    return @{ Flow = 'student'; Steps = @($script:steps); Sandbox = $script:runState.Base }
}

function Run-TeacherFlow {
    Start-TestApp 'teacher'
    Login-Demo 'teacher'
    $modes = @(Get-MainModes)
    Assert-True (($modes -join '|') -eq '备课讨论|备课设计|练习生成|作业点评') ("teacher modes mismatch: " + ($modes -join '|'))
    Write-Step 'teacher main window exposes the four preparation actions'

    Select-MainMode '备课设计'
    (Find-In $script:main 'Prompt').GetCurrentPattern([ValuePattern]::Pattern).SetValue('请围绕一次函数设计一节课')
    Start-Sleep -Milliseconds 300
    $run = Wait-For { $b = Find-In $script:main 'Run'; if ($b -and $b.Current.IsEnabled) { $b } } 'teacher main Run enabled' 15
    $run.GetCurrentPattern([InvokePattern]::Pattern).Invoke()

    Wait-StudioWindow
    $null = Wait-StudioDone 'design'
    Assert-Contains '【模拟回答】教学目标：理解斜率含义' 'teacher design answer'
    Assert-NoLeak 'teacher design answer'
    $designRadio = (Find-In $script:studio 'StudioAction_design').GetCurrentPattern([SelectionItemPattern]::Pattern)
    Assert-True ([bool]$designRadio.Current.IsSelected) 'main lesson entry opens Studio exercise=design selected'
    $null = Save-StudioShot 'teacher-01-design-from-main.png'
    Write-Step 'main-window lesson entry hands the prompt to Studio design action and returns its answer'

    Assert-True (!(Is-ShownIn $script:studio 'StudioOpenNotebook')) 'teacher has no notebook entry'
    $dump = Get-TextDump
    Assert-True (!$dump.Contains('摘录到整理本')) 'teacher has no excerpt action'
    Assert-True ($dump.Contains('引用选中')) 'teacher has pure-text quote action'
    Assert-True (@(Find-Prefix $script:studio 'StudioUseSuggestion_').Count -eq 0) 'teacher has no suggestion controls'
    Assert-True (@(Find-Prefix $script:studio 'StudioSave_').Count -eq 0) 'teacher has no excerpt save buttons'
    Assert-True (@(Find-Prefix $script:studio 'StudioQuote_').Count -gt 0) 'teacher has quote buttons'
    Write-Step 'teacher UI contains pure-text quote but no student-only suggestion, excerpt, notebook or draft controls'

    # Teacher plain-text quote: select a visible phrase from the design result and use it in the
    # targeted follow-up; it must persist in history and in the model request with source labeling.
    $null = Select-StudioText '理解斜率含义'
    $teacherQuote = Wait-For {
        @(Find-Prefix $script:studio 'StudioQuote_') | Where-Object { $_.Current.IsEnabled } | Select-Object -First 1
    } 'teacher quote button enabled' 10
    $teacherQuote.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-For {
        $chip = Find-In $script:studio 'StudioQuoteChip'
        if ($chip -and $chip.Current.Name -like '*理解斜率含义*') { $chip } else { $null }
    } 'teacher quote chip visible' 10
    Assert-Contains '引用：“' 'teacher quote chip label'
    $null = Save-StudioShot 'teacher-01b-quote-chip.png'
    Write-Step 'teacher selects visible result text and forms a pure-text quote card'

    $follow = Wait-For {
        @(Find-Prefix $script:studio 'StudioFollow_') | Where-Object { $_.Current.IsEnabled } | Select-Object -First 1
    } 'targeted follow-up button' 10
    $follow.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-For { Is-ShownIn $script:studio 'StudioFollowUpChip' } 'follow-up chip visible' 10
    Assert-Contains '针对结果追问' 'follow-up chip'
    $null = Save-StudioShot 'teacher-02-followup-target.png'
    Set-StudioPrompt '再补充一个课堂活动'
    $send = Wait-For { $b = Find-In $script:studio 'StudioSend'; if ($b -and $b.Current.IsEnabled) { $b } } 'follow-up send enabled' 15
    $send.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-StudioDone 'follow-up' 40
    Assert-True ((Find-In $script:studio 'StudioHeaderMeta').Current.Name -like '*共 2 个动作*') 'follow-up added as a second turn in same session'
    Assert-Contains '引用原文' 'teacher follow-up history quote'
    Assert-True (!(Is-ShownIn $script:studio 'StudioQuoteChip')) 'teacher quote cleared after send'
    $teacherLog = @(Get-Content $script:runState.Log -Encoding UTF8 | Where-Object { $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json })
    $followRequest = @($teacherLog | Where-Object { $_.role -eq 'teacher' -and $_.action -eq 'design' }) | Select-Object -Last 1
    $followPrompt = $followRequest.user -join "`n"
    Assert-True ($followPrompt -like '*【引用文本*理解斜率含义*') 'teacher follow-up request carries the explicit quote'
    $followHistory = @($followRequest.history | Where-Object role -eq 'assistant' | ForEach-Object { [string]$_.content }) -join "`n"
    Assert-True ($followHistory.Contains('追问目标结果') -and $followHistory.Contains('本轮追问仅以该结果为目标')) 'teacher follow-up request labels the targeted result source'
    $null = Save-StudioShot 'teacher-03-followup-answer.png'
    Write-Step 'targeted follow-up from the design result stays in the same session and context'

    Select-StudioAction 'discussion'
    Send-Studio '请讨论一次函数课堂的导入方式'
    $null = Wait-StudioDone 'discussion'
    Assert-Contains '【模拟回答】这一节可以从生活情境切入' 'teacher discussion answer'
    Select-StudioAction 'exercise'
    Send-Studio '请围绕一次函数设计一道基础题和一道提升题'
    $null = Wait-StudioDone 'exercise'
    Assert-Contains '【模拟回答】基础题：求 y=2x+1 的截距' 'teacher exercise answer'
    Select-StudioAction 'feedback'
    Send-Studio '请点评这份课堂练习反馈'
    $null = Wait-StudioDone 'feedback'
    Assert-Contains '【模拟回答】学生已掌握截距' 'teacher feedback answer'
    Assert-NoLeak 'teacher four actions'
    $meta = (Find-In $script:studio 'StudioHeaderMeta').Current.Name
    Assert-True ($meta -like '*共 5 个动作*') ("teacher five turns in one session: " + $meta)
    Assert-Is-TrueOneSession
    $null = Save-StudioShot 'teacher-04-four-actions.png'
    Write-Step 'teacher discussion, design, exercise and feedback each answer independently in the same Studio session'

    $new = Wait-For {
        $b = Find-In $script:studio 'StudioNewSession'
        if ($b -and $b.Current.IsEnabled) { $b } else { $null }
    } 'new session button' 10
    $new.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    # 空白会话在本地先建立，发送第一条问题后才落库；先确认已进入空白新课题，再发送并核对历史数。
    $null = Wait-For {
        $s = Find-In $script:studio 'StudioStatus'
        if ($s -and $s.Current.Name -like '*已新建空白会话*') { $s } else { $null }
    } 'blank new topic opened' 15
    $blankMeta = (Find-In $script:studio 'StudioHeaderMeta').Current.Name
    Assert-True ($blankMeta -like '*新课题*') ("new topic header: " + $blankMeta)
    Select-StudioAction 'design'
    Send-Studio '新课题：请设计二次函数图像的认识'
    $null = Wait-StudioDone 'second design' 40
    Assert-Contains '【模拟回答】教学目标：理解斜率含义' 'second session design answer'
    $null = Wait-For {
        $count = Find-In $script:studio 'StudioSessionCount'
        if ($count -and $count.Current.Name -like '*共 2 个*') { $count } else { $null }
    } 'second session persisted after first message' 15
    Assert-True ((Find-In $script:studio 'StudioHeaderMeta').Current.Name -like '*共 1 个动作*') 'new topic starts its own action count'
    $null = Save-StudioShot 'teacher-05-independent-new-topic.png'
    Write-Step 'new topic creates an independent Studio session with its own history and action count'

    $logLines = @(Get-Content $script:runState.Log -Encoding UTF8 | Where-Object { $_.Trim() })
    $parsed = @($logLines | ForEach-Object { $_ | ConvertFrom-Json })
    $teacherActions = @($parsed | Where-Object role -eq 'teacher' | ForEach-Object action)
    Assert-True (($teacherActions -contains 'discussion') -and ($teacherActions -contains 'design') -and
        ($teacherActions -contains 'exercise') -and ($teacherActions -contains 'feedback')) 'all four teacher actions reached mocked model'
    Assert-True (@($parsed | Where-Object role -eq 'student').Count -eq 0) 'teacher flow never sent student-persona requests'
    Write-Step 'model request log confirms four distinct teacher actions, no student persona leakage'

    return @{ Flow = 'teacher'; Steps = @($script:steps); Sandbox = $script:runState.Base }
}

function Assert-Is-TrueOneSession {
    $count = Find-In $script:studio 'StudioSessionCount'
    Assert-True ($count -and $count.Current.Name -like '*共 1 个*') 'teacher still has one session before explicitly creating another'
}

function Run-OfflineFlow {
    # Online seed: create a real local offline grant, one Studio session, and one notebook excerpt.
    Start-TestApp 'offline-seed'
    Login-Demo 'student'
    Select-MainMode '学习教练'
    (Find-In $script:main 'Prompt').GetCurrentPattern([ValuePattern]::Pattern).SetValue('离线前留下一道一次函数复习题')
    Start-Sleep -Milliseconds 300
    $run = Wait-For { $b = Find-In $script:main 'Run'; if ($b -and $b.Current.IsEnabled) { $b } } 'offline seed Run enabled' 15
    $run.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $accept = Wait-For { $b = Find-In $script:main 'StudyAccept'; if ($b -and $b.Current.IsEnabled) { $b } } 'offline seed permission prompt' 20
    $accept.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    Wait-StudioWindow
    $null = Wait-StudioDone 'coach' 50
    $approve = Wait-For { $b = Find-In $script:studio 'StudioDraftApprove'; if ($b -and $b.Current.IsEnabled) { $b } } 'offline seed archive draft' 20
    $approve.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-For {
        $s = Find-In $script:studio 'StudioStatus'
        if ($s -and $s.Current.Name -like '*已确认写入学习档案*') { $s } else { $null }
    } 'offline seed draft confirmation' 20

    # Save a real excerpt through the notebook editor so the offline notebook has local content to show.
    $saveExcerpt = Wait-For {
        @(Find-Prefix $script:studio 'StudioSave_') | Where-Object { $_.Current.IsEnabled } | Select-Object -First 1
    } 'save excerpt button' 10
    $saveExcerpt.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $editor = Wait-For {
        Get-Window { param($w) $w.Current.Name -eq '整理条目编辑器' -and (Find-In $w 'EditorSave') }
    } 'notebook excerpt editor' 20
    $editorSave = Wait-For {
        $b = Find-In $editor 'EditorSave'
        if ($b -and $b.Current.IsEnabled) { $b } else { $null }
    } 'notebook editor save enabled' 15
    $editorSave.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $notebook = Wait-For {
        Get-Window { param($w) $w.Current.Name -eq '我的整理本' -and (Find-In $w 'NotebookCount') }
    } 'notebook window after saving online excerpt' 25
    $null = Wait-For {
        $count = Find-In $notebook 'NotebookCount'
        if ($count -and $count.Current.Name -like '*共 1 条*') { $count } else { $null }
    } 'online notebook one entry' 15
    $seedBase = $script:runState.Base
    Stop-TestApp
    Write-Step 'online seed: Studio session and encrypted notebook excerpt are saved locally before going offline'

    # Restart the same installation with the authority unavailable (offline-only mode).
    Start-TestApp 'offline-review' -ReuseBase $seedBase -OfflineOnly
    Login-Demo 'student'
    $null = Wait-For {
        $title = Find-In $script:main 'ApiTitle'
        if ($title -and $title.Current.Name -like '离线 · 剩余*') { $title } else { $null }
    } 'offline lease active in main window' 20
    $null = Wait-For {
        $list = Find-In $script:main 'StudioHistory'
        if ($list -and (Is-ShownIn $script:main 'StudioHistory')) { $list } else { $null }
    } 'offline main-window Studio history list' 20
    $mainDump = Get-TextDump
    Assert-True ($mainDump.Contains('数学 · 一次函数')) 'main-window Studio history shows the saved session offline'
    Assert-NoLeak 'offline main history'
    $null = Save-MainShot 'offline-01-main-history.png'
    Write-Step 'offline restart and local login: main window lists the persisted Studio history without a network authority'

    # Open the persisted session from the original main-window history entry.
    $historyList = Find-In $script:main 'StudioHistory'
    $item = Wait-For {
        @($historyList.FindAll([TreeScope]::Children,
            [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::ListItem))) |
            Select-Object -First 1
    } 'offline history list item' 15
    Assert-True ($null -ne $item) 'offline history list has a selectable item'
    $item.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    Wait-StudioWindow
    $offlineNotice = Wait-For {
        $s = Find-In $script:studio 'StudioStatus'
        if ($s -and $s.Current.Name -like '*离线授权：可查阅本机历史与整理本*') { $s } else { $null }
    } 'offline Studio read-only notice' 20
    $null = Wait-For {
        $dump = Get-TextDump
        if ($dump.Contains('【模拟回答】先把目标说清楚')) { $true } else { $null }
    } 'offline Studio answer history' 20
    Assert-NoLeak 'offline Studio history'
    $sendOffline = Find-In $script:studio 'StudioSend'
    Assert-True ($sendOffline -and !$sendOffline.Current.IsEnabled) 'Studio send stays disabled offline'
    $null = Save-StudioShot 'offline-02-session-history.png'
    Write-Step 'offline Studio: persisted session answer is readable, offline notice is shown, and cloud send stays disabled'

    # Open the encrypted notebook and verify the saved multi-block excerpt is readable offline.
    $notebookButton = Wait-For {
        $b = Find-In $script:studio 'StudioOpenNotebook'
        if ($b -and $b.Current.IsEnabled) { $b } else { $null }
    } 'notebook button offline' 10
    $notebookButton.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $notebook = Wait-For {
        Get-Window { param($w) $w.Current.Name -eq '我的整理本' -and (Find-In $w 'NotebookCount') }
    } 'notebook window offline' 25
    $null = Wait-For {
        $count = Find-In $notebook 'NotebookCount'
        if ($count -and $count.Current.Name -like '*共 1 条*') { $count } else { $null }
    } 'offline notebook one entry' 20
    $null = Wait-For {
        $text = Get-TextDump
        if ($text.Contains('【模拟回答】先把目标说清楚')) { $true } else { $null }
    } 'offline notebook card content' 20
    Assert-NoLeak 'offline notebook'
    $null = Save-Shot 'offline-03-notebook-entry.png' $notebook
    Write-Step 'offline notebook: the independently encrypted entry and its excerpt content are visible'
    return @{ Flow = 'offline'; Steps = @($script:steps); Sandbox = $seedBase }
}

$studentResult = $null
$teacherResult = $null
$offlineResult = $null
try {
    if ($OfflineCheck) {
        $offlineResult = Run-OfflineFlow
        Stop-TestApp
        [ordered]@{ ok = $true; offline = $offlineResult; evidence = $EvidenceDir } |
            ConvertTo-Json -Depth 6 | Set-Content -Path (Join-Path $EvidenceDir 'ui-studio-offline-result.json') -Encoding UTF8
        Write-Output ('STUDIO_OFFLINE_UI_OK sandbox=' + $offlineResult.Sandbox)
        return
    }
    $studentResult = Run-StudentFlow
    Stop-TestApp
    $teacherResult = Run-TeacherFlow
    Stop-TestApp
    $offlineResult = Run-OfflineFlow
    Stop-TestApp

    $summary = [ordered]@{
        ok = $true
        student = $studentResult
        teacher = $teacherResult
        offline = $offlineResult
        evidence = $EvidenceDir
    }
    $summary | ConvertTo-Json -Depth 6 | Set-Content -Path (Join-Path $EvidenceDir 'ui-studio-result.json') -Encoding UTF8
    Write-Output ('STUDIO_UI_OK studentSandbox=' + $studentResult.Sandbox + ' teacherSandbox=' + $teacherResult.Sandbox + ' offlineSandbox=' + $offlineResult.Sandbox)
}
catch {
    Write-Output ('STUDIO_UI_FAILED: ' + $_.Exception.Message)
    Write-Output ($_.ScriptStackTrace)
    try { Assert-NoLeak 'failure dump' } catch { Write-Output $_.Exception.Message }
    try {
        foreach ($w in @(Get-Windows)) { Save-Shot ("failure-" + $w.Current.Name.Replace(' ', '_').Replace('·', '-') + ".png") $w | Out-Null }
        $dump = Get-TextDump
        Set-Content -Path (Join-Path $EvidenceDir 'ui-studio-failure.txt') -Encoding UTF8 -Value $dump
    } catch { }
    throw
}
finally {
    Stop-TestApp
}
