# Descarga los instaladores de ViGEmBus y HidHide fijados en el manifiesto.
param([Parameter(Mandatory)] [string] $OutDir)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
New-Item -ItemType Directory -Force $OutDir | Out-Null

# Hashes contrastados con los manifiestos de WinGet. No consultar releases/latest.
$dependencies = Get-Content (Join-Path $PSScriptRoot 'controller-dependencies.json') -Raw | ConvertFrom-Json
foreach ($d in $dependencies) {
    $dest = Join-Path $OutDir $d.FileName
    $temp = Join-Path $OutDir ('.download-' + [Guid]::NewGuid().ToString('N') + '.exe')
    try {
        Invoke-WebRequest $d.Url -OutFile $temp -UseBasicParsing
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
