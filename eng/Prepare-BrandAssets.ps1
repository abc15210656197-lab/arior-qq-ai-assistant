[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$brandSource = 'D:\南大资料\【实用信息】视觉标准（校徽logo、校名等）\南京大学视觉形象规范化标准（JPEG、PNG、AI）\南京大学视觉形象规范化标准（JPEG、PNG、AI）\PNG格式\01校标.png'
$brandDirectory = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\QqAiAssistant.App\Assets\Brand'
if (-not (Test-Path -LiteralPath $brandSource -PathType Leaf)) {
    throw '南京大学原始校徽文件未找到。'
}
New-Item -ItemType Directory -Path $brandDirectory -Force | Out-Null
$brandCopy = Join-Path $brandDirectory 'nju-emblem.png'
if (Test-Path -LiteralPath $brandCopy) {
    if ((Get-FileHash -LiteralPath $brandCopy).Hash -ne (Get-FileHash -LiteralPath $brandSource).Hash) {
        throw '现有品牌资产与原始校徽不同，拒绝覆盖。'
    }
}
else {
    Copy-Item -LiteralPath $brandSource -Destination $brandCopy
}

# Packaging an existing logo into ICO preserves the emblem's proportions.
Add-Type -AssemblyName System.Drawing
$sourceImage = [Drawing.Image]::FromFile($brandCopy)
$canvas = [Drawing.Bitmap]::new(256, 256)
$graphics = [Drawing.Graphics]::FromImage($canvas)
$pngStream = [IO.MemoryStream]::new()
try {
    $graphics.Clear([Drawing.Color]::Transparent)
    $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $scale = 224.0 / [Math]::Max($sourceImage.Width, $sourceImage.Height)
    $width = [int]($sourceImage.Width * $scale)
    $height = [int]($sourceImage.Height * $scale)
    $graphics.DrawImage($sourceImage, [int]((256 - $width) / 2), [int]((256 - $height) / 2), $width, $height)
    $canvas.Save($pngStream, [Drawing.Imaging.ImageFormat]::Png)
    $pngBytes = $pngStream.ToArray()
    $iconPath = Join-Path $brandDirectory 'nju-app.ico'
    $iconStream = [IO.File]::Create($iconPath)
    $writer = [IO.BinaryWriter]::new($iconStream)
    try {
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]1)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$pngBytes.Length)
        $writer.Write([uint32]22)
        $writer.Write($pngBytes)
    }
    finally { $writer.Dispose(); $iconStream.Dispose() }
}
finally {
    $pngStream.Dispose()
    $graphics.Dispose()
    $canvas.Dispose()
    $sourceImage.Dispose()
}
[pscustomobject]@{ Source = $brandSource; Sha256 = (Get-FileHash -LiteralPath $brandCopy -Algorithm SHA256).Hash; Icon = $iconPath }
