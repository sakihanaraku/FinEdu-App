# Shared sandbox helpers for the UI smoke scripts.
#
# Keep test profiles and mock backends in unique directories under the process temp root.
function New-UiSandboxRoot([string]$name) {
    $path = Join-Path ([IO.Path]::GetTempPath()) ($name + '-' + [guid]::NewGuid().ToString('N'))
    return New-Item -ItemType Directory -Path $path -ErrorAction Stop
}

function Initialize-UiSandboxFiles([string]$dataRoot, [switch]$SkipReminders) {
    $app = Join-Path $dataRoot 'FinEduApp'
    $null = New-Item -ItemType Directory -Force -Path $app
    $today = Get-Date
    $yesterday = $today.AddDays(-1).ToString('yyyy-MM-dd')
    $sunday = $today.AddDays(-[int]$today.DayOfWeek).ToString('yyyy-MM-dd')
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $files = @{
        'suggestion-settings.json' = '{"Enabled":true}'
        'login-history.json' = '[]'
        'login-settings.json' = '{"Remember":false,"AutoLogin":false,"Username":"","Password":""}'
    }
    if (!$SkipReminders) {
        $files['student-reminders.json'] = '{"Enabled":true,"DailyRead":"' + $yesterday + '","WeeklyRead":"' + $sunday + '"}'
    }
    foreach ($entry in $files.GetEnumerator()) {
        [IO.File]::WriteAllText((Join-Path $app $entry.Key), $entry.Value, $utf8)
    }
    return $app
}
