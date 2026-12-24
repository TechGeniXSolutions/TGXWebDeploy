# Undoes SetFolders: gives folders their earlier permissions back and removes new ones that are still empty.
param([Parameter(Mandatory)][string]$Folders)
$ErrorActionPreference = 'Stop'

$items = @((ConvertFrom-Json $Folders).Items | Where-Object { $_.Changed })
[array]::Reverse($items)
foreach ($item in $items) {
    $info = New-Object IO.DirectoryInfo $item.Path
    if (-not $info.Exists) { continue }
    if ($item.Existed) {
        $security = New-Object Security.AccessControl.DirectorySecurity
        $security.SetSecurityDescriptorSddlForm($item.Before, 'Access')
        $info.SetAccessControl($security)
    }
    elseif ($info.GetFileSystemInfos().Count -eq 0) { $info.Delete() }
}
[pscustomobject]@{ Done = $true }
