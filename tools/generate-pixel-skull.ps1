Add-Type -AssemblyName System.Drawing

# Caveira pixel art 12x14 (1 pixel por célula). Escalada no app com interpolação "None".
$rows = @(
    "...WWLLMM...",
    "..MWWLLMMS..",
    ".MLWLLMMMSS.",
    "MLWWMMMMWMSS",
    "MLLMMMMMLMSS",
    "MLSGKMMGKSMS",
    "LMKKKMMKKKSS",
    "WMGKKLMGKGMW",
    ".SMMMKGMMMS.",
    ".KMLLLLLLMG.",
    ".SKGMGMKGMG.",
    ".SMWGMWKMMS.",
    "..MMSMMSMM..",
    "...SMMMMS..."
)

$palette = @{
    'W' = [System.Drawing.Color]::FromArgb(255, 0xd4, 0xd4, 0xd4)
    'L' = [System.Drawing.Color]::FromArgb(255, 0xbd, 0xbd, 0xbd)
    'M' = [System.Drawing.Color]::FromArgb(255, 0xa6, 0xa6, 0xa6)
    'S' = [System.Drawing.Color]::FromArgb(255, 0x8c, 0x8c, 0x8c)
    'G' = [System.Drawing.Color]::FromArgb(255, 0x4a, 0x4a, 0x4a)
    'K' = [System.Drawing.Color]::FromArgb(255, 0x14, 0x14, 0x14)
}

$width = $rows[0].Length
$height = $rows.Count
$bmp = New-Object System.Drawing.Bitmap $width, $height, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)

for ($y = 0; $y -lt $height; $y++) {
    for ($x = 0; $x -lt $width; $x++) {
        $c = [string]$rows[$y][$x]
        if ($palette.ContainsKey($c)) {
            $bmp.SetPixel($x, $y, $palette[$c])
        } else {
            $bmp.SetPixel($x, $y, [System.Drawing.Color]::FromArgb(0, 0, 0, 0))
        }
    }
}

$out = Join-Path $PSScriptRoot '..\Assets\PixelSkull.png'
$bmp.Save((Resolve-Path (Split-Path $out)).Path + '\PixelSkull.png', [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output "Gerado: $out ($width x $height)"
