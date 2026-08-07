[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"

$projectDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
$sourcePaths = @(
    (Join-Path $projectDirectory "SerialMonitor.cs"),
    (Join-Path $projectDirectory "RemoteMonitorService.cs")
)
$manifestPath = Join-Path $projectDirectory "app.manifest"
$logoSvgPath = Join-Path $projectDirectory "LOGO_KOTL.svg"
$logoPngPath = Join-Path $projectDirectory "LOGO_KOTL.png"
$outputDirectory = Join-Path $projectDirectory "dist"
$outputPath = Join-Path $outputDirectory "ESP32 Monitor.exe"
$compilerPath = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path -LiteralPath $compilerPath)) {
    $compilerPath = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
}

if (-not (Test-Path -LiteralPath $compilerPath)) {
    throw "Nie znaleziono kompilatora C# dostarczanego z Windows."
}

if (-not (Test-Path -LiteralPath $logoSvgPath)) {
    throw "Nie znaleziono pliku LOGO_KOTL.svg."
}

$logoNeedsRendering = -not (Test-Path -LiteralPath $logoPngPath)
if (-not $logoNeedsRendering) {
    $logoNeedsRendering = (Get-Item -LiteralPath $logoSvgPath).LastWriteTimeUtc -gt
        (Get-Item -LiteralPath $logoPngPath).LastWriteTimeUtc
}

if ($logoNeedsRendering) {
    $edgeCandidates = @(
        (Join-Path ${env:ProgramFiles(x86)} "Microsoft\Edge\Application\msedge.exe"),
        (Join-Path $env:ProgramFiles "Microsoft\Edge\Application\msedge.exe"),
        (Join-Path $env:LOCALAPPDATA "Microsoft\Edge\Application\msedge.exe")
    )
    $edgePath = $edgeCandidates | Where-Object {
        -not [String]::IsNullOrWhiteSpace($_) -and (Test-Path -LiteralPath $_)
    } | Select-Object -First 1

    if ([String]::IsNullOrWhiteSpace($edgePath)) {
        throw "Nie znaleziono Microsoft Edge potrzebnego do przygotowania logo."
    }

    $logoUri = [Uri]::new($logoSvgPath).AbsoluteUri
    $edgeArguments = @(
        "--headless",
        "--disable-gpu",
        "--hide-scrollbars",
        "--default-background-color=00000000",
        "--force-device-scale-factor=2",
        "--screenshot=$logoPngPath",
        "--window-size=265,265",
        $logoUri
    )
    $edgeProcess = Start-Process `
        -FilePath $edgePath `
        -ArgumentList $edgeArguments `
        -PassThru `
        -WindowStyle Hidden

    if (-not $edgeProcess.WaitForExit(20000)) {
        Stop-Process -Id $edgeProcess.Id
        throw "Przekroczono czas przygotowania logo."
    }

    if (-not (Test-Path -LiteralPath $logoPngPath)) {
        throw "Nie udało się przygotować logo."
    }
}

if (-not (Test-Path -LiteralPath $outputDirectory)) {
    New-Item -Path $outputDirectory -ItemType Directory | Out-Null
}

& $compilerPath `
    /nologo `
    /target:winexe `
    /optimize+ `
    /platform:anycpu `
    /win32manifest:"$manifestPath" `
    /resource:"$logoPngPath",KotlLogo `
    /out:"$outputPath" `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Drawing.dll `
    /reference:System.Net.Http.dll `
    /reference:System.Windows.Forms.dll `
    $sourcePaths

if ($LASTEXITCODE -ne 0) {
    throw "Kompilacja nie powiodła się."
}

Write-Host "Gotowe: $outputPath"
