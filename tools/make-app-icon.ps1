# Regenerates src/Damn/app.ico (the exe icon) from the same drawing the tray uses
# (Damn.UI.IconFactory.Render), so both always look the same.
#
# Run from Windows PowerShell 5.1 (it runs on .NET Framework, like damn.exe) after a build:
#   dotnet build -c Release
#   powershell -ExecutionPolicy Bypass -File tools\make-app-icon.ps1
# then rebuild so the new icon is embedded.

param(
    [string]$Exe = (Join-Path $PSScriptRoot '..\src\Damn\bin\Release\net48\damn.exe'),
    [string]$Out = (Join-Path $PSScriptRoot '..\src\Damn\app.ico')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$asm = [System.Reflection.Assembly]::LoadFrom((Resolve-Path $Exe))
$factory = $asm.GetType('Damn.UI.IconFactory')

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($s in $sizes) {
    $bmp = $factory::Render($s, $false)
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}

# ICO file: ICONDIR, one ICONDIRENTRY per image, then the PNG payloads.
$fs = [System.IO.File]::Create([System.IO.Path]::GetFullPath($Out))
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim)
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Close()
Write-Host "Wrote $Out ($($sizes -join ', ') px)"
