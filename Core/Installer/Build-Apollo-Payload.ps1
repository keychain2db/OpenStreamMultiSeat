[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$SourceRoot,
    [Parameter(Mandatory=$true)][string]$BuildRoot,
    [Parameter(Mandatory=$true)][string]$OutputRoot,
    [string]$RuntimePrefix = 'C:\msys64\ucrt64'
)
$ErrorActionPreference = 'Stop'
$baseCommit = 'adc5c5a0bd80831ce495434bb16aee2cd4175fb8'
$companionCommit = '417d647a53e92a95fc5625ae75ed5979eddcfda3'
$companionTree = '82617df6f6e547b9221c867117cdb9e73f27d343'
$integrationContract = 'remoteidd-v3-primary-admission-v2-display-binding-v3-freshness-v1-restricted-pairing'
$source = (Resolve-Path -LiteralPath $SourceRoot).Path
$build = (Resolve-Path -LiteralPath $BuildRoot).Path
if (Test-Path -LiteralPath $OutputRoot) { throw 'OutputRoot must not exist; refusing to replace existing build artifacts.' }
if ((git -C $source rev-parse HEAD).Trim() -cne $companionCommit) { throw 'Unexpected Apollo source commit.' }
if ((git -C $source rev-parse 'HEAD^{tree}').Trim() -cne $companionTree) { throw 'Unexpected Apollo source tree.' }
git -C $source merge-base --is-ancestor $baseCommit HEAD
if ($LASTEXITCODE -ne 0) { throw 'Apollo source does not descend from the pinned upstream base.' }
if ((git -C $source status --porcelain --untracked-files=no)) { throw 'Apollo source checkout has tracked changes.' }
$submodules = @(git -C $source submodule status --recursive)
if ($LASTEXITCODE -ne 0 -or $submodules.Count -eq 0 -or ($submodules | Where-Object { $_ -match '^[-+U]' })) {
    throw 'Apollo recursive dependency pins are uninitialized or mismatched.'
}
$cache = Get-Content (Join-Path $build 'CMakeCache.txt') -Raw
foreach ($required in @('CMAKE_BUILD_TYPE:STRING=Release','BUILD_TESTS:BOOL=ON','APOLLO_REMOTEIDD:BOOL=ON')) {
    if (-not $cache.Contains($required)) { throw "Apollo build lacks required CMake setting: $required" }
}
$boostLocaleCmake = Join-Path $build '_deps\boost-src\libs\locale\CMakeLists.txt'
if (-not (Test-Path -LiteralPath $boostLocaleCmake -PathType Leaf) -or
    -not (Get-Content -LiteralPath $boostLocaleCmake -Raw).Contains('list(FILTER sources_inc EXCLUDE REGEX "include/boost/locale\\.hpp$")')) {
    throw 'Pinned Boost.Locale source-group patch was not applied.'
}
$exe = Join-Path $build 'sunshine.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Release Apollo executable is missing.' }
foreach ($object in @(
    (Join-Path $build 'CMakeFiles\sunshine.dir\src\platform\windows\remoteidd\NamedFrameConsumer.cpp.obj'),
    (Join-Path $build 'tests\CMakeFiles\test_sunshine.dir\__\src\platform\windows\remoteidd\NamedFrameConsumer.cpp.obj')
)) {
    if (-not (Test-Path -LiteralPath $object -PathType Leaf)) { throw "Feature-enabled Apollo build object is missing: $object" }
}
$assetRoot = Join-Path $build 'assets'
if (-not (Test-Path -LiteralPath (Join-Path $assetRoot 'apps.json')) -or
    -not (Test-Path -LiteralPath (Join-Path $assetRoot 'web\index.html'))) { throw 'Apollo generated web/runtime assets are incomplete.' }
function Assert-NoReparsePoint([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    while ($null -ne $item) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point rejected: $($item.FullName)" }
        if ($item -is [IO.FileInfo]) { $item = $item.Directory } else { $item = $item.Parent }
    }
}
$payload = [ordered]@{}
function Add-PayloadFile([string]$From, [string]$Relative) {
    if ($Relative -match '(^/|\\|:|\x00|(^|/)\.\.?(/|$))') { throw "Unsafe payload path: $Relative" }
    Assert-NoReparsePoint $From
    if (-not (Test-Path -LiteralPath $From -PathType Leaf)) { throw "Required payload file missing: $From" }
    $extension = [IO.Path]::GetExtension($Relative)
    if ($Relative.StartsWith('assets/', [StringComparison]::OrdinalIgnoreCase) -and
        $extension -in '.exe','.dll','.sys','.bat','.cmd','.ps1','.msi','.inf','.com','.scr') {
        throw "Executable payload asset rejected: $Relative"
    }
    if ($payload.Contains($Relative)) { throw "Duplicate payload path: $Relative" }
    $to = Join-Path $OutputRoot ($Relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
    New-Item -ItemType Directory -Path (Split-Path -Parent $to) -Force | Out-Null
    Copy-Item -LiteralPath $From -Destination $to
    $payload[$Relative] = (Get-FileHash -LiteralPath $to -Algorithm SHA256).Hash.ToLowerInvariant()
}
New-Item -ItemType Directory -Path $OutputRoot | Out-Null
try {
    Add-PayloadFile $exe 'sunshine.exe'
    foreach ($name in @('LICENSE','NOTICE')) { Add-PayloadFile (Join-Path $source $name) $name }
    Add-PayloadFile (Join-Path $source 'src\platform\windows\remoteidd\LICENSE') 'RemoteIdd-LICENSE.txt'
    Add-PayloadFile (Join-Path $RuntimePrefix 'share\licenses\openssl\LICENSE') 'openssl-LICENSE.txt'
    Add-PayloadFile (Join-Path $RuntimePrefix 'share\licenses\zlib\LICENSE') 'zlib-LICENSE.txt'
    Get-ChildItem $assetRoot -Recurse -File -Force | ForEach-Object {
        $relative = 'assets/' + $_.FullName.Substring($assetRoot.Length + 1).Replace('\','/')
        Add-PayloadFile $_.FullName $relative
    }
    $manifest = [ordered]@{
        upstreamCommit = $baseCommit
        companionCommit = $companionCommit
        companionTree = $companionTree
        integrationContract = $integrationContract
        files = $payload
    }
    $manifestPath = Join-Path $OutputRoot 'apollo-payload.json'
    $json = $manifest | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($manifestPath, $json + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
    $digest = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$OutputRoot.sha256", $digest + [Environment]::NewLine, [Text.ASCIIEncoding]::new())
    Write-Host "Verified feature-enabled Apollo payload: $($payload.Count) files; manifest SHA-256 $digest"
} catch {
    Remove-Item -LiteralPath $OutputRoot -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath "$OutputRoot.sha256" -Force -ErrorAction SilentlyContinue
    throw
}
