param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][byte[]]$Bytes)
$ErrorActionPreference = 'Stop'

$stream = New-Object IO.FileStream $Path, 'Append', 'Write', 'None'
try { $stream.Write($Bytes, 0, $Bytes.Length) } finally { $stream.Dispose() }
[pscustomobject]@{ Path = $Path }
