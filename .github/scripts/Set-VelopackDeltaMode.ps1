param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$PackageRoot
)

$ErrorActionPreference = 'Stop'

# vpk download fetches one full package per job. Without a base, pack already produces only a full update.
if (-not (Test-Path -LiteralPath 'Releases')) { return }
$packages = @(Get-ChildItem -LiteralPath 'Releases' -File -Filter '*-full.nupkg')
if ($packages.Count -eq 0) { return }
if ($packages.Count -ne 1) { throw 'Expected one Velopack delta base for this channel.' }

# The 0.0.1298 patcher copies new files without creating their parent directories.
# Offer the full update directly when the patch would fail.
$archive = [IO.Compression.ZipFile]::OpenRead($packages[0].FullName)
try {
    $paths = $archive.Entries.FullName
    $root = (Resolve-Path -LiteralPath $PublishDirectory).Path
    foreach ($dir in Get-ChildItem -LiteralPath $root -Directory -Recurse -Force) {
        $relative = [IO.Path]::GetRelativePath($root, $dir.FullName).Replace('\', '/')
        $prefix = "$PackageRoot/$relative/"
        if (-not $paths.Where({ $_.StartsWith($prefix, [StringComparison]::Ordinal) }, 'First')) {
            Write-Host "Using a full update: the previous package has no $prefix"
            'VPK_DELTA=None' >> $env:GITHUB_ENV
            break
        }
    }
}
finally { $archive.Dispose() }
