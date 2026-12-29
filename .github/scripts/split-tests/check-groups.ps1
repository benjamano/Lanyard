# Fails unless every test ran in exactly one group (see run-group.ps1), and says how many ran.
param(
    # The test runner's own list of every test, one full name on each line.
    [Parameter(Mandatory)] [string] $List,
    # Where the groups' group-<n>.trx files are.
    [Parameter(Mandatory)] [string] $Results,
    [Parameter(Mandatory)] [int] $Of
)

$ErrorActionPreference = 'Stop'

$problems = [Collections.Generic.List[string]]::new()
$groupOf = @{}
$summary = @('| Group | Tests | Passed | Failed | Skipped |', '|---|---:|---:|---:|---:|')
$totals = @{ Tests = 0; Passed = 0; Failed = 0; Skipped = 0 }

foreach ($group in 1..$Of) {
    $file = Get-ChildItem $Results -Filter "group-$group.trx" -Recurse | Select-Object -First 1

    if (-not $file) {
        $problems.Add("Group $group left no results.")
        continue
    }

    $trx = [xml]::new()
    $trx.Load($file.FullName)

    foreach ($method in $trx.GetElementsByTagName('TestMethod')) {
        $test = "$($method.className).$($method.name)"

        if ($groupOf.ContainsKey($test) -and $groupOf[$test] -ne $group) {
            $problems.Add("$test ran in groups $($groupOf[$test]) and $group.")
        }

        $groupOf[$test] = $group
    }

    $outcomes = @($trx.GetElementsByTagName('UnitTestResult') | ForEach-Object { $_.outcome })
    $passed = @($outcomes -eq 'Passed').Count
    $failed = @($outcomes -eq 'Failed').Count
    $skipped = $outcomes.Count - $passed - $failed
    $totals.Tests += $outcomes.Count
    $totals.Passed += $passed
    $totals.Failed += $failed
    $totals.Skipped += $skipped
    $summary += "| $group | $($outcomes.Count) | $passed | $failed | $skipped |"
}

$listed = @(Get-Content $List | ForEach-Object { $_.Trim() } | Where-Object { $_ } | Sort-Object -Unique)

if ($listed.Count -eq 0) {
    $problems.Add('The list of tests is empty.')
}

foreach ($test in $listed) {
    if (-not $groupOf.ContainsKey($test)) {
        $problems.Add("$test didn't run in any group.")
    }
}

$summary += "| **All** | **$($totals.Tests)** | **$($totals.Passed)** | **$($totals.Failed)** | **$($totals.Skipped)** |"
$summary | Write-Host

if ($env:GITHUB_STEP_SUMMARY) {
    @('## Tests') + '' + $summary | Out-File $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}

if ($problems.Count -gt 0) {
    $problems | Select-Object -First 50 | ForEach-Object { Write-Host "::error::$_" }
    Write-Host "$($problems.Count) problem(s) with how the tests were split."
    exit 1
}

Write-Host "All $($listed.Count) test methods ran, each in one group."
