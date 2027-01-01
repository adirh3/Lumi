[CmdletBinding()]
param(
    [string]$Project = "tests/Lumi.Tests/Lumi.Tests.csproj",
    [string]$Configuration = "Release",
    [string]$ResultsDirectory = "TestResults",
    [switch]$ExcludeConnectorIntegration,
    [ValidateRange(1, 100)]
    [int]$BatchSize = 20
)

$ErrorActionPreference = "Stop"

New-Item -ItemType Directory -Force $ResultsDirectory | Out-Null

$listArguments = @(
    "test",
    $Project,
    "--configuration", $Configuration,
    "--no-build",
    "--nologo",
    "--list-tests"
)
$listOutput = & dotnet @listArguments 2>&1
if ($LASTEXITCODE -ne 0) {
    throw "Could not enumerate Lumi desktop tests."
}

$testNames = $listOutput |
    ForEach-Object { $_.ToString().Trim() } |
    Where-Object { $_ -match "^Lumi\.Tests\." }
$classes = $testNames |
    ForEach-Object {
        if ($_ -match "^(Lumi\.Tests\.[^.]+)\.") {
            $matches[1]
        }
    } |
    Where-Object { -not $ExcludeConnectorIntegration -or $_ -ne "Lumi.Tests.ConnectorIntegrationTests" } |
    Sort-Object -Unique

if ($classes.Count -eq 0) {
    throw "No Lumi desktop test classes were discovered."
}

$isolatedClasses = @(
    "Lumi.Tests.AnimationLifecycleRegressionTests",
    # These use a separate Skia dispatcher; delayed callbacks from drawing-free tests
    # must not run on it and access controls owned by the assembly UI thread.
    "Lumi.Tests.AvaloniaTextInputTests",
    "Lumi.Tests.AvaloniaTextLayoutTests",
    "Lumi.Tests.ChatHeaderLayoutTests",
    "Lumi.Tests.DesktopUiWorkTests",
    "Lumi.Tests.RtlTextSelectionTests",
    # Its native STA dispatcher must not reset dispatcher state owned by earlier headless tests.
    "Lumi.Tests.BackdropGpuLifecycleTests",
    "Lumi.Tests.BrowserServiceIntegrationTests",
    "Lumi.Tests.BrowserScriptJobIntegrationTests",
    "Lumi.Tests.BrowserBackgroundRenderingTests",
    "Lumi.Tests.NativeWindowPlacementTests",
    "Lumi.Tests.ChatViewClipboardTests",
    "Lumi.Tests.ChatViewScrollBehaviorTests",
    "Lumi.Tests.DesktopPreviewUiTests",
    "Lumi.Tests.SearchOverlayLayoutTests",
    # Capability sharing tests. They need no isolation themselves; running them in their own hosts
    # keeps every existing class in the batch it had, since regrouping batches makes CI flaky.
    "Lumi.Tests.CapabilityChatShareTests",
    "Lumi.Tests.CapabilitySharingTests",
    "Lumi.Tests.CapabilitySharingViewModelTests",
    # Keep the existing batch boundaries unchanged when adding the management-page tests.
    "Lumi.Tests.ManagementPagesViewModelTests",
    "Lumi.Tests.ManagementPagesUiTests",
    # Windows computer-use tests run in their own hosts for the same reason.
    "Lumi.Tests.BattleNetAutomationTests",
    "Lumi.Tests.DesktopPreviewTests",
    "Lumi.Tests.UIAutomationCaptureTests",
    "Lumi.Tests.UIAutomationDesktopTests",
    "Lumi.Tests.UIAutomationTests",
    # New-chat launchpad tests run in their own hosts for the same reason.
    "Lumi.Tests.LaunchpadPlannerTests",
    "Lumi.Tests.LaunchpadViewModelTests",
    # Onboarding and localization tests run in their own hosts for the same reason.
    "Lumi.Tests.LocLanguageTests",
    "Lumi.Tests.OnboardingPersonalizerTests",
    "Lumi.Tests.OnboardingTests",
    "Lumi.Tests.WorkspaceDiscoveryTests",
    # Connector issue, picker and real-runtime tests run in their own hosts.
    "Lumi.Tests.ChatViewModelConnectorTests",
    "Lumi.Tests.ConnectorIntegrationTests",
    "Lumi.Tests.McpConnectorIssuesTests",
    # Chat reference tests run in their own hosts for the same reason.
    "Lumi.Tests.ChatReferenceTests",
    # Startup loading window and hand-off tests run in their own hosts for the same reason.
    "Lumi.Tests.StartupHandOffTests",
    "Lumi.Tests.StartupMotionTests",
    # What's new tests run in their own hosts for the same reason.
    "Lumi.Tests.WhatsNewScheduleTests",
    "Lumi.Tests.WhatsNewShellTests",
    # My Lumi tests run in their own host for the same reason.
    "Lumi.Tests.MyLumiTests",
    # Factory tests run in their own host for the same reason.
    "Lumi.Tests.FactoryTests",
    # Comment tests run in their own host for the same reason.
    "Lumi.Tests.MessageCommentTests",
    # Source tests run in their own hosts for the same reason. The browser ones also need a native dispatcher.
    "Lumi.Tests.SourceTests",
    "Lumi.Tests.SourceWatchTests",
    "Lumi.Tests.SourceToolTests",
    "Lumi.Tests.SourcePageTests",
    "Lumi.Tests.SourceBrowserTests",
    "Lumi.Tests.BuiltInSourceBrowserTests",
    "Lumi.Tests.SourceAgentTests",
    # Message sender tests run in their own host for the same reason.
    "Lumi.Tests.MessageSenderTests",
    # Tests of how many style rules reach the whole app run in their own host for the same reason.
    "Lumi.Tests.AppWideStyleTests",
    # Archive tests exercise the full themed window and the persistent profile.
    "Lumi.Tests.ChatArchiveTests",
    # Tests of what a phone gets of a chat's header and of Lumi's work run in their own hosts for the same reason.
    "Lumi.Tests.RemoteChatHeaderTests",
    "Lumi.Tests.RemoteWorkCardsTests",
    # Agent runtime tests run in their own hosts for the same reason as the capability ones.
    "Lumi.Tests.AcpAgentTests",
    "Lumi.Tests.AcpConnectorTests",
    "Lumi.Tests.AcpSessionTests",
    "Lumi.Tests.AcpSubagentTests",
    "Lumi.Tests.AgentConnectTests",
    "Lumi.Tests.CopilotAcpIntegrationTests"
) | Where-Object { $classes -contains $_ }
$batchedClasses = @($classes | Where-Object { $_ -notin $isolatedClasses })
$batchCount = [Math]::Ceiling($batchedClasses.Count / $BatchSize)

function Invoke-TestBatch {
    param(
        [string[]]$Classes,
        [string]$Label,
        [string]$ResultFile
    )

    $filter = ($Classes | ForEach-Object { "FullyQualifiedName~$_." }) -join "|"
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        $attemptResultFile = if ($attempt -eq 1) {
            $ResultFile
        } else {
            "$([IO.Path]::GetFileNameWithoutExtension($ResultFile))-retry.trx"
        }
        Write-Host "Running $Label ($($Classes.Count) classes), attempt $attempt/2."
        $testArguments = @(
            "test",
            $Project,
            "--configuration", $Configuration,
            "--no-build",
            "--nologo",
            "--filter", $filter,
            "--blame-hang",
            "--blame-hang-timeout", "3m",
            "--blame-hang-dump-type", "none",
            "--logger", "trx;LogFileName=$attemptResultFile",
            "--results-directory", $ResultsDirectory
        )
        $output = & dotnet @testArguments 2>&1
        $exitCode = $LASTEXITCODE
        $output | ForEach-Object { Write-Output $_ }
        if ($exitCode -eq 0) {
            Start-Sleep -Seconds 2
            return
        }

        $sharedCopilotStartupFailed = ($output -join "`n").Contains(
            "The shared test Copilot service did not finish initializing.",
            [StringComparison]::Ordinal)
        if (-not $sharedCopilotStartupFailed -or $attempt -eq 2) {
            throw "$Label failed."
        }

        Write-Warning "$Label hit the shared Copilot startup transient; retrying in a fresh host."
        Start-Sleep -Seconds 5
    }
}

for ($index = 0; $index -lt $batchedClasses.Count; $index += $BatchSize) {
    $batchNumber = [int]($index / $BatchSize) + 1
    $end = [Math]::Min($index + $BatchSize - 1, $batchedClasses.Count - 1)
    $batch = $batchedClasses[$index..$end]
    Invoke-TestBatch `
        -Classes $batch `
        -Label "Lumi desktop test batch $batchNumber/$batchCount" `
        -ResultFile "lumi-desktop-batch-$batchNumber.trx"
}

foreach ($class in $isolatedClasses) {
    $shortName = $class.Substring("Lumi.Tests.".Length)
    Invoke-TestBatch `
        -Classes @($class) `
        -Label "isolated Lumi desktop test class $shortName" `
        -ResultFile "lumi-desktop-isolated-$shortName.trx"
}

Write-Host "All $($classes.Count) Lumi desktop test classes passed in $($batchCount + $isolatedClasses.Count) fresh hosts."
