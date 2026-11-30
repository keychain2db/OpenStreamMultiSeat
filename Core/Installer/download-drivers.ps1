# Descarga los instaladores de ViGEmBus y HidHide fijados en el manifiesto.
param([Parameter(Mandatory)] [string] $OutDir)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
New-Item -ItemType Directory -Force $OutDir | Out-Null

# Hashes contrastados con los manifiestos de WinGet. No consultar releases/latest.
# The compiler environment may shadow Windows PowerShell's built-in modules via PSModulePath.
# Load these host modules by their PSHOME manifests before using hash and Authenticode cmdlets.
Import-Module -Name (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1') -Force
Import-Module -Name (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1') -Force
$dependencies = Get-Content (Join-Path $PSScriptRoot 'controller-dependencies.json') -Raw | ConvertFrom-Json
foreach ($d in $dependencies) {
    $dest = Join-Path $OutDir $d.FileName
    $temp = Join-Path $OutDir ('.download-' + [Guid]::NewGuid().ToString('N') + '.exe')
    try {
        # A cached GitHub release redirect can contain an expired signed URL.
        # Request a fresh redirect once on HTTP 618; never retry integrity failures.
        try {
            Invoke-WebRequest $d.Url -OutFile $temp -UseBasicParsing
        } catch {
            $response = $_.Exception.Response
            if ($null -eq $response -or [int]$response.StatusCode -ne 618) { throw }
            if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
            $separator = if ($d.Url.Contains('?')) { '&' } else { '?' }
            $retryUrl = $d.Url + $separator + 'osms_retry=' + [Guid]::NewGuid().ToString('N')
            Invoke-WebRequest $retryUrl -OutFile $temp -UseBasicParsing
        }
        if ((Get-FileHash -LiteralPath $temp -Algorithm SHA256).Hash -ne $d.Sha256) {
            throw "SHA-256 no coincide: $($d.FileName)"
        }
        $sig = Get-AuthenticodeSignature -LiteralPath $temp
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'Nefarius') {
            throw "Firma no valida en $($d.FileName): $($sig.Status) $($sig.SignerCertificate.Subject)"
        }
        Move-Item -LiteralPath $temp -Destination $dest -Force
        Write-Host "  $($d.FileName)"
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
    }
}
