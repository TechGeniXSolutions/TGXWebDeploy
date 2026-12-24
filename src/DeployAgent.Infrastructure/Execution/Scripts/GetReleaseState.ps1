param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'

$releases = [IO.Path]::GetDirectoryName($Path)
$others = 0
if (Test-Path -LiteralPath $releases) {
    $others = @(Get-ChildItem -LiteralPath $releases -Directory | Where-Object { $_.Name -match '^\d{8}-\d{6}$' }).Count
}
[pscustomobject]@{ Exists = Test-Path -LiteralPath $Path; OtherReleases = $others }
