# Windows PowerShell 5.1 qualification of non-privileged staging only.
# No real driver, certificate, registry, service or installation is used.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$scripts = @(
    'Core/Installer/Stage-UnsignedDriver.ps1',
    'Core/Installer/package-remoteidd.ps1',
    'Native/RemoteIdd/Provider/install.ps1',
    'Native/RemoteIdd/Provider/uninstall.ps1',
    'Native/OsmsPad/package.ps1',
    'Native/OsmsPad/install.ps1',
    'Native/OsmsPad/uninstall.ps1'
)
foreach ($name in $scripts) {
    $tokens = $null
    $errors = $null
    $null = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $name), [ref]$tokens, [ref]$errors)
    if ($errors.Count -ne 0) { throw "PowerShell parse errors in ${name}: $errors" }
}

function Assert-Rejected([scriptblock] $Action) {
    $rejected = $false
    try { & $Action } catch { $rejected = $true }
    if (-not $rejected) { throw 'Expected staging to reject the operation.' }
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('osms-staging-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
try {
    $source = Join-Path $root 'source'
    New-Item -ItemType Directory -Path $source | Out-Null
    $remoteNames = @('RemoteIdd.dll', 'RemoteIdd.inf', 'OsmsRdsProvider.dll')
    $padNames = @('OsmsPad.dll', 'OsmsPad.inf', 'OsmsPadSetup.exe', 'OsmsPadTest.exe')
    foreach ($name in ($remoteNames + $padNames + 'unrelated.txt')) {
        [IO.File]::WriteAllText((Join-Path $source $name), "fake build input: $name")
    }
    $remote = Join-Path $root 'remote'
    $pad = Join-Path $root 'pad'
    & (Join-Path $repo 'Core/Installer/package-remoteidd.ps1') -Bin $source -OutDir $remote
    & (Join-Path $repo 'Native/OsmsPad/package.ps1') -Bin $source -OutDir $pad
    foreach ($case in @(@{Path=$remote; Names=$remoteNames}, @{Path=$pad; Names=$padNames})) {
        $actual = @(Get-ChildItem -LiteralPath $case.Path -Force | Select-Object -ExpandProperty Name)
        if (Compare-Object ($case.Names | Sort-Object) ($actual | Sort-Object)) {
            throw "Unexpected staging output: $($case.Path)"
        }
        foreach ($name in $case.Names) {
            if ((Get-FileHash -LiteralPath (Join-Path $case.Path $name)).Hash -ne
                (Get-FileHash -LiteralPath (Join-Path $source $name)).Hash) {
                throw "Staged bytes differ for $name"
            }
        }
    }
    Assert-Rejected { & (Join-Path $repo 'Core/Installer/package-remoteidd.ps1') -Bin $source -OutDir $remote }
    $missing = Join-Path $root 'missing'
    Remove-Item -LiteralPath (Join-Path $source 'RemoteIdd.inf')
    Assert-Rejected { & (Join-Path $repo 'Core/Installer/package-remoteidd.ps1') -Bin $source -OutDir $missing }
    if (Test-Path -LiteralPath $missing) { throw 'Missing input must fail before output creation.' }
    $junction = Join-Path $root 'junction'
    New-Item -ItemType Junction -Path $junction -Target $source | Out-Null
    try {
        Assert-Rejected { & (Join-Path $repo 'Native/OsmsPad/package.ps1') -Bin $junction -OutDir (Join-Path $root 'junction-input') }
        Assert-Rejected { & (Join-Path $repo 'Native/OsmsPad/package.ps1') -Bin $source -OutDir (Join-Path $junction 'junction-output') }
    } finally {
        # Remove the junction itself, never recurse into a link.
        [IO.Directory]::Delete($junction, $false)
    }
    if (-not (Test-Path -LiteralPath (Join-Path $source 'OsmsPad.inf'))) { throw 'Source unexpectedly changed.' }
    Write-Host 'Qualification staging checks passed (fake inputs only).'
} finally {
    # All non-junction test paths were created exclusively inside this random directory.
    Remove-Item -LiteralPath $root -Recurse -Force
}
