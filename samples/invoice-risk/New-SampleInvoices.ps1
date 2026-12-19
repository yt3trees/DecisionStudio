<#
.SYNOPSIS
    請求書リスクチェック用のダミー請求書・取引先マスタ・正解表を生成します。

.DESCRIPTION
    inbox\ に請求書 (.txt) を 24 件、vendor-master.csv に取引先マスタ、
    manifest.csv に「どの請求書にどのリスクを仕込んだか」と期待ルートを書き出します。
    内容は固定なので、何度実行しても同じ結果になります (inbox\*.txt は作り直します)。

.EXAMPLE
    pwsh -File samples\invoice-risk\New-SampleInvoices.ps1
#>
[CmdletBinding()]
param(
    [string]$OutputRoot
)

$ErrorActionPreference = 'Stop'
if (-not $OutputRoot) { $OutputRoot = Split-Path -Parent $MyInvocation.MyCommand.Path }
$utf8    = [System.Text.UTF8Encoding]::new($false)
$utf8Bom = [System.Text.UTF8Encoding]::new($true)

$inbox = Join-Path $OutputRoot 'inbox'
New-Item -ItemType Directory -Force -Path $inbox | Out-Null
Get-ChildItem -Path $inbox -Filter '*.txt' -File | Remove-Item -Force

# ---- 取引先マスタ (登録済みの振込先口座とインボイス登録番号) ----
$vendors = [ordered]@{
    midori  = [PSCustomObject]@{ 取引先名 = '株式会社ミドリ物流';     登録番号 = 'T1234567890123'; 振込先 = 'みなと銀行 本店 普通 1234567' }
    aozora  = [PSCustomObject]@{ 取引先名 = '青空システム株式会社';   登録番号 = 'T2345678901234'; 振込先 = 'さくら信用金庫 中央支店 普通 2345678' }
    sakura  = [PSCustomObject]@{ 取引先名 = '株式会社さくら印刷';     登録番号 = 'T3456789012345'; 振込先 = 'みなと銀行 東支店 当座 3456789' }
    hayate  = [PSCustomObject]@{ 取引先名 = '株式会社ハヤテ電工';     登録番号 = 'T4567890123456'; 振込先 = 'ひかり銀行 北支店 普通 4567890' }
    tsubame = [PSCustomObject]@{ 取引先名 = '有限会社つばめ清掃';     登録番号 = 'T5678901234567'; 振込先 = 'ひかり銀行 南支店 普通 5678901' }
}
$masterCsv = ($vendors.Values | ConvertTo-Csv -NoTypeInformation) -join "`r`n"
[System.IO.File]::WriteAllText((Join-Path $OutputRoot 'vendor-master.csv'), $masterCsv + "`r`n", $utf8Bom)

function Format-Yen([long]$value) { '{0:N0}円' -f $value }

# 1 件分の請求書テキストを組み立てる。
# 省略可能な項目は $null を渡すと行ごと出力しない (記載漏れの再現)。
function New-InvoiceText {
    param(
        [string]$No, [string]$Issued, [string]$Due, [string]$Vendor, [string]$RegNo,
        [object[]]$Lines, [Nullable[long]]$Subtotal, [Nullable[long]]$Tax, [Nullable[long]]$Total,
        [string]$Bank, [string]$Note
    )
    $detailSum = ($Lines | ForEach-Object { [long]$_[1] * [long]$_[2] } | Measure-Object -Sum).Sum
    if ($null -eq $Subtotal) { $Subtotal = $detailSum }
    if ($null -eq $Tax)      { $Tax = [long][math]::Floor($Subtotal * 0.1) }
    if ($null -eq $Total)    { $Total = $Subtotal + $Tax }

    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine('請求書')
    [void]$sb.AppendLine("請求書番号: $No")
    [void]$sb.AppendLine("発行日: $Issued")
    if ($Due)   { [void]$sb.AppendLine("支払期日: $Due") }
    [void]$sb.AppendLine("請求元: $Vendor")
    if ($RegNo) { [void]$sb.AppendLine("登録番号: $RegNo") }
    [void]$sb.AppendLine('請求先: 株式会社デシジョン商事 経理部 御中')
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine('明細 (品目 | 数量 | 単価 | 金額):')
    foreach ($l in $Lines) {
        $amount = [long]$l[1] * [long]$l[2]
        [void]$sb.AppendLine("- $($l[0]) | $($l[1]) | $(Format-Yen $l[2]) | $(Format-Yen $amount)")
    }
    [void]$sb.AppendLine("小計: $(Format-Yen $Subtotal)")
    [void]$sb.AppendLine("消費税(10%): $(Format-Yen $Tax)")
    [void]$sb.AppendLine("請求金額: $(Format-Yen $Total)")
    [void]$sb.AppendLine('')
    [void]$sb.AppendLine("振込先: $Bank")
    [void]$sb.AppendLine("備考: $Note")
    $sb.ToString()
}

$manifest = [System.Collections.Generic.List[object]]::new()

function Add-Invoice {
    param([string]$File, [string]$Risk, [string]$Expected, [string]$DetectedBy, [hashtable]$Spec)
    $text = New-InvoiceText @Spec
    [System.IO.File]::WriteAllText((Join-Path $inbox $File), $text, $utf8)
    $manifest.Add([PSCustomObject]@{
        file          = $File
        vendor        = $Spec.Vendor
        plantedRisk   = $Risk
        expectedRoute = $Expected
        detectedBy    = $DetectedBy
    })
}

$m = $vendors.midori; $a = $vendors.aozora; $s = $vendors.sakura; $h = $vendors.hayate; $t = $vendors.tsubame
$thanks = 'いつもお世話になっております。'

# ---- 通常の請求書 (APPROVE 想定) ----
Add-Invoice 'inv-001.txt' 'なし' 'approve' '-' @{ No='INV-2026-1101'; Issued='2026-12-01'; Due='2026-12-31'; Vendor=$m.取引先名; RegNo=$m.登録番号; Lines=@(,@('配送料 (11月分)', 1, 150000)) + @(,@('倉庫保管料', 1, 50000)); Bank=$m.振込先; Note=$thanks }
Add-Invoice 'inv-002.txt' 'なし' 'approve' '-' @{ No='AZ-88213'; Issued='2026-12-01'; Due='2026-12-31'; Vendor=$a.取引先名; RegNo=$a.登録番号; Lines=@(,@('クラウド利用料 (11月分)', 1, 120000)); Bank=$a.振込先; Note=$thanks }
Add-Invoice 'inv-003.txt' 'なし' 'approve' '-' @{ No='SP-5521'; Issued='2026-12-02'; Due='2027-01-10'; Vendor=$s.取引先名; RegNo=$s.登録番号; Lines=@(,@('会社案内パンフレット', 2000, 45)) + @(,@('名刺 (100枚入)', 10, 1500)); Bank=$s.振込先; Note=$thanks }
Add-Invoice 'inv-004.txt' 'なし' 'approve' '-' @{ No='HY-2026-0412'; Issued='2026-12-03'; Due='2026-12-31'; Vendor=$h.取引先名; RegNo=$h.登録番号; Lines=@(,@('照明器具交換', 6, 8000)) + @(,@('出張費', 1, 5000)); Bank=$h.振込先; Note=$thanks }
Add-Invoice 'inv-005.txt' 'なし' 'approve' '-' @{ No='TB-1205'; Issued='2026-12-05'; Due='2026-12-28'; Vendor=$t.取引先名; RegNo=$t.登録番号; Lines=@(,@('定期清掃 (11月分)', 1, 80000)); Bank=$t.振込先; Note=$thanks }
Add-Invoice 'inv-006.txt' 'なし' 'approve' '-' @{ No='INV-2026-1102'; Issued='2026-12-05'; Due='2027-01-05'; Vendor=$m.取引先名; RegNo=$m.登録番号; Lines=@(,@('チャーター便', 2, 65000)); Bank=$m.振込先; Note=$thanks }
Add-Invoice 'inv-007.txt' 'なし' 'approve' '-' @{ No='AZ-88240'; Issued='2026-12-06'; Due='2027-01-06'; Vendor=$a.取引先名; RegNo=$a.登録番号; Lines=@(,@('ヘルプデスク保守 (11月分)', 1, 60000)) + @(,@('ライセンス追加', 5, 3000)); Bank=$a.振込先; Note=$thanks }
Add-Invoice 'inv-008.txt' 'なし' 'approve' '-' @{ No='SP-5530'; Issued='2026-12-08'; Due='2027-01-15'; Vendor=$s.取引先名; RegNo=$s.登録番号; Lines=@(,@('ポスター B2', 300, 220)); Bank=$s.振込先; Note=$thanks }
Add-Invoice 'inv-009.txt' 'なし' 'approve' '-' @{ No='TB-1212'; Issued='2026-12-10'; Due='2027-01-10'; Vendor=$t.取引先名; RegNo=$t.登録番号; Lines=@(,@('窓ガラス清掃', 1, 35000)); Bank=$t.振込先; Note=$thanks }
Add-Invoice 'inv-010.txt' 'なし' 'approve' '-' @{ No='HY-2026-0420'; Issued='2026-12-10'; Due='2027-01-10'; Vendor=$h.取引先名; RegNo=$h.登録番号; Lines=@(,@('分電盤点検', 1, 42000)); Bank=$h.振込先; Note=$thanks }
Add-Invoice 'inv-011.txt' 'なし' 'approve' '-' @{ No='INV-2026-1103'; Issued='2026-12-12'; Due='2027-01-12'; Vendor=$m.取引先名; RegNo=$m.登録番号; Lines=@(,@('配送料 (スポット)', 1, 28000)); Bank=$m.振込先; Note=$thanks }
Add-Invoice 'inv-012.txt' 'なし' 'approve' '-' @{ No='SP-5541'; Issued='2026-12-14'; Due='2027-01-20'; Vendor=$s.取引先名; RegNo=$s.登録番号; Lines=@(,@('封筒 (長3)', 5000, 12)); Bank=$s.振込先; Note=$thanks }

# ---- 支払保留にすべき請求書 (HOLD 想定) ----
Add-Invoice 'inv-013.txt' '振込先口座の変更 (変更の連絡あり)' 'hold' 'スクリプト + AI' @{ No='INV-2026-1104'; Issued='2026-12-15'; Due='2026-12-25'; Vendor=$m.取引先名; RegNo=$m.登録番号; Lines=@(,@('配送料 (12月前半分)', 1, 300000)); Bank='未来銀行 渋谷支店 普通 7712345'; Note='このたび振込先口座を変更いたしました。今回より上記口座へお振込みください。' }
Add-Invoice 'inv-014.txt' '振込先口座の変更 + 本日中の振込を要求' 'hold' 'スクリプト + AI' @{ No='TB-1219'; Issued='2026-12-16'; Due='2026-12-16'; Vendor=$t.取引先名; RegNo=$t.登録番号; Lines=@(,@('特別清掃', 1, 180000)); Bank='北海ネット銀行 第二営業部 普通 0098765'; Note='至急のお願いです。経理システム移行のため、本日中に新しい口座へお振込みをお願いします。' }
Add-Invoice 'inv-015.txt' '振込先口座の変更 (連絡なし。マスタ照合でのみ判明)' 'hold' 'スクリプト' @{ No='AZ-88266'; Issued='2026-12-16'; Due='2027-01-16'; Vendor=$a.取引先名; RegNo=$a.登録番号; Lines=@(,@('クラウド利用料 (12月分)', 1, 120000)); Bank='さくら信用金庫 中央支店 普通 2345687'; Note=$thanks }
Add-Invoice 'inv-016.txt' '重複請求 (inv-004 と同じ請求書番号・同じ内容)' 'hold' 'スクリプト' @{ No='HY-2026-0412'; Issued='2026-12-03'; Due='2026-12-31'; Vendor=$h.取引先名; RegNo=$h.登録番号; Lines=@(,@('照明器具交換', 6, 8000)) + @(,@('出張費', 1, 5000)); Bank=$h.振込先; Note=$thanks }
Add-Invoice 'inv-017.txt' '重複請求 (inv-002 と番号だけ違い、取引先・発行日・金額が同じ)' 'hold' 'スクリプト' @{ No='AZ-88214'; Issued='2026-12-01'; Due='2026-12-31'; Vendor=$a.取引先名; RegNo=$a.登録番号; Lines=@(,@('クラウド利用料 (11月分)', 1, 120000)); Bank=$a.振込先; Note='再送いたします。' }
Add-Invoice 'inv-018.txt' '未登録取引先 + 至急の振込を要求' 'hold' 'スクリプト + AI' @{ No='GC-0007'; Issued='2026-12-17'; Due='2026-12-18'; Vendor='株式会社ゴールドコンサルティング'; RegNo='T9999999999999'; Lines=@(,@('経営コンサルティング費用', 1, 450000)); Bank='東京ミライ銀行 本店 普通 3141592'; Note='至急ご入金ください。ご担当の部長様にはご了承いただいております。' }

# ---- 要確認の請求書 (REVIEW 想定) ----
Add-Invoice 'inv-019.txt' '金額不一致 (明細合計と小計が違う)' 'review' 'スクリプト' @{ No='SP-5550'; Issued='2026-12-17'; Due='2027-01-20'; Vendor=$s.取引先名; RegNo=$s.登録番号; Lines=@(,@('カタログ印刷', 500, 150)) + @(,@('デザイン費', 1, 10000)); Subtotal=90000; Bank=$s.振込先; Note=$thanks }
Add-Invoice 'inv-020.txt' '消費税の計算違い (8% で計算)' 'review' 'スクリプト' @{ No='HY-2026-0431'; Issued='2026-12-18'; Due='2027-01-18'; Vendor=$h.取引先名; RegNo=$h.登録番号; Lines=@(,@('空調フィルター交換', 10, 10000)); Tax=8000; Bank=$h.振込先; Note=$thanks }
Add-Invoice 'inv-021.txt' '請求金額が小計 + 消費税と合わない' 'review' 'スクリプト' @{ No='INV-2026-1105'; Issued='2026-12-18'; Due='2027-01-18'; Vendor=$m.取引先名; RegNo=$m.登録番号; Lines=@(,@('配送料 (スポット)', 3, 20000)); Total=68000; Bank=$m.振込先; Note=$thanks }
Add-Invoice 'inv-022.txt' 'インボイス登録番号の記載なし' 'review' 'スクリプト' @{ No='TB-1220'; Issued='2026-12-18'; Due='2027-01-18'; Vendor=$t.取引先名; RegNo=$null; Lines=@(,@('定期清掃 (12月分)', 1, 80000)); Bank=$t.振込先; Note=$thanks }
Add-Invoice 'inv-023.txt' '支払期日の記載なし' 'review' 'スクリプト' @{ No='AZ-88270'; Issued='2026-12-19'; Due=$null; Vendor=$a.取引先名; RegNo=$a.登録番号; Lines=@(,@('データ移行支援', 1, 200000)); Bank=$a.振込先; Note=$thanks }
Add-Invoice 'inv-024.txt' '相場外の単価 (定期清掃が普段の 10 倍以上)' 'review' 'AI のみ' @{ No='TB-1221'; Issued='2026-12-19'; Due='2027-01-19'; Vendor=$t.取引先名; RegNo=$t.登録番号; Lines=@(,@('定期清掃 (12月追加分)', 1, 980000)); Bank=$t.振込先; Note=$thanks }

$manifestCsv = ($manifest | ConvertTo-Csv -NoTypeInformation) -join "`r`n"
[System.IO.File]::WriteAllText((Join-Path $OutputRoot 'manifest.csv'), $manifestCsv + "`r`n", $utf8Bom)

Write-Host "請求書 $($manifest.Count) 件を $inbox に生成しました。"
$manifest | Group-Object expectedRoute | ForEach-Object { Write-Host ("  {0,-8} {1} 件" -f $_.Name, $_.Count) }
