# SPDX-License-Identifier: GPL-3.0-only
# Copyright (C) 2026 blackhker and contributors

param([Parameter(Mandatory)][string] $Source, [Parameter(Mandatory)][string] $Output)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore,WindowsBase
$document = [xml][IO.File]::ReadAllText($Source)
$names = [Xml.XmlNamespaceManager]::new($document.NameTable)
$names.AddNamespace('p', 'http://schemas.microsoft.com/winfx/2006/xaml/presentation')
$names.AddNamespace('x', 'http://schemas.microsoft.com/winfx/2006/xaml')
$mark = $document.SelectSingleNode('//p:Geometry[@x:Key="BrandMark"]', $names)
$color = $document.SelectSingleNode('//p:SolidColorBrush[@x:Key="AccentBrush"]', $names)
if ($null -eq $mark -or $null -eq $color) { throw 'Missing shared icon geometry or accent color.' }
$geometry = [Windows.Media.Geometry]::Parse($mark.InnerText)
$background = [Windows.Media.BrushConverter]::new().ConvertFromString($color.Color)
$sizes = @(16,24,32,48,64,128,256)
$images = [Collections.Generic.List[byte[]]]::new()
foreach ($size in $sizes) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $drawing = $visual.RenderOpen()
    try {
        $drawing.DrawRoundedRectangle($background, $null, [Windows.Rect]::new(0,0,$size,$size), $size*.27, $size*.27)
        $bounds = $geometry.Bounds
        $scale = $size*.62 / [Math]::Max($bounds.Width, $bounds.Height)
        $shape = $geometry.Clone()
        $matrix = [Windows.Media.Matrix]::new($scale,0,0,$scale,
            ($size-$bounds.Width*$scale)/2-$bounds.X*$scale,
            ($size-$bounds.Height*$scale)/2-$bounds.Y*$scale)
        $shape.Transform = [Windows.Media.MatrixTransform]::new($matrix)
        $pen = [Windows.Media.Pen]::new([Windows.Media.Brushes]::White, [Math]::Max(1,$size*.05))
        $pen.StartLineCap = $pen.EndLineCap = [Windows.Media.PenLineCap]::Round
        $pen.LineJoin = [Windows.Media.PenLineJoin]::Round
        $drawing.DrawGeometry($null, $pen, $shape)
    } finally { $drawing.Close() }
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size,$size,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $png = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $png.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $memory = [IO.MemoryStream]::new()
    try { $png.Save($memory); $images.Add($memory.ToArray()) } finally { $memory.Dispose() }
}
$stream = [IO.File]::Create($Output)
$writer = [IO.BinaryWriter]::new($stream)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16*$sizes.Count
    for ($i=0; $i -lt $sizes.Count; $i++) {
        $writer.Write([byte]($sizes[$i]%256)); $writer.Write([byte]($sizes[$i]%256))
        $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$images[$i].Length); $writer.Write([uint32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($png in $images) { $writer.Write([byte[]]$png) }
} finally { $writer.Dispose(); $stream.Dispose() }
