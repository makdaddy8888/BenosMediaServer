#Requires -RunAsAdministrator
#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Security.ps1')
$config = Get-BenosLocalConfig -Root $root
$executable = Join-Path $config.DataDirectory 'tools\qbittorrent\qbittorrent.exe'

$peerPort = 8744
$local = Join-Path $root 'src\BenosMediaServer.Server\appsettings.Development.local.json'
if (Test-Path -LiteralPath $local) {
    $json = Get-Content -LiteralPath $local -Raw | ConvertFrom-Json
    if ($json.Torrents -and $json.Torrents.PSObject.Properties['PeerPort']) {
        $peerPort = [int]$json.Torrents.PeerPort
    }
}

$existing = @(Get-NetFirewallApplicationFilter | Where-Object { $_.Program -eq $executable } |
    Get-NetFirewallRule | Where-Object { $_.Direction -eq 'Inbound' -and $_.Action -eq 'Allow' })

foreach ($protocol in 'TCP', 'UDP') {
    $name = "BenosMediaServer-BitTorrent-$protocol"
    Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -Name $name -DisplayName "Benos Media Server BitTorrent ($protocol)" `
        -Direction Inbound -Action Allow -Profile Private -Protocol $protocol `
        -LocalPort $peerPort -Program $executable | Out-Null
}
foreach ($rule in $existing) {
    if ($rule.Name -notin @('BenosMediaServer-BitTorrent-TCP', 'BenosMediaServer-BitTorrent-UDP')) {
        Disable-NetFirewallRule -Name $rule.Name
    }
}
Write-Host "BitTorrent inbound connections are limited to port $peerPort on private networks."
