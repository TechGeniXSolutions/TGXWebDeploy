param([Parameter(Mandatory)][string]$Package, [Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'

if ($Path -notmatch '^[A-Za-z]:\\.+\\(backend|frontend)\\releases\\\d{8}-\d{6}$' -or $Path -ne [IO.Path]::GetFullPath($Path)) {
    throw 'This is not a release folder.'
}
if (Test-Path -LiteralPath $Path) { throw "The folder $Path already exists." }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

[void][IO.Directory]::CreateDirectory($Path)
$count = 0
$archive = [IO.Compression.ZipFile]::OpenRead($Package)
try {
    foreach ($entry in $archive.Entries) {
        # Refuse names that lead out of the release folder.
        $target = [IO.Path]::GetFullPath([IO.Path]::Combine($Path, $entry.FullName))
        if (-not $target.StartsWith($Path + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "The package contains an unsafe name: $($entry.FullName)" }
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $false)
        $count++
    }
}
finally { $archive.Dispose() }
[pscustomobject]@{ FileCount = $count }
