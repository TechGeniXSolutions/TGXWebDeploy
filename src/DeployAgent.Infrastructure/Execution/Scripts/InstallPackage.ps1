param(
    [Parameter(Mandatory)][string]$Path,
    [Parameter(Mandatory)][ValidateSet('HostingBundle', 'UrlRewrite')][string]$Kind,
    [bool]$Repair
)
$ErrorActionPreference = 'Stop'

# This runs with administrator rights, so accept only what Microsoft signed.
$signature = Get-AuthenticodeSignature -LiteralPath $Path
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
    throw 'This file is not signed by Microsoft, so it was not run. Download it from the official page.'
}

if ($Kind -eq 'HostingBundle') {
    if ([IO.Path]::GetExtension($Path) -ne '.exe' -or (Get-Item -LiteralPath $Path).VersionInfo.ProductName -notmatch 'Windows Server Hosting') {
        throw 'This is not the ASP.NET Core Hosting Bundle. On the download page, choose "Hosting Bundle" for Windows.'
    }
    $action = if ($Repair) { '/repair' } else { '/install' }
    $process = Start-Process -FilePath $Path -ArgumentList $action, '/quiet', '/norestart' -Wait -PassThru
}
else {
    if ([IO.Path]::GetExtension($Path) -ne '.msi') {
        throw 'This is not the URL Rewrite installer. Download the x64 installer, which is an .msi file.'
    }
    $installer = Join-Path $env:windir 'System32\msiexec.exe'
    $process = Start-Process -FilePath $installer -ArgumentList '/i', "`"$Path`"", '/quiet', '/norestart' -Wait -PassThru
}

# 3010 and 1641 mean success with a restart needed.
if ($process.ExitCode -notin 0, 3010, 1641) {
    throw "The installer failed with exit code $($process.ExitCode)."
}
[pscustomobject]@{ ExitCode = $process.ExitCode }
