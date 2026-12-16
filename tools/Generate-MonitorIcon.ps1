$ErrorActionPreference = 'Stop'

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$assetDir = Join-Path $repoRoot 'src\Monitor.App\Assets'
New-Item -ItemType Directory -Path $assetDir -Force | Out-Null

# 已批准的大小两套折带 SVG 对应不同 PNG 帧。按原生像素尺寸打包，不将大图缩成托盘图。
function Write-Ico([string[]]$pngPaths, [string]$icoPath) {
    $images = @()
    foreach ($pngPath in $pngPaths) {
        $bytes = [System.IO.File]::ReadAllBytes($pngPath)
        $name = [System.IO.Path]::GetFileNameWithoutExtension($pngPath)
        $size = [int]($name -replace '[^0-9]', '')
        $images += [pscustomobject]@{ Size = $size; Bytes = $bytes }
    }

    $stream = [System.IO.File]::Create($icoPath)
    $writer = New-Object System.IO.BinaryWriter($stream)
    $writer.Write([UInt16]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]$images.Count)

    $offset = 6 + (16 * $images.Count)
    foreach ($image in $images) {
        $entrySize = if ($image.Size -ge 256) { 0 } else { $image.Size }
        $writer.Write([byte]$entrySize)
        $writer.Write([byte]$entrySize)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([UInt16]1)
        $writer.Write([UInt16]32)
        $writer.Write([UInt32]$image.Bytes.Length)
        $writer.Write([UInt32]$offset)
        $offset += $image.Bytes.Length
    }

    foreach ($image in $images) {
        $writer.Write($image.Bytes)
    }

    $writer.Dispose()
    $stream.Dispose()
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
$pngPaths = @()
foreach ($size in $sizes) {
    $pngPath = Join-Path $assetDir ("monitor-icon-{0}.png" -f $size)
    $pngPaths += $pngPath
}

Copy-Item -LiteralPath (Join-Path $assetDir 'monitor-icon-256.png') -Destination (Join-Path $assetDir 'monitor-icon.png') -Force
Write-Ico $pngPaths (Join-Path $assetDir 'monitor-icon.ico')

Write-Output "Generated icon assets in $assetDir"
