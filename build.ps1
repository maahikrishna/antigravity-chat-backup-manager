$ErrorActionPreference = "Stop"

$root = $PSScriptRoot
$srcCs = Join-Path $root "src\AntigravityBackupManager.cs"
$icoPath = Join-Path $root "src\app_icon.ico"
$distDir = Join-Path $root "dist"

if (-not (Test-Path $icoPath)) {
    & (Join-Path $root "scripts\generate_icon.ps1")
}

New-Item -ItemType Directory -Force -Path $distDir | Out-Null

$csc = Get-ChildItem "$env:WINDIR\Microsoft.NET\Framework64\v4.0*\csc.exe" -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
if (-not $csc) {
    throw "Could not locate .NET Framework 4.x csc.exe compiler."
}

$outManager = Join-Path $distDir "AntigravityBackupManager.exe"
$outSetup = Join-Path $distDir "AntigravityBackupSetup.exe"

& $csc /nologo /target:winexe /optimize+ `
    "/win32icon:$icoPath" `
    "/out:$outManager" `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:System.Runtime.Serialization.dll `
    /r:System.IO.Compression.dll `
    /r:System.IO.Compression.FileSystem.dll `
    $srcCs

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Copy-Item $outManager $outSetup -Force
Write-Host "Built:" $outManager
Write-Host "Built:" $outSetup
