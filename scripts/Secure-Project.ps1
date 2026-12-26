#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Security.ps1')
$config = Get-BenosLocalConfig -Root $root

$folders = @($root, $config.DataDirectory, $config.DownloadDirectory) | Select-Object -Unique
$backupDirectory = Join-Path $config.DataDirectory 'backups'
New-Item -ItemType Directory -Force -Path $backupDirectory | Out-Null

# Restrict the data folder first so saved permissions are not readable by other users.
Set-BenosPrivateDirectory -Path $config.DataDirectory
$backup = Join-Path $backupDirectory ("permissions-" + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.json')
$saved = foreach ($folder in $folders) {
    if (Test-Path -LiteralPath $folder) {
        [pscustomobject]@{ Path = $folder; Sddl = (Get-Acl -LiteralPath $folder).Sddl }
    }
}
@($saved) | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $backup -Encoding utf8

foreach ($folder in $folders) {
    Set-BenosPrivateDirectory -Path $folder
    Write-Host "Restricted access: $folder"
}
Write-Host "Previous folder permissions saved to $backup"
