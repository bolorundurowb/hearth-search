# Verify that each locked NuGet package matches an explicitly reviewed version.
# Run after restoring with --locked-mode.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$reviewed = Get-Content (Join-Path $PSScriptRoot 'dependency-licenses.json') -Raw | ConvertFrom-Json
$approved = @{}
foreach ($package in $reviewed) {
    if ($package.license -notin @('MIT', 'Apache-2.0', 'BSD-2-Clause', 'BSD-3-Clause') -and -not ($package.id -eq 'OmniAssert' -and $package.license -eq 'GPL-3.0-only' -and $package.testOnly -eq $true)) {
        throw "Unsupported license for $($package.id) $($package.version): $($package.license)"
    }
    $key = "$($package.id)/$($package.version)"
    if ($approved.ContainsKey($key)) {
        throw "Duplicate dependency review: $key"
    }
    $approved[$key] = $package
}

$seen = @{}
$projects = Get-ChildItem (Join-Path $root 'src'), (Join-Path $root 'tests') -Recurse -Filter '*.csproj'
foreach ($project in $projects) {
    $lockPath = Join-Path $project.DirectoryName 'packages.lock.json'
    if (-not (Test-Path $lockPath)) {
        throw "Missing package lock: $lockPath"
    }
    $lock = Get-Content $lockPath -Raw | ConvertFrom-Json -AsHashtable
    foreach ($framework in $lock.dependencies.Values) {
        foreach ($entry in $framework.GetEnumerator()) {
            $dependency = $entry.Value
            if ($dependency.type -eq 'Project') {
                continue
            }

            $key = "$($entry.Key)/$($dependency.resolved)"
            $review = $approved[$key]
            if ($review.testOnly -eq $true -and $project.Name -notin @('HearthSearch.UnitTests.csproj', 'HearthSearch.IntegrationTests.csproj')) {
                throw "Test-only dependency found in $($project.Name): $key"
            }
            if (-not $review -or $review.contentHash -cne $dependency.contentHash) {
                throw "Dependency license review required: $key ($lockPath)"
            }
            $seen[$key] = $true
        }
    }
}

foreach ($key in $approved.Keys) {
    if (-not $seen.ContainsKey($key)) {
        throw "Unused dependency review: $key"
    }
}
Write-Output "Verified $($seen.Count) locked NuGet package versions and license reviews."
