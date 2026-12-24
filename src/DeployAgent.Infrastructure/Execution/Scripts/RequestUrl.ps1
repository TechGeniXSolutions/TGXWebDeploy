# Opens an address on this computer itself. It sends no secrets.
param([Parameter(Mandatory)][string]$Url, [string]$HostName, [string]$Origin)
$ErrorActionPreference = 'Stop'

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$request = [Net.WebRequest]::CreateHttp($Url)
$request.Timeout = 20000
$request.AllowAutoRedirect = $false
$request.Proxy = $null
$request.UserAgent = 'GenixDeploy'
if ($HostName) { $request.Host = $HostName }
if ($Origin) {
    $request.Method = 'OPTIONS'
    $request.Headers['Origin'] = $Origin
    $request.Headers['Access-Control-Request-Method'] = 'GET'
    $request.Headers['Access-Control-Request-Headers'] = 'content-type'
}
if ($Url.StartsWith('https:')) {
    # The certificate is issued for the public name, not for localhost. This request stays on this computer and only tests
    # the app; whether browsers trust the certificate is tested from outside. A script block cannot be used here, because
    # .NET calls it from another thread.
    if (-not ('GenixDeploy.LocalCertificate' -as [type])) {
        Add-Type 'namespace GenixDeploy { public static class LocalCertificate { public static readonly System.Net.Security.RemoteCertificateValidationCallback Accept = delegate { return true; }; } }'
    }
    $request.ServerCertificateValidationCallback = [GenixDeploy.LocalCertificate]::Accept
}

$response = $null
$problem = $null
try { $response = $request.GetResponse() }
catch {
    $web = $_.Exception.GetBaseException()
    if ($web -is [Net.WebException]) { $response = $web.Response }
    $inner = $_.Exception.InnerException
    while ($null -eq $response -and $inner) { if ($inner -is [Net.WebException]) { $response = $inner.Response }; $inner = $inner.InnerException }
    $problem = $web.Message
}
if ($null -eq $response) { return [pscustomobject]@{ Status = 0; Body = ''; AllowOrigin = $null; Error = $problem } }
try {
    $reader = New-Object IO.StreamReader $response.GetResponseStream()
    # Bundles can be large, but the text that is looked for can be anywhere in them.
    $buffer = New-Object char[] 4194304
    $length = $reader.ReadBlock($buffer, 0, $buffer.Length)
    [pscustomobject]@{
        Status      = [int]$response.StatusCode
        Body        = New-Object string($buffer, 0, $length)
        AllowOrigin = $response.Headers['Access-Control-Allow-Origin']
        Error       = $null
    }
}
finally { $response.Dispose() }
