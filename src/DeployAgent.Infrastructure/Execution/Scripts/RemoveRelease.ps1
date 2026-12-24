param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'

if ($Path -notmatch '^[A-Za-z]:\\.+\\(backend|frontend)\\releases\\\d{8}-\d{6}$' -or $Path -ne [IO.Path]::GetFullPath($Path)) {
    throw 'This is not a release folder.'
}

# Deletes links themselves, never what they point to: persistent folders are linked into releases.
function Remove-Tree([IO.DirectoryInfo]$Folder) {
    foreach ($item in $Folder.GetFileSystemInfos()) {
        $isLink = $item.Attributes -band [IO.FileAttributes]::ReparsePoint
        if ($item -is [IO.DirectoryInfo] -and -not $isLink) { Remove-Tree $item }
        else {
            if ($item.Attributes -band [IO.FileAttributes]::ReadOnly) { $item.Attributes = 'Normal' }
            $item.Delete()
        }
    }
    $Folder.Delete()
}

$existed = Test-Path -LiteralPath $Path
if ($existed) { Remove-Tree (New-Object IO.DirectoryInfo $Path) }
[pscustomobject]@{ Existed = $existed }
