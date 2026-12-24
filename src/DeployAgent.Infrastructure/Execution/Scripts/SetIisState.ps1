# Brings the named pools and sites into the given state, all in one commit. An entry with Exists = false is removed.
param([Parameter(Mandatory)][string]$State, [string]$ConfigPath)
$ErrorActionPreference = 'Stop'
#include IisCommon

$wanted = ConvertFrom-Json $State
$iis = Open-Iis
try {
    foreach ($entry in $wanted.Pools) {
        $pool = $iis.ApplicationPools[$entry.Name]
        if (-not $entry.Exists) { if ($pool) { $iis.ApplicationPools.Remove($pool) }; continue }
        if (-not $pool) {
            $pool = $iis.ApplicationPools.Add($entry.Name)
            $pool.ProcessModel.IdentityType = 'ApplicationPoolIdentity'
        }
        # An empty version is "No Managed Code": ASP.NET Core brings its own runtime.
        $pool.ManagedRuntimeVersion = ''
        $pool.Enable32BitAppOnWin64 = [bool]$entry.Is32Bit
        $variables = $pool.GetCollection('environmentVariables')
        $variables.Clear()
        foreach ($variable in $entry.Variables) {
            $element = $variables.CreateElement('add')
            $element['name'] = $variable.Name
            $element['value'] = $variable.Value
            [void]$variables.Add($element)
        }
    }

    $newSites = @()
    foreach ($entry in $wanted.Sites) {
        $site = $iis.Sites[$entry.Name]
        if (-not $entry.Exists) {
            if ($site) {
                $iis.Sites.Remove($site)
                $iis.GetApplicationHostConfiguration().RemoveLocationPath($entry.Name)
            }
            continue
        }
        if (-not $site) {
            $site = $iis.Sites.CreateElement('site')
            $site.Name = $entry.Name
            $used = @($iis.Sites | ForEach-Object { $_.Id })
            $id = 1
            while ($used -contains $id) { $id++ }
            $site.Id = $id
            [void]$site.Applications.Add('/', $entry.Path)
            [void]$iis.Sites.Add($site)
            $newSites += $entry.Name
        }
        $app = $site.Applications['/']
        $app.ApplicationPoolName = $entry.Pool
        $app.VirtualDirectories['/'].PhysicalPath = $entry.Path

        # Leave bindings that are already right alone: replacing one would drop its connections and certificate.
        $current = @((Read-Site $iis $entry.Name).Bindings)
        $key = { param($b) '{0}|{1}|{2}|{3}' -f $b.Protocol, $b.Information, $b.Certificate, [bool]$b.Sni }
        $wantedKeys = @($entry.Bindings | ForEach-Object { & $key $_ })
        $currentKeys = @($current | ForEach-Object { & $key $_ })
        foreach ($binding in @($site.Bindings)) {
            $match = $current | Where-Object { $_.Protocol -eq $binding.Protocol -and $_.Information -eq $binding.BindingInformation } | Select-Object -First 1
            if ($wantedKeys -notcontains (& $key $match)) { $site.Bindings.Remove($binding) }
        }
        foreach ($binding in $entry.Bindings) {
            if ($currentKeys -contains (& $key $binding)) { continue }
            if ($binding.Protocol -eq 'https' -and $binding.Certificate) {
                $hash = [byte[]]@(for ($i = 0; $i -lt $binding.Certificate.Length; $i += 2) { [Convert]::ToByte($binding.Certificate.Substring($i, 2), 16) })
                [void]$site.Bindings.Add($binding.Information, $hash, 'MY', [Microsoft.Web.Administration.SslFlags][int][bool]$binding.Sni)
            }
            else { [void]$site.Bindings.Add($binding.Information, $binding.Protocol) }
        }
    }

    # Static files are read with the pool's account instead of the shared IUSR account. This comes last, because the
    # configuration object does not see sites that are added after it was opened.
    foreach ($name in $newSites) {
        $iis.GetApplicationHostConfiguration().GetSection($anonymousSection, $name)['userName'] = ''
    }
    $iis.CommitChanges()
}
finally { $iis.Dispose() }

function Wait-Started([string]$Kind, [string]$Name) {
    # IIS needs a moment before it accepts commands for something it has just created.
    $problem = ''
    foreach ($attempt in 1..25) {
        $iis = Open-Iis
        try {
            $item = if ($Kind -eq 'pool') { $iis.ApplicationPools[$Name] } else { $iis.Sites[$Name] }
            if ($item.State.ToString() -eq 'Started') { return }
            [void]$item.Start()
        }
        catch { $problem = $_.Exception.GetBaseException().Message }
        finally { $iis.Dispose() }
        Start-Sleep -Milliseconds 400
    }
    throw "The $(if ($Kind -eq 'pool') { 'application pool' } else { 'website' }) $Name did not start. $problem"
}

if (-not $ConfigPath) {
    foreach ($entry in $wanted.Pools | Where-Object { $_.Exists }) {
        Wait-Started 'pool' $entry.Name
        $iis = Open-Iis
        try { [void]$iis.ApplicationPools[$entry.Name].Recycle() } finally { $iis.Dispose() }
    }
    foreach ($entry in $wanted.Sites | Where-Object { $_.Exists }) { Wait-Started 'site' $entry.Name }
}
[pscustomobject]@{ Done = $true }
