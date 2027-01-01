# Compila dist/AutoWarp.exe (tray app .NET Framework 4.x, sem dependências externas).
# Uso: powershell -ExecutionPolicy Bypass -File exe\build.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $outDir | Out-Null

$icon = Join-Path $root 'assets\autowarp.ico'
$manifest = Join-Path $PSScriptRoot 'app.manifest'
$src = @(
    (Join-Path $PSScriptRoot 'AutowarpTray.cs'),
    (Join-Path $PSScriptRoot 'LogViewer.cs'),
    (Join-Path $PSScriptRoot 'ConfigForm.cs')
)
$out = Join-Path $outDir 'AutoWarp.exe'

if (-not (Test-Path $icon)) {
    throw "Icone ausente: $icon (rode: python tools\make_icon.py)"
}

$csc = $null
$roslyn = @(
    "${env:ProgramFiles(x86)}\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\Roslyn\csc.exe",
    "${env:ProgramFiles}\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\Roslyn\csc.exe"
)
foreach ($pattern in $roslyn) {
    $hit = Get-ChildItem $pattern -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($hit) { $csc = $hit.FullName; break }
}
if (-not $csc) {
    $fw = "${env:WINDIR}\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if (Test-Path $fw) { $csc = $fw }
}
if (-not $csc) { throw 'csc.exe nao encontrado (instale o .NET Framework 4.x ou o Visual Studio Build Tools)' }

$refDir = "${env:WINDIR}\Microsoft.NET\Framework64\v4.0.30319"
$refs = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Net.Http.dll', 'System.Web.Extensions.dll') | ForEach-Object { "/r:" + (Join-Path $refDir $_) }
$cscArgs = @(
    '/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/debug-', '/codepage:65001',
    "/win32icon:$icon", "/win32manifest:$manifest", "/out:$out"
) + $refs + $src

Write-Host "compilador: $csc"
& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "falha na compilacao (exit $LASTEXITCODE)" }
$fi = Get-Item $out
Write-Host ("ok: {0} ({1:N1} KB)" -f $fi.FullName, ($fi.Length / 1KB))
