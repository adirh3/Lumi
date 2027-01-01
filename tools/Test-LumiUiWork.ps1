#requires -Version 7.2
<#
.SYNOPSIS
Runs the desktop and mobile UI work budgets in isolated Release test hosts.
.DESCRIPTION
Counts operations, not elapsed time. -CompareWith takes a passing summary.json for
the same workload. It adds deltas to the report; it never changes the limits.
#>
[CmdletBinding()]
param(
    [string]$ResultsDirectory = 'TestResults',
    [string]$CompareWith
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version 3.0
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$run = Join-Path ([IO.Path]::GetFullPath($ResultsDirectory)) ('ui-work-' + [guid]::NewGuid().ToString('N'))
$budgets = Get-Content -LiteralPath (Join-Path $repo 'tests\UiWork\budgets.json') -Raw | ConvertFrom-Json -AsHashtable
$samples = [ordered]@{}
$errors = [Collections.Generic.List[string]]::new()
$projects = [ordered]@{ desktop = 'Lumi.Tests'; mobile = 'Lumi.Mobile.Tests' }

# A changed in-memory PC can add or remove rows. Do not compare different workloads as an optimization.
$inputs = foreach ($file in 'tests\UiWork\DesktopUiWorkTests.cs', 'tests\UiWork\MobileUiWorkTests.cs',
    'tests\UiWork\UiWorkMeter.cs', 'tests\UiWork\UiWorkSample.cs', 'src\Lumi.Mobile\Smoothness\MobileSmoothnessFixture.cs') {
    [IO.File]::ReadAllText((Join-Path $repo $file)).Replace("`r`n", "`n")
}
# WindowMaterials.Available adds a Mica tile on Windows 11, even though the runtime identifier is unchanged.
$inputs += "Mica=$([OperatingSystem]::IsWindowsVersionAtLeast(10, 0, 22000))"
$workload = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($inputs -join "`0")))
$platform = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier

function Assert-Sample($Scenario, $Sample) {
    $counts = $Sample.Counts
    $limits = $budgets[$Scenario]
    if ($Sample.Scenario -cne $Scenario -or !$limits -or $counts.Count -ne $limits.Count) {
        throw "Unexpected counters for '$Scenario'."
    }
    foreach ($key in $limits.Keys) {
        $n = $counts[$key]
        if (($n -isnot [long] -and $n -isnot [int]) -or $n -lt 0) { throw "Invalid or missing $Scenario.$key." }
    }
    if (!$counts.Contains('checks')) { return }

    # A truncated or under-counted trace must not look like an improvement.
    $checks = $appChecks = $conditional = 0L
    foreach ($sheet in $Sample.Details.Sheets) {
        if ($sheet.Checks -lt 1 -or $sheet.AppChecks -lt 0 -or $sheet.AppChecks -gt $sheet.Checks -or
            $sheet.Rejected -lt 0 -or $sheet.Conditional -lt 0 -or
            ($sheet.Rejected + $sheet.Conditional) -gt $sheet.Checks) {
            throw "Invalid stylesheet counts in $Scenario for $($sheet.File)."
        }
        $checks += $sheet.Checks
        $appChecks += $sheet.AppChecks
        $conditional += $sheet.Conditional
    }
    if ($checks -ne $counts.checks -or $conditional -ne $counts.conditional -or
        $appChecks -ne $Sample.Details.AppChecks -or $appChecks -lt $counts.appSelectors -or
        ($appChecks -gt 0 -and !$counts.appSelectors) -or $Sample.Details.DetachedMeasures -lt 0 -or
        $counts.maxAttachedMeasures -lt 1 -or $counts.arranges -lt 1 -or
        $counts.measures -lt ($Sample.Details.DetachedMeasures + $counts.maxAttachedMeasures)) {
        throw "Inconsistent UI work totals for $Scenario."
    }
}

$previous = $null
if ($CompareWith) {
    $previous = Get-Content -LiteralPath $CompareWith -Raw | ConvertFrom-Json -AsHashtable
    if ($previous.schemaVersion -ne 1 -or $previous.passed -isnot [bool] -or !$previous.passed -or
        $previous.workload -cne $workload -or $previous.platform -cne $platform -or
        $previous.samples.Count -ne $budgets.Count) {
        throw 'CompareWith requires a passing UI work summary from the same workload and platform.'
    }
    foreach ($id in $budgets.Keys) { Assert-Sample $id $previous.samples[$id] }
}

function Test-Project([string]$Area) {
    $project = $projects[$Area]
    $dir = Join-Path $run $Area
    [void][IO.Directory]::CreateDirectory($dir)
    $arguments = @(
        'test', (Join-Path $repo "tests\$project\$project.csproj"), '-c', 'Release', '--nologo',
        '--artifacts-path', (Join-Path $repo '.mcp-run\ui-work-annotated'),
        '-p:LumiUiWorkGuard=true', '-p:LumiMobileSmoothness=true', '-p:AvaloniaXamlCreateSourceInfo=true',
        '-p:CopilotSkipCliDownload=true', '--filter', 'Category=UiWork',
        '--results-directory', $dir, '--logger', 'trx;LogFileName=results.trx',
        '--blame-hang', '--blame-hang-timeout', '2m', '--blame-hang-dump-type', 'none',
        '--', 'RunConfiguration.TreatNoTestsAsError=true')
    $log = Join-Path $dir 'test.log'
    Write-Host "Running $Area UI work tests..."
    & dotnet @arguments *> $log
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        $errors.Add("$Area test host exited $code. See $log")
        Get-Content -LiteralPath $log | Where-Object { $_ -notmatch 'UIWORK ' } | Select-Object -Last 25 | Write-Host
    }
    [xml]$trx = Get-Content -LiteralPath (Join-Path $dir 'results.trx') -Raw
    $cases = $trx.SelectNodes("/*[local-name()='TestRun']/*[local-name()='Results']/*[local-name()='UnitTestResult']")
    if (!$cases.Count) { throw "No $Area UI work tests ran." }
    $counters = $trx.TestRun.ResultSummary.Counters
    if ($trx.TestRun.ResultSummary.outcome -cne 'Completed' -or
        $cases.Count -ne $counters.total -or $cases.Count -ne $counters.executed -or
        $cases.Count -ne $counters.passed -or [int]$counters.notExecuted -ne 0) {
        $errors.Add("$Area did not pass every discovered test.")
    }
    foreach ($case in $cases) {
        if ($case.outcome -cne 'Passed') { $errors.Add("$($case.testName): $($case.outcome)") }
        $stdout = $case.SelectSingleNode("*[local-name()='Output']/*[local-name()='StdOut']")
        if (!$stdout) { $errors.Add("No test output for $($case.testName)."); continue }
        $lines = @($stdout.InnerText -split '\r?\n' | Where-Object { $_.StartsWith('UIWORK ') })
        if (!$lines.Count) { $errors.Add("No UI work records for $($case.testName)."); continue }
        foreach ($line in $lines) {
            try {
                $item = $line.Substring(7) | ConvertFrom-Json -AsHashtable
                $id = $item.Scenario
                if (!$id.StartsWith("$Area-", [StringComparison]::Ordinal) -or !$budgets.Contains($id)) {
                    throw "Unexpected $Area scenario '$id'."
                }
                if ($samples.Contains($id)) { throw "Duplicate UI work scenario '$id'." }
                Assert-Sample $id $item
                $samples.Add($id, $item)
            }
            catch { $errors.Add("$($case.testName) evidence: $($_.Exception.Message)") }
        }
    }
}

Push-Location $repo
try {
    foreach ($area in $projects.Keys) {
        try { Test-Project $area }
        catch { $errors.Add("$area evidence: $($_.Exception.Message)") }
    }
}
finally { Pop-Location }

function Get-SourceHint($Id) {
    $item = $samples[$Id]
    if (!$item.Counts.Contains('checks') -or !$item.Counts.checks) { return '' }
    $sheets = $item.Details.Sheets
    if ($previous) {
        $before = @{}
        foreach ($sheet in $previous.samples[$Id].Details.Sheets) { $before[$sheet.File] = $sheet.Checks }
        $growth = $sheets | Sort-Object { $_.Checks - $before[$_.File] } -Descending | Select-Object -First 1
        $increase = $growth.Checks - $before[$growth.File]
        if ($increase -gt 0) { return "Largest increase: $($growth.File) (+$increase checks)" }
    }
    $top = $sheets[0]
    "Most checks: $($top.File) ($($top.Checks), $($top.Rejected) rejected)"
}

$rows = foreach ($id in $budgets.Keys) {
    if (!$samples.Contains($id)) {
        $errors.Add("Missing UI work scenario '$id'.")
        continue
    }
    $values = foreach ($key in $budgets[$id].Keys) {
        $n = $samples[$id].Counts[$key]
        $limit = $budgets[$id][$key]
        $text = "$key $n"
        if ($null -ne $limit) {
            $text += "/$limit"
            if ($n -gt $limit) {
                $errors.Add("$id.$key = $n exceeds $limit")
                $text = "**$text**"
            }
        }
        if ($previous) {
            $delta = $n - $previous.samples[$id].Counts[$key]
            if ($delta) { $text += ' ({0:+0;-0})' -f $delta }
        }
        $text
    }
    Write-Host "${id}: $($values -join ', ')"
    $hint = Get-SourceHint $id
    if ($hint) { Write-Host "  $hint" }
    "| $id | $($values -join ', ') | $hint |"
}
$passed = $errors.Count -eq 0
$path = Join-Path $run 'summary.json'
[ordered]@{
    schemaVersion = 1; workload = $workload; platform = $platform; commit = $env:GITHUB_SHA
    passed = $passed; budgets = $budgets; samples = $samples; errors = $errors.ToArray()
} | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $path -Encoding utf8
Write-Host "UI work passed=$passed; evidence: $path"
if ($env:GITHUB_STEP_SUMMARY) {
    @('## Lumi UI work', '', "Passed: **$passed**", '', '| Scenario | Observed / limit | Source |', '|---|---|---|') + $rows |
        Out-File -LiteralPath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}
if (!$passed) {
    foreach ($issue in $errors) { [Console]::Error.WriteLine($issue) }
    exit 1
}
