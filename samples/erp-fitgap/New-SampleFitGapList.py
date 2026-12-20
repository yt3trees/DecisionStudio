# -*- coding: utf-8 -*-
"""ERP要件定義 Fit&Gap一覧 サンプル Excel 生成スクリプト。"""

import os
from openpyxl import Workbook
from openpyxl.styles import Alignment, Font, PatternFill

BASE_DIR = os.path.dirname(os.path.abspath(__file__))
INBOX_DIR = os.path.join(BASE_DIR, "inbox")
OUT_PATH = os.path.join(INBOX_DIR, "fitgap-list.xlsx")

HEADERS = [
    "要件ID",
    "業務領域",
    "業務プロセス",
    "要件・要望内容",
    "FitGap区分",
    "希望対応方式",
    "発生頻度",
    "法制度・監査要件",
    "Gap理由・業務上の必要性",
    "標準代替の検討結果",
]

ROWS = [
    # 1-2: 機械チェック pushback (missingJustification)
    [
        "FG-001",
        "販売",
        "受注入力",
        "受注入力画面に得意先ごとの前回注文履歴を自動ポップアップ表示する",
        "Gap",
        "アドオン開発",
        "日次",
        "なし",
        "",
        "未検討",
    ],
    [
        "FG-002",
        "購買",
        "発注承認",
        "発注金額に応じて社長室チャットへ即時通知する独自連携を作成する",
        "Gap",
        "アドオン開発",
        "週次",
        "なし",
        "承認漏れを防ぎ、発注リードタイムを短縮したいという現場の意向があるため。",
        "なし",
    ],
    # 3-4: 機械チェック pushback (lowFrequencyAddon)
    [
        "FG-003",
        "会計",
        "決算整理",
        "期末の棚卸評価損を部門別Excel様式へ自動レイアウト出力する帳票を作成する",
        "Gap",
        "アドオン開発",
        "年1回",
        "なし",
        "期末決算時に経理担当者が3名で手作業集計しており、転記ミス防止と工数削減を図りたいため。",
        "標準の試算表CSV出力後にExcelピボットで作成可能だが、毎回フォーマット調整が必要となる。",
    ],
    [
        "FG-004",
        "在庫",
        "棚卸集計",
        "月次棚卸の差異理由コードを専用PDFフォーマットで部門長向けに自動配信する",
        "Gap",
        "アドオン開発",
        "月1回",
        "なし",
        "倉庫責任者が紙ベースで回覧確認しているため、専用帳票として自動配信できるようにしたい。",
        "標準の棚卸差異表レポートを画面でPDF保存してメール送付する運用も検討したが、自動化を希望。",
    ],
    # 5-6: AI判定 pushback (現行踏襲バイアス)
    [
        "FG-005",
        "販売",
        "受注画面",
        "旧AS/400現行画面と同じFキー配置・画面色・1画面全項目入力の受注専用画面を新規開発する",
        "Gap",
        "アドオン開発",
        "日次",
        "なし",
        "現行画面の操作に現場が慣れており、同じFキー配置でないと入力エラーが多発し本番業務の停止やデータ消失につながると主張されている。",
        "標準画面のタブ構成も試したが、慣れへの固執が強く代替不可として専用画面の開発が挙げられている。",
    ],
    [
        "FG-006",
        "購買",
        "注文書発行",
        "社内専用の注文書について1ミリ単位で現行と同じ帳票罫線と押印欄を再現した専用帳票を開発する",
        "Gap",
        "アドオン開発",
        "日次",
        "なし",
        "現行帳票とレイアウトが異なると取引先で誤認エラーが発生し本番の発注停止につながる恐れがあるため、既存と完全一致させたい。",
        "標準の注文書テンプレートへ項目を追加する案を提示したが、罫線や配置の違いが受け入れられず見送り。",
    ],
    # 7-8: AI判定 review (境界線: PMO・業務再ヒアリング)
    [
        "FG-007",
        "販売",
        "リベート精算",
        "得意先ランクと累計数量に応じた段階的リベート単価変更と遡及精算ロジックを組み込む",
        "Gap",
        "アドオン開発",
        "月次",
        "なし",
        "主要得意先との商習慣で四半期ごとの単価変更と条件見直しが多く、手作業での精算計算だと漏れや遅延が懸念される。",
        "標準の価格マスタとクレジットメモ運用での代替を検証中だが、例外条件の組合せが多く作業負荷の定量比較が未完了。",
    ],
    [
        "FG-008",
        "購買",
        "購買稟議承認",
        "金額・品目区分・部門予算残高の3軸で承認ルートと承認権限を動的に切り替える機能を追加する",
        "Gap",
        "アドオン開発",
        "週次",
        "内部統制上確認中",
        "購買統制強化のため、年度途中の組織異動に伴う権限変更や例外ルート作業を柔軟に制御できるようにしたい。",
        "標準ワークフローの金額条件設定で8割はカバー可能だが、予算残高連動部分の運用カバー可否を再精査する必要がある。",
    ],
    # 9-11: accept (標準Fit / 運用対応 / 法定要件・高頻度Gap)
    [
        "FG-009",
        "販売",
        "請求書発行",
        "適格請求書(インボイス制度)対応の標準請求書レイアウトで適格番号と税率別内訳を一覧表示する",
        "標準Fit",
        "標準設定",
        "日次",
        "インボイス制度",
        "法定の請求書記載事項を満たしつつ、標準機能のテンプレート設定のみで運用できるため。",
        "標準請求書テンプレートで全必須項目の印字とPDF参照が可能であることを検証済み。",
    ],
    [
        "FG-010",
        "在庫",
        "在庫照会",
        "倉庫別の滞留在庫日数と適正在庫割れ品目を週次で一覧参照し、発注計画へ活用したいという要望",
        "運用対応",
        "運用工夫・BI",
        "週次",
        "なし",
        "現場での発注判断を迅速化するため、標準在庫データの一覧参照とBI可視化で対応可能と判断した。",
        "標準の在庫照会画面からのデータ出力とBIダッシュボード参照で全要望を充足することを確認済み。",
    ],
    [
        "FG-011",
        "会計",
        "債権消込",
        "インボイス制度および電子帳簿保存法に準拠した月3万件規模の入金データ自動消込・証憑参照連携を構築する",
        "Gap",
        "アドオン開発",
        "日次",
        "電帳法・インボイス制度",
        "法定保存要件と月3万件規模の取引量により、手作業消込では月次締めに間に合わず証憑一覧との紐付けも維持できないため。",
        "標準の銀行データ取込機能とCSV一括消込を検証したが、複数請求合算と証憑タイムスタンプ連携に非対応であることを確認済み。",
    ],
]


def main() -> None:
    os.makedirs(INBOX_DIR, exist_ok=True)
    wb = Workbook()
    ws = wb.active
    ws.title = "FitGap一覧"

    header_fill = PatternFill("solid", fgColor="1F4E78")
    header_font = Font(name="Yu Gothic UI", size=10, bold=True, color="FFFFFF")
    body_font = Font(name="Yu Gothic UI", size=9.5)
    body_align = Alignment(vertical="top", wrap_text=True)

    for col_idx, header in enumerate(HEADERS, start=1):
        cell = ws.cell(row=1, column=col_idx, value=header)
        cell.fill = header_fill
        cell.font = header_font
        cell.alignment = Alignment(horizontal="center", vertical="center", wrap_text=True)

    for row_idx, row_values in enumerate(ROWS, start=2):
        for col_idx, val in enumerate(row_values, start=1):
            cell = ws.cell(row=row_idx, column=col_idx, value=val)
            cell.font = body_font
            cell.alignment = body_align

    widths = [10, 10, 14, 40, 12, 14, 10, 18, 42, 42]
    for col_idx, width in enumerate(widths, start=1):
        ws.column_dimensions[ws.cell(row=1, column=col_idx).column_letter].width = width

    ws.row_dimensions[1].height = 28
    for row_idx in range(2, len(ROWS) + 2):
        ws.row_dimensions[row_idx].height = 54

    ws.freeze_panes = "A2"
    ws.auto_filter.ref = f"A1:{ws.cell(row=1, column=len(HEADERS)).column_letter}{len(ROWS) + 1}"

    wb.save(OUT_PATH)
    print(f"Generated {OUT_PATH} ({len(ROWS)} rows)")


if __name__ == "__main__":
    main()
