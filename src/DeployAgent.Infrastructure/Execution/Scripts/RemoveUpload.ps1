param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'

# Delete only a folder that StartUpload created.
$folder = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Path))
if ([IO.Path]::GetDirectoryName($folder) -ne $env:ProgramData -or [IO.Path]::GetFileName($folder) -notmatch '^DeployAgent-[0-9a-f]{32}$') {
    throw 'This is not an upload folder.'
}
Remove-Item -LiteralPath $folder -Recurse -Force
[pscustomobject]@{ Path = $Path }
