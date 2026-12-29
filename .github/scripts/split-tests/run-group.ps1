# Runs one group of the tests, so CI can run several groups at the same time (devci.yml and ci.yml).
#
# There's no list of tests to keep up to date: every group reads the test classes from the built
# Lanyard.Tests.dll, shares them out in the same way, and runs its own share. check-groups.ps1 then
# fails the build if any test was left out or ran twice.
#
# Leaves group-<n>.trx and coverage-<n>.cobertura.xml in -Output.
param(
    [Parameter(Mandatory)] [int] $Group,
    [Parameter(Mandatory)] [int] $Of,
    [Parameter(Mandatory)] [string] $Output,
    [string] $Configuration = 'Release',
    # Only says what the group would run.
    [switch] $PlanOnly
)

$ErrorActionPreference = 'Stop'

if ($Group -lt 1 -or $Group -gt $Of) {
    throw "There's no group $Group of $Of."
}

$project = Join-Path $PSScriptRoot '../../../src/Lanyard.Tests' -Resolve

# A test in this namespace starts the whole app, which takes about 4 seconds. The others average
# under a tenth of that. It only decides how even the groups are, never which tests run.
$startsTheApp = 'Lanyard.Tests.Integration'
$startsTheAppWeight = 50

# Each test class and its number of tests, straight from the file: the test runner takes far longer.
function Get-TestClass([string] $path) {
    $stream = [IO.File]::OpenRead($path)

    try {
        $file = [Reflection.PortableExecutable.PEReader]::new($stream)
        $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($file)

        foreach ($typeHandle in $metadata.TypeDefinitions) {
            $type = $metadata.GetTypeDefinition($typeHandle)

            if ((Get-AttributeName $metadata $type) -notcontains 'TestClassAttribute') {
                continue
            }

            $tests = 0
            foreach ($methodHandle in $type.GetMethods()) {
                $attributes = @(Get-AttributeName $metadata $metadata.GetMethodDefinition($methodHandle))

                if ($attributes -match '^(Data)?TestMethodAttribute$') {
                    $tests += [Math]::Max(1, @($attributes -eq 'DataRowAttribute').Count)
                }
            }

            $namespace = $metadata.GetString($type.Namespace)
            $app = $namespace -eq $startsTheApp -or $namespace.StartsWith("$startsTheApp.")

            [pscustomobject]@{
                Name   = "$namespace.$($metadata.GetString($type.Name))"
                Tests  = $tests
                Weight = $tests * ($app ? $startsTheAppWeight : 1)
            }
        }
    }
    finally {
        $stream.Dispose()
    }
}

function Get-AttributeName($metadata, $definition) {
    foreach ($handle in $definition.GetCustomAttributes()) {
        $constructor = $metadata.GetCustomAttribute($handle).Constructor

        if ($constructor.Kind -ne 'MemberReference') {
            continue
        }

        $parent = $metadata.GetMemberReference([Reflection.Metadata.MemberReferenceHandle] $constructor).Parent

        if ($parent.Kind -eq 'TypeReference') {
            $metadata.GetString($metadata.GetTypeReference([Reflection.Metadata.TypeReferenceHandle] $parent).Name)
        }
    }
}

$classes = @(Get-TestClass (Join-Path $project "bin/$Configuration/net10.0/Lanyard.Tests.dll" -Resolve))

# Largest first, each to the group with the least so far. Sorted by plain character order within the
# same weight, so every machine shares them out alike.
[Array]::Sort($classes, [Comparison[object]] {
    param($a, $b)
    $a.Weight -ne $b.Weight ? $b.Weight.CompareTo($a.Weight) : [string]::CompareOrdinal($a.Name, $b.Name)
})

$weights = [int[]]::new($Of)
$mine = foreach ($class in $classes) {
    $lightest = [Array]::IndexOf($weights, ($weights | Measure-Object -Minimum).Minimum -as [int])
    $weights[$lightest] += $class.Weight

    if ($lightest -eq $Group - 1) { $class }
}

Write-Host "Group $Group of ${Of}: $($mine.Count) of $($classes.Count) test classes, weighing $($weights[$Group - 1]) (all groups: $($weights -join ', '))."

# Without this, an empty filter would run every test.
if (-not $mine) {
    throw "Group $Group has no tests to run."
}

if ($PlanOnly) {
    $mine.Name
    return
}

New-Item -ItemType Directory -Force $Output | Out-Null
$Output = Resolve-Path $Output
$working = Join-Path $Output 'working'

# In the settings file because it's too long for a Windows command line.
[xml] $settings = Get-Content (Join-Path $project 'coverlet.runsettings') -Raw
$run = $settings.DocumentElement.PrependChild($settings.CreateElement('RunConfiguration'))
$filter = $run.AppendChild($settings.CreateElement('TestCaseFilter'))
$filter.InnerText = ($mine | ForEach-Object { "ClassName=$($_.Name)" }) -join '|'
New-Item -ItemType Directory -Force $working | Out-Null
$settingsPath = Join-Path $working 'group.runsettings'
$settings.Save($settingsPath)

dotnet test (Join-Path $project 'Lanyard.Tests.csproj') -c $Configuration --no-build `
    --collect:"XPlat Code Coverage" --settings $settingsPath `
    --logger "trx;LogFileName=group-$Group.trx" --results-directory $working
$result = $LASTEXITCODE

Get-ChildItem $working -Filter '*.trx' | Move-Item -Destination $Output
Get-ChildItem $working -Filter 'coverage.cobertura.xml' -Recurse | Select-Object -First 1 |
    Move-Item -Destination (Join-Path $Output "coverage-$Group.cobertura.xml")

# Windows can still have a file open here, which mustn't fail tests that passed.
Remove-Item $working -Recurse -Force -ErrorAction SilentlyContinue

exit $result
