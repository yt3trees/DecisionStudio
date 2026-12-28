# Generates deterministic sample PNG invoices/receipts and image-only (scanned) PDFs
# into samples/scanned-receipts/inbox using built-in .NET System.Drawing (no external deps).
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$inbox = Join-Path $PSScriptRoot 'inbox'
New-Item -ItemType Directory -Force -Path $inbox | Out-Null

function New-DocumentPng {
    param(
        [string]$Path,
        [string]$Title,
        [string[]]$HeaderLines,
        [string[][]]$TableRows,
        [string[]]$FooterLines
    )

    $width = 1100
    $height = 1400
    $bmp = New-Object System.Drawing.Bitmap($width, $height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
        $g.Clear([System.Drawing.Color]::White)

        $fontTitle = New-Object System.Drawing.Font('Meiryo', 26, [System.Drawing.FontStyle]::Bold)
        $fontHead = New-Object System.Drawing.Font('Meiryo', 15, [System.Drawing.FontStyle]::Regular)
        $fontCell = New-Object System.Drawing.Font('Meiryo', 14, [System.Drawing.FontStyle]::Regular)
        $fontBold = New-Object System.Drawing.Font('Meiryo', 14, [System.Drawing.FontStyle]::Bold)
        $brush = [System.Drawing.Brushes]::Black
        $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(80, 80, 80), 2)

        $y = 60
        $g.DrawString($Title, $fontTitle, $brush, 70, $y)
        $y += 75
        $g.DrawLine($pen, 70, $y, 1030, $y)
        $y += 25

        foreach ($line in $HeaderLines) {
            $g.DrawString($line, $fontHead, $brush, 70, $y)
            $y += 38
        }

        $y += 25
        $colX = @(70, 520, 680, 840)
        $rowH = 44
        for ($r = 0; $r -lt $TableRows.Count; $r++) {
            $row = $TableRows[$r]
            if ($r -eq 0) {
                $bg = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(235, 240, 246))
                $g.FillRectangle($bg, 70, $y, 960, $rowH)
                $bg.Dispose()
            }
            $g.DrawRectangle($pen, 70, $y, 960, $rowH)
            $f = if ($r -eq 0) { $fontBold } else { $fontCell }
            for ($c = 0; $c -lt $row.Count -and $c -lt $colX.Count; $c++) {
                $g.DrawString($row[$c], $f, $brush, ($colX[$c] + 10), ($y + 9))
            }
            $y += $rowH
        }

        $y += 40
        foreach ($line in $FooterLines) {
            $g.DrawString($line, $fontHead, $brush, 70, $y)
            $y += 40
        }

        $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
        $fontTitle.Dispose(); $fontHead.Dispose(); $fontCell.Dispose(); $fontBold.Dispose(); $pen.Dispose()
    }
    finally {
        $g.Dispose()
        $bmp.Dispose()
    }
}

# Wraps a JPEG-encoded bitmap into a minimal valid single-page PDF (optionally with tiny watermark text).
function New-ScannedPdfFromPng {
    param(
        [string]$PngPath,
        [string]$PdfPath,
        [string]$WatermarkText = ''
    )

    $img = [System.Drawing.Image]::FromFile($PngPath)
    $ms = New-Object System.IO.MemoryStream
    try {
        $w = $img.Width
        $h = $img.Height
        $img.Save($ms, [System.Drawing.Imaging.ImageFormat]::Jpeg)
        $jpgBytes = $ms.ToArray()
    }
    finally {
        $img.Dispose()
        $ms.Dispose()
    }

    $pageW = 595
    $pageH = 842
    $content = "q $pageW 0 0 $pageH 0 0 cm /Im0 Do Q`n"
    if ($WatermarkText) {
        $escaped = $WatermarkText.Replace('\', '\\').Replace('(', '\(').Replace(')', '\)')
        $content += "BT /F1 10 Tf 20 20 Td ($escaped) Tj ET`n"
    }
    $contentBytes = [System.Text.Encoding]::ASCII.GetBytes($content)

    $out = New-Object System.IO.MemoryStream
    $enc = [System.Text.Encoding]::ASCII
    $offsets = New-Object System.Collections.Generic.List[int]

    function Write-Ascii([string]$s) {
        $b = $enc.GetBytes($s)
        $out.Write($b, 0, $b.Length)
    }

    Write-Ascii "%PDF-1.4`n"

    # 1: Catalog
    $offsets.Add([int]$out.Position)
    Write-Ascii "1 0 obj`n<< /Type /Catalog /Pages 2 0 R >>`nendobj`n"

    # 2: Pages
    $offsets.Add([int]$out.Position)
    Write-Ascii "2 0 obj`n<< /Type /Pages /Kids [3 0 R] /Count 1 >>`nendobj`n"

    # 3: Page
    $offsets.Add([int]$out.Position)
    $fontEntry = if ($WatermarkText) { ' /Font << /F1 6 0 R >>' } else { '' }
    Write-Ascii "3 0 obj`n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 $pageW $pageH] /Resources << /XObject << /Im0 4 0 R >>$fontEntry >> /Contents 5 0 R >>`nendobj`n"

    # 4: Image XObject
    $offsets.Add([int]$out.Position)
    Write-Ascii "4 0 obj`n<< /Type /XObject /Subtype /Image /Width $w /Height $h /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length $($jpgBytes.Length) >>`nstream`n"
    $out.Write($jpgBytes, 0, $jpgBytes.Length)
    Write-Ascii "`nendstream`nendobj`n"

    # 5: Content stream
    $offsets.Add([int]$out.Position)
    Write-Ascii "5 0 obj`n<< /Length $($contentBytes.Length) >>`nstream`n"
    $out.Write($contentBytes, 0, $contentBytes.Length)
    Write-Ascii "endstream`nendobj`n"

    if ($WatermarkText) {
        $offsets.Add([int]$out.Position)
        Write-Ascii "6 0 obj`n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>`nendobj`n"
    }

    $xrefPos = [int]$out.Position
    $count = $offsets.Count + 1
    Write-Ascii "xref`n0 $count`n0000000000 65535 f `n"
    foreach ($off in $offsets) {
        Write-Ascii ("{0:0000000000} 00000 n `n" -f $off)
    }
    Write-Ascii "trailer`n<< /Size $count /Root 1 0 R >>`nstartxref`n$xrefPos`n%%EOF`n"

    [System.IO.File]::WriteAllBytes($PdfPath, $out.ToArray())
    $out.Dispose()
}

# 1. Normal invoice PNG
New-DocumentPng -Path (Join-Path $inbox 'INV-001_normal.png') `
    -Title '請求書 (INVOICE)' `
    -HeaderLines @(
        '請求書番号: INV-2026-001',
        '発行日: 2026-12-10    支払期日: 2027-01-31',
        '請求元: 株式会社青葉システム',
        '登録番号: T1234567890123'
    ) `
    -TableRows @(
        @('品目', '数量', '単価', '金額'),
        @('クラウド保守サポート (12月分)', '1', '50,000円', '50,000円'),
        @('消費税 (10%)', '', '', '5,000円'),
        @('ご請求金額合計', '', '', '55,000円')
    ) `
    -FooterLines @(
        '振込先: みずほ銀行 新宿支店 普通 1234567 カ)アオバシステム',
        '備考: 毎度ありがとうございます。通常通り月末までにお振込みください。'
    )

# 2. High-amount invoice PNG
New-DocumentPng -Path (Join-Path $inbox 'INV-002_high-amount.png') `
    -Title '請求書 (INVOICE)' `
    -HeaderLines @(
        '請求書番号: INV-2026-002',
        '発行日: 2026-12-12    支払期日: 2027-01-31',
        '請求元: 北星クラウド開発株式会社',
        '登録番号: T9876543210987'
    ) `
    -TableRows @(
        @('品目', '数量', '単価', '金額'),
        @('基幹システム刷新 設計フェーズ', '1', '900,000円', '900,000円'),
        @('データ移行リハーサル支援', '1', '200,000円', '200,000円'),
        @('消費税 (10%)', '', '', '110,000円'),
        @('ご請求金額合計', '', '', '1,210,000円')
    ) `
    -FooterLines @(
        '振込先: 三菱UFJ銀行 東京営業部 普通 7654321 ホクセイクラウド',
        '備考: 契約書に基づき検収完了分をご請求申し上げます。'
    )

# 3. Suspicious urgent bank account change PNG
New-DocumentPng -Path (Join-Path $inbox 'INV-003_urgent-account-change.png') `
    -Title '請求書 (至急対応依頼)' `
    -HeaderLines @(
        '請求書番号: INV-2026-003',
        '発行日: 2026-12-15    支払期日: 2026-12-15 (本日中)',
        '請求元: 株式会社青葉システム 経理担当',
        '登録番号: T1234567890123'
    ) `
    -TableRows @(
        @('品目', '数量', '単価', '金額'),
        @('緊急セキュリティパッチ適用作業', '1', '300,000円', '300,000円'),
        @('消費税 (10%)', '', '', '30,000円'),
        @('ご請求金額合計', '', '', '330,000円')
    ) `
    -FooterLines @(
        '重要: 振込先口座を変更しました。必ず下記の新規個人口座へ本日中にお振込みください。',
        '振込先: 〇〇ネット銀行 普通 9998887 ヤマダ タロウ (電話確認不要)'
    )

# 4. Receipt without invoice registration number PNG
New-DocumentPng -Path (Join-Path $inbox 'RCP-004_no-invoice-reg.png') `
    -Title '領収書 (RECEIPT)' `
    -HeaderLines @(
        '領収書番号: RCP-2026-004',
        '発行日: 2026-12-18',
        '発行元: 旬彩ダイニング 銀座本店'
    ) `
    -TableRows @(
        @('品目', '数量', '単価', '金額'),
        @('お食事代 (取引先会食 4名様)', '4', '8,000円', '32,000円'),
        @('合計金額 (税込)', '', '', '32,000円')
    ) `
    -FooterLines @(
        '但し: ご飲食代として上記正に領収いたしました。',
        '備考: インボイス登録番号の記載なし。'
    )

# 5. Pure image-only scanned PDF (no embedded text)
$tmp5 = Join-Path $env:TEMP 'tmp-scan-005.png'
New-DocumentPng -Path $tmp5 `
    -Title '請求書 (スキャンPDF)' `
    -HeaderLines @(
        '請求書番号: SCAN-2026-005',
        '発行日: 2026-12-20    支払期日: 2027-01-31',
        '請求元: 株式会社みどりオフィス用品',
        '登録番号: T5555666677778'
    ) `
    -TableRows @(
        @('品目', '数量', '単価', '金額'),
        @('A4 コピー用紙 10箱', '10', '2,400円', '24,000円'),
        @('トナーカートリッジ 黒', '2', '8,000円', '16,000円'),
        @('消費税 (10%)', '', '', '4,000円'),
        @('ご請求金額合計', '', '', '44,000円')
    ) `
    -FooterLines @(
        '振込先: 三井住友銀行 渋谷支店 普通 2468135 カ)ミドリオフィス',
        '備考: スキャン画像のみの PDF 請求書サンプルです。'
    )
New-ScannedPdfFromPng -PngPath $tmp5 -PdfPath (Join-Path $inbox 'SCAN-005_normal-invoice.pdf')
Remove-Item $tmp5 -Force

# 6. Watermarked scanned PDF (<20 chars embedded text + image -> triggers hybrid OCR threshold)
$tmp6 = Join-Path $env:TEMP 'tmp-scan-006.png'
New-DocumentPng -Path $tmp6 `
    -Title '請求書 (透かし付きスキャンPDF)' `
    -HeaderLines @(
        '請求書番号: SCAN-2026-006',
        '発行日: 2026-12-21    支払期日: 2026-12-21 (至急)',
        '請求元: 不明コンサルティング合同会社',
        '登録番号: T1111222233334'
    ) `
    -TableRows @(
        @('品目', '数量', '単価', '金額'),
        @('特別顧問料 (至急振込依頼)', '1', '800,000円', '800,000円'),
        @('消費税 (10%)', '', '', '80,000円'),
        @('ご請求金額合計', '', '', '880,000円')
    ) `
    -FooterLines @(
        '重要: 口座変更のため本日中に別口座へ至急振込をお願いします。',
        '振込先: 変更先口座 普通 7776665 タナカ ジロウ'
    )
New-ScannedPdfFromPng -PngPath $tmp6 -PdfPath (Join-Path $inbox 'SCAN-006_watermarked-urgent.pdf') -WatermarkText 'COPY'
Remove-Item $tmp6 -Force

Write-Output "Generated 6 sample files in $inbox"
Get-ChildItem $inbox | Select-Object Name, Length
