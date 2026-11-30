# Exercise the downloader with isolated mocks; no driver is downloaded or installed.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('osms-controller-test-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $testRoot | Out-Null
Add-Type 'public class OsmsRetryException : System.Exception { public OsmsRetryResponse Response { get; set; } public OsmsRetryException(int code) { Response = new OsmsRetryResponse { StatusCode = code }; } } public class OsmsRetryResponse { public int StatusCode { get; set; } }'
function Invoke-WebRequest {
    param($Uri, $OutFile, [switch]$UseBasicParsing)
    $global:osmsTestCalls++
    $global:osmsTestUrls += $Uri
    if ($global:osmsTestCalls -eq 1 -or $global:osmsTestCase -eq 'second618') {
        [IO.File]::WriteAllText($OutFile, 'partial')
        $status = if ($global:osmsTestCase -eq 'other') { 500 } else { 618 }
        throw [OsmsRetryException]::new($status)
    }
    if (Test-Path -LiteralPath $OutFile) { throw 'Partial file was not removed.' }
    [IO.File]::WriteAllText($OutFile, 'mock')
}
function Get-FileHash {
    param($LiteralPath, $Algorithm)
    [pscustomobject]@{ Hash = if ($global:osmsTestCase -eq 'hash') { 'bad' } else { 'expected' } }
}
function Get-AuthenticodeSignature {
    param($LiteralPath)
    [pscustomobject]@{ Status = if ($global:osmsTestCase -eq 'signature') { 'Invalid' } else { 'Valid' }; SignerCertificate = [pscustomobject]@{ Subject = 'Nefarius' } }
}
try {
    $source = Get-Content (Join-Path $root 'Core\Installer\download-drivers.ps1') -Raw
    # Preserve function mocks while testing the downloader body in a private copy.
    $source = ($source -split "`n" | Where-Object { $_ -notmatch '^Import-Module ' }) -join "`n"
    $scriptFile = Join-Path $testRoot 'download-drivers.ps1'
    [IO.File]::WriteAllText($scriptFile, $source)
    $manifest = @([pscustomobject]@{ FileName = 'test.exe'; Url = 'https://github.com/example/release/test.exe'; Sha256 = 'expected' })
    [IO.File]::WriteAllText((Join-Path $testRoot 'controller-dependencies.json'), (ConvertTo-Json -InputObject $manifest))
    foreach ($case in @('retry', 'other', 'hash', 'signature', 'second618')) {
        $global:osmsTestCalls = 0; $global:osmsTestUrls = @(); $global:osmsTestCase = $case
        $out = Join-Path $testRoot $case
        $failed = $false
        try { & $scriptFile -OutDir $out } catch { $failed = $true }
        $expectedCalls = if ($case -eq 'other') { 1 } else { 2 }
        if ($global:osmsTestCalls -ne $expectedCalls) { throw "Unexpected request count: $case" }
        $destination = Join-Path $out 'test.exe'
        if ($case -eq 'retry') {
            if ($failed -or $global:osmsTestUrls[1] -notmatch '\?osms_retry=[0-9a-f]{32}$' -or -not (Test-Path $destination)) { throw 'Retry failed.' }
        } elseif (-not $failed -or (Test-Path $destination)) { throw "Failure not enforced: $case" }
        if (@(Get-ChildItem $out -Force -Filter '.download-*').Count) { throw "Temporary file remains: $case" }
        Write-Host "PASS $case"
    }
} finally {
    Remove-Item -LiteralPath $testRoot -Recurse -Force
    Remove-Variable osmsTestCalls,osmsTestUrls,osmsTestCase -Scope Global -ErrorAction SilentlyContinue
}
