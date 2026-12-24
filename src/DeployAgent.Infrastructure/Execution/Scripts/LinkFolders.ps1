# Makes folders of a release point to the shared folder, where their files survive new releases.
param([Parameter(Mandatory)][string]$Release, [Parameter(Mandatory)][string]$Shared, [Parameter(Mandatory)][string[]]$Names)
$ErrorActionPreference = 'Stop'

foreach ($name in $Names) {
    if ($name -notmatch '^[A-Za-z0-9_-][A-Za-z0-9 ._-]*(\\[A-Za-z0-9_-][A-Za-z0-9 ._-]*)*$' -or $name -match '\.(\\|$)') { throw "'$name' is not a folder name." }
    $link = Join-Path $Release $name
    $target = Join-Path $Shared $name
    if (-not (Test-Path -LiteralPath $target)) { throw "The shared folder $target is missing." }
    if (Test-Path -LiteralPath $link) {
        # The published files brought their own version. Keep files that are not shared yet, never replace existing ones.
        $source = (Get-Item -LiteralPath $link).FullName
        foreach ($file in Get-ChildItem -LiteralPath $link -Recurse -File -Force) {
            $copy = Join-Path $target $file.FullName.Substring($source.Length + 1)
            if (Test-Path -LiteralPath $copy) { continue }
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($copy))
            [IO.File]::Copy($file.FullName, $copy)
        }
        [IO.Directory]::Delete($link, $true)
    }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($link))
    [void](New-Item -ItemType Junction -Path $link -Target $target)
}
[pscustomobject]@{ Done = $true }
