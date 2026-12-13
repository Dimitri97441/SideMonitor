# Compile SideMonitor.exe avec le compilateur C# intégré à Windows.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $out | Out-Null

# --- Icône (PNG intégrés dans un .ico : 16, 32, 48, 256 px)
Add-Type -AssemblyName System.Drawing
function New-IconPng([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $r = [math]::Max(2, $s * 0.2)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $w = $s - 1
    $path.AddArc(0, 0, $r * 2, $r * 2, 180, 90); $path.AddArc($w - $r * 2, 0, $r * 2, $r * 2, 270, 90)
    $path.AddArc($w - $r * 2, $w - $r * 2, $r * 2, $r * 2, 0, 90); $path.AddArc(0, $w - $r * 2, $r * 2, $r * 2, 90, 90)
    $path.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 22, 27, 34))), $path)
    $cols = @([System.Drawing.Color]::FromArgb(255, 79, 195, 247), [System.Drawing.Color]::FromArgb(255, 79, 195, 247), [System.Drawing.Color]::FromArgb(255, 255, 183, 77))
    $hs = @(0.45, 0.68, 0.32)
    $bw = $s * 0.16; $gap = $s * 0.1; $x = ($s - (3 * $bw + 2 * $gap)) / 2; $base = $s * 0.8
    for ($i = 0; $i -lt 3; $i++) {
        $h = $s * $hs[$i]
        $g.FillRectangle((New-Object System.Drawing.SolidBrush $cols[$i]), [single]($x + $i * ($bw + $gap)), [single]($base - $h), [single]$bw, [single]$h)
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    return ,$ms.ToArray()
}
$sizes = 16, 32, 48, 256
$pngs = $sizes | ForEach-Object { ,(New-IconPng $_) }
$ico = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $ico
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $d = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $bw.Write([byte]$d); $bw.Write([byte]$d); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$pngs[$i].Length); $bw.Write([UInt32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Flush()
$icoPath = Join-Path $root 'src\SideMonitor.ico'
[IO.File]::WriteAllBytes($icoPath, $ico.ToArray())

# --- Compilation
$fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$refs = @("$fw\WPF\PresentationFramework.dll", "$fw\WPF\PresentationCore.dll", "$fw\WPF\WindowsBase.dll",
          "$fw\System.Xaml.dll", "$fw\System.Windows.Forms.dll", "$fw\System.Drawing.dll",
          "$fw\System.Management.dll", "$fw\System.Core.dll") | ForEach-Object { "/r:$_" }
& "$fw\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
    "/win32icon:$icoPath" "/out:$out\SideMonitor.exe" @refs (Join-Path $root 'src\SideMonitor.cs') (Join-Path $root 'src\WinGpu.cs')
if ($LASTEXITCODE -ne 0) { throw "Échec de la compilation" }
"Compilé : $out\SideMonitor.exe"

# --- Installateur autonome (contient SideMonitor.exe)
& "$fw\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 `
    "/win32icon:$icoPath" "/out:$out\SideMonitor-Setup.exe" `
    "/resource:$out\SideMonitor.exe,SideMonitor.exe" `
    "/r:$fw\System.Windows.Forms.dll" "/r:$fw\System.Drawing.dll" "/r:$fw\System.Core.dll" "/r:$fw\Microsoft.CSharp.dll" `
    (Join-Path $root 'src\Setup.cs')
if ($LASTEXITCODE -ne 0) { throw "Échec de la compilation de l'installateur" }
"Compilé : $out\SideMonitor-Setup.exe"
