param([Parameter(Mandatory)][string]$Path, [string]$Password)
$ErrorActionPreference = 'Stop'

$flags = [Security.Cryptography.X509Certificates.X509KeyStorageFlags]'MachineKeySet, PersistKeySet'
try { $certificate = New-Object Security.Cryptography.X509Certificates.X509Certificate2 $Path, $Password, $flags }
catch { throw 'The certificate file could not be opened. Check the password.' }
if (-not $certificate.HasPrivateKey) { throw 'This file has no private key, so a website cannot use it. Export the certificate again with its private key.' }
if ($certificate.NotAfter -lt (Get-Date)) { throw "This certificate expired on $($certificate.NotAfter.ToString('yyyy-MM-dd'))." }
$store = New-Object Security.Cryptography.X509Certificates.X509Store 'My', 'LocalMachine'
$store.Open('ReadWrite')
try { $store.Add($certificate) } finally { $store.Close() }
[pscustomobject]@{ Thumbprint = $certificate.Thumbprint }
