[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"

$projectDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
$sourcePath = Join-Path $projectDirectory "SerialMonitor.cs"
$manifestPath = Join-Path $projectDirectory "app.manifest"
$outputDirectory = Join-Path $projectDirectory "dist"
$outputPath = Join-Path $outputDirectory "ESP32 Monitor.exe"
$compilerPath = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path -LiteralPath $compilerPath)) {
    $compilerPath = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
}

if (-not (Test-Path -LiteralPath $compilerPath)) {
    throw "Nie znaleziono kompilatora C# dostarczanego z Windows."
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
    /out:"$outputPath" `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Drawing.dll `
    /reference:System.Windows.Forms.dll `
    "$sourcePath"

if ($LASTEXITCODE -ne 0) {
    throw "Kompilacja nie powiodła się."
}

Write-Host "Gotowe: $outputPath"
