# Builds WifiOverlay.exe from WifiOverlay.cs with the C# compiler that ships with Windows.
#   -Out  : where to put the program (default: next to this script)
#   -Extra: extra source file, used for the self-test build
param([string]$Out = (Join-Path $PSScriptRoot 'WifiOverlay.exe'), [string]$Extra = '', [string]$Define = '')

$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'

# program icon: a green dot, stored as a PNG inside an .ico
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap 256, 256
$g = [System.Drawing.Graphics]::FromImage($bmp); $g.SmoothingMode = 'AntiAlias'
$g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(23, 27, 33))), 4, 4, 248, 248)
$g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(76, 195, 94))), 56, 56, 144, 144)
$g.Dispose()
$ms = New-Object System.IO.MemoryStream; $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose(); $png = $ms.ToArray()
$ico = Join-Path ([System.IO.Path]::GetTempPath()) "wifi-overlay-$PID.ico"
$bw = New-Object System.IO.BinaryWriter ([System.IO.File]::Create($ico))
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]1)
$bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$png.Length); $bw.Write([uint32]22)
$bw.Write($png); $bw.Close()

$refs = 'PresentationFramework', 'PresentationCore', 'WindowsBase' | ForEach-Object { "/r:$fw\WPF\$_.dll" }
$refs += 'System', 'System.Core', 'System.Xaml', 'System.Drawing', 'System.Windows.Forms', 'System.Web.Extensions' | ForEach-Object { "/r:$fw\$_.dll" }
$opts = @('/nologo', '/target:winexe', '/optimize+', '/platform:x64', "/win32icon:$ico", "/out:$Out")
if ($Extra) { $opts += '/define:SELFTEST' }; if ($Define) { $opts += "/define:$Define" }
$src = @((Join-Path $PSScriptRoot 'WifiOverlay.cs'), (Join-Path $PSScriptRoot 'Updater.cs')); if ($Extra) { $src += $Extra }
& "$fw\csc.exe" $opts $refs $src
$code = $LASTEXITCODE
Remove-Item $ico
if ($code -eq 0) { "Built $Out" } else { "Build failed ($code)" }
exit $code
