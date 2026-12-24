param([Parameter(Mandatory)][string[]]$FeatureNames)
$ErrorActionPreference = 'Stop'

foreach ($name in $FeatureNames) {
    if ($name -notmatch '^IIS-[A-Za-z0-9]+$') { throw "'$name' is not an IIS feature." }
}

# -All also enables the features that these depend on.
$results = @(Enable-WindowsOptionalFeature -Online -FeatureName $FeatureNames -All -NoRestart)
[pscustomobject]@{ RestartNeeded = @($results | Where-Object { $_.RestartNeeded }).Count -gt 0 }
