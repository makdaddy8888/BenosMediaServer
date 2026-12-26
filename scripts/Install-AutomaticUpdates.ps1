#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Security.ps1')
$config = Get-BenosLocalConfig -Root $root
$updates = Join-Path $config.DataDirectory 'updates'
New-Item -ItemType Directory -Force -Path $updates | Out-Null

$pwsh = (Get-Command pwsh.exe -ErrorAction Stop).Source
$script = Join-Path $PSScriptRoot 'Update-Project.ps1'
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$taskName = 'BenosMediaServer-AutomaticUpdates'

$action = New-ScheduledTaskAction -Execute $pwsh `
    -Argument "-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$script`" -IfDue" `
    -WorkingDirectory $root

# Check periodically so updates missed while the computer was off are performed later.
# The updater itself runs once every 24 hours.
$start = (Get-Date).AddMinutes(5)
$trigger = New-ScheduledTaskTrigger -Once -At $start -RepetitionInterval (New-TimeSpan -Minutes 15)
$logon = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 3) -Hidden

Register-ScheduledTask -TaskName $taskName -Action $action -Trigger @($trigger, $logon) `
    -Principal $principal -Settings $settings `
    -Description 'Updates Benos Media Server and its dependencies every 24 hours.' -Force | Out-Null

$schedule = Join-Path $updates 'schedule.json'
if (-not (Test-Path -LiteralPath $schedule)) {
    @{ nextRunUtc = [DateTimeOffset]::UtcNow.AddHours(24).ToString('o') } |
        ConvertTo-Json | Set-Content -LiteralPath $schedule -Encoding utf8
}
Get-ScheduledTask -TaskName $taskName | Select-Object TaskName, State
