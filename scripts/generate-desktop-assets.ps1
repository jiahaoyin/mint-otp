$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$assetDirectory = Join-Path $PSScriptRoot '..\src\MintOtp.Desktop\Assets'
New-Item -ItemType Directory -Path $assetDirectory -Force | Out-Null
$bitmap = New-Object System.Drawing.Bitmap 256,256
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.Clear([System.Drawing.Color]::Transparent)
$path = New-Object System.Drawing.Drawing2D.GraphicsPath
$path.AddArc(12,12,80,80,180,90)
$path.AddArc(164,12,80,80,270,90)
$path.AddArc(164,164,80,80,0,90)
$path.AddArc(12,164,80,80,90,90)
$path.CloseFigure()
$mintBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml('#9DF4CF'))
$darkBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml('#102D23'))
$graphics.FillPath($mintBrush, $path)
$font = New-Object System.Drawing.Font 'Segoe UI',162,([System.Drawing.FontStyle]::Bold),([System.Drawing.GraphicsUnit]::Pixel)
$format = New-Object System.Drawing.StringFormat
$format.Alignment = [System.Drawing.StringAlignment]::Center
$format.LineAlignment = [System.Drawing.StringAlignment]::Center
$graphics.DrawString('m',$font,$darkBrush,(New-Object System.Drawing.RectangleF 0,-17,256,256),$format)
$bitmap.Save((Join-Path $assetDirectory 'Mint.png'),[System.Drawing.Imaging.ImageFormat]::Png)
$format.Dispose()
$font.Dispose()
$darkBrush.Dispose()
$mintBrush.Dispose()
$path.Dispose()
$graphics.Dispose()
$bitmap.Dispose()
