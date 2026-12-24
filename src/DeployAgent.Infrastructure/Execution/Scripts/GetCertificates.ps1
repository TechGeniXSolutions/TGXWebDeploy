$ErrorActionPreference = 'Stop'

[pscustomobject]@{
    Certificates = @(Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } | ForEach-Object {
            [pscustomobject]@{
                Thumbprint   = $_.Thumbprint
                Name         = if ($_.FriendlyName) { $_.FriendlyName } else { $_.GetNameInfo('SimpleName', $false) }
                DnsNames     = @($_.DnsNameList | ForEach-Object { $_.Unicode })
                Expires      = $_.NotAfter.ToString('yyyy-MM-dd')
                IsSelfSigned = $_.Subject -eq $_.Issuer
            }
        })
}
