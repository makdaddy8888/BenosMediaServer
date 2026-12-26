# Shared helpers for securing local application folders.
function Set-BenosPrivateDirectory {
    param([Parameter(Mandatory)][string]$Path)

    New-Item -ItemType Directory -Force -Path $Path | Out-Null
    $directory = Get-Item -LiteralPath $Path -Force
    $full = $directory.FullName.TrimEnd('\')
    if ($full -eq [IO.Path]::GetPathRoot($directory.FullName).TrimEnd('\')) {
        throw "A drive root cannot be used as a private application folder: $full"
    }
    if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "The private application folder cannot be a link: $full"
    }

    $user = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $allowed = @(
        $user,
        [Security.Principal.SecurityIdentifier]::new('S-1-5-18'),
        [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    )
    $allowedValues = @($allowed | ForEach-Object Value)

    $acl = Get-Acl -LiteralPath $full
    $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
    $inheritance = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    $private = $acl.AreAccessRulesProtected
    foreach ($rule in $rules) {
        if ($rule.AccessControlType -ne 'Allow' -or $allowedValues -notcontains $rule.IdentityReference.Value) {
            $private = $false
        }
    }
    foreach ($sid in $allowed) {
        $match = @($rules | Where-Object {
            $_.IdentityReference.Value -eq $sid.Value -and
            $_.AccessControlType -eq 'Allow' -and
            ($_.FileSystemRights -band [Security.AccessControl.FileSystemRights]::FullControl) -eq [Security.AccessControl.FileSystemRights]::FullControl -and
            $_.InheritanceFlags -eq $inheritance
        })
        if ($match.Count -eq 0) { $private = $false }
    }
    if ($private) { return }

    $newAcl = [Security.AccessControl.DirectorySecurity]::new()
    $newAcl.SetAccessRuleProtection($true, $false)
    foreach ($sid in ($allowed | Sort-Object Value -Unique)) {
        $newAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid, 'FullControl', $inheritance, 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $full -AclObject $newAcl
}

function Get-BenosLocalConfig {
    param([Parameter(Mandatory)][string]$Root)
    $server = Join-Path $Root 'src\BenosMediaServer.Server'
    $config = [ordered]@{}
    $data = 'data'
    $downloads = $null
    $executable = $null
    $port = 8741
    $ffprobe = 'ffprobe'
    foreach ($name in 'appsettings.json', 'appsettings.Development.json', 'appsettings.Local.json', 'appsettings.Development.local.json') {
        $path = Join-Path $server $name
        if (Test-Path -LiteralPath $path) {
            $json = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
            if ($json.Server) {
                if ($json.Server.PSObject.Properties['DataDirectory']) { $data = $json.Server.DataDirectory }
                if ($json.Server.PSObject.Properties['Port']) { $port = [int]$json.Server.Port }
                if ($json.Server.PSObject.Properties['FfprobePath']) { $ffprobe = $json.Server.FfprobePath }
            }
            if ($json.Torrents) {
                if ($json.Torrents.PSObject.Properties['DownloadDirectory']) { $downloads = $json.Torrents.DownloadDirectory }
                if ($json.Torrents.PSObject.Properties['ExecutablePath']) { $executable = $json.Torrents.ExecutablePath }
            }
        }
    }
    if (-not [IO.Path]::IsPathRooted($data)) { $data = Join-Path $server $data }
    $data = [IO.Path]::GetFullPath($data)
    if (-not $downloads) { $downloads = Join-Path $data 'downloads' }
    [pscustomobject]@{
        DataDirectory = $data
        DownloadDirectory = [IO.Path]::GetFullPath($downloads)
        TorrentExecutable = $executable
        Port = $port
        FfprobePath = $ffprobe
    }
}
