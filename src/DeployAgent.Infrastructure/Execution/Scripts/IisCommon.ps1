# Shared by the IIS scripts. ConfigPath is set only by tests, which work on a copy of an IIS configuration file.
function Open-Iis {
    $library = Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll'
    if ($ConfigPath) {
        [void][Reflection.Assembly]::Load('Microsoft.Web.Administration, Version=7.9.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35')
        return New-Object Microsoft.Web.Administration.ServerManager $ConfigPath
    }
    if (-not (Test-Path -LiteralPath $library)) { throw 'IIS or its management scripting tools are not installed.' }
    [void][Reflection.Assembly]::LoadFrom($library)
    New-Object Microsoft.Web.Administration.ServerManager
}

$anonymousSection = 'system.webServer/security/authentication/anonymousAuthentication'

function Read-Pool($Iis, [string]$Name) {
    $pool = $Iis.ApplicationPools[$Name]
    if ($null -eq $pool) {
        return [pscustomobject]@{ Name = $Name; Exists = $false; Is32Bit = $false; HasOwnAccount = $false; Variables = @() }
    }
    [pscustomobject]@{
        Name          = $Name
        Exists        = $true
        Is32Bit       = [bool]$pool.Enable32BitAppOnWin64
        HasOwnAccount = $pool.ProcessModel.IdentityType.ToString() -ne 'ApplicationPoolIdentity'
        Variables     = @($pool.GetCollection('environmentVariables') | ForEach-Object { [pscustomobject]@{ Name = [string]$_['name']; Value = [string]$_['value'] } })
    }
}

function Read-Site($Iis, [string]$Name) {
    $site = $Iis.Sites[$Name]
    if ($null -eq $site) {
        return [pscustomobject]@{ Name = $Name; Exists = $false; Pool = ''; Path = ''; Bindings = @() }
    }
    $app = $site.Applications['/']
    [pscustomobject]@{
        Name     = $Name
        Exists   = $true
        Pool     = [string]$app.ApplicationPoolName
        Path     = [string]$app.VirtualDirectories['/'].PhysicalPath
        Bindings = @($site.Bindings | ForEach-Object {
                $hash = ''
                if ($_.Protocol -eq 'https' -and $_.CertificateHash) { $hash = [BitConverter]::ToString($_.CertificateHash).Replace('-', '') }
                [pscustomobject]@{ Protocol = $_.Protocol; Information = $_.BindingInformation; Certificate = $hash; Sni = ([int]$_['sslFlags'] -band 1) -eq 1 }
            })
    }
}
