param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Sha256)
$ErrorActionPreference = 'Stop'

if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Sha256) {
    throw 'The file was damaged while it was copied to the server. Try again.'
}
[pscustomobject]@{ Path = $Path }
