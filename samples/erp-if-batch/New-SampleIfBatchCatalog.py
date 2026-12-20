# -*- coding: utf-8 -*-
"""ERP基本設計サンプル: 外部IF一覧・バッチジョブ一覧の2シート構成Excelを生成する。"""

import os
from openpyxl import Workbook
from openpyxl.styles import Alignment, Border, Font, PatternFill, Side
from openpyxl.utils import get_column_letter


def style_header(ws, headers, fill_color):
    header_fill = PatternFill("solid", fgColor=fill_color)
    header_font = Font(name="Meiryo UI", size=10, bold=True, color="FFFFFF")
    thin = Side(style="thin", color="BFBFBF")
    border = Border(left=thin, right=thin, top=thin, bottom=thin)
    for col_idx, text in enumerate(headers, start=1):
        cell = ws.cell(row=1, column=col_idx, value=text)
        cell.fill = header_fill
        cell.font = header_font
        cell.border = border
        cell.alignment = Alignment(horizontal="center", vertical="center", wrap_text=True)
    ws.row_dimensions[1].height = 28


def write_rows(ws, rows, widths):
    body_font = Font(name="Meiryo UI", size=9)
    thin = Side(style="thin", color="D9D9D9")
    border = Border(left=thin, right=thin, top=thin, bottom=thin)
    for row_idx, values in enumerate(rows, start=2):
        for col_idx, val in enumerate(values, start=1):
            cell = ws.cell(row=row_idx, column=col_idx, value=val)
            cell.font = body_font
            cell.border = border
            cell.alignment = Alignment(vertical="top", wrap_text=True)
        ws.row_dimensions[row_idx].height = 46

    for col_idx, width in enumerate(widths, start=1):
        ws.column_dimensions[get_column_letter(col_idx)].width = width
    ws.freeze_panes = "A2"


def main():
    base_dir = os.path.dirname(os.path.abspath(__file__))
    inbox_dir = os.path.join(base_dir, "inbox")
    os.makedirs(inbox_dir, exist_ok=True)
    out_path = os.path.join(inbox_dir, "basic-design-catalog.xlsx")

    wb = Workbook()

    # シート1: 外部IF一覧 (6行)
    ws_if = wb.active
    ws_if.title = "外部IF一覧"
    if_headers = [
        "機能ID",
        "IF名称",
        "連携先システム",
        "連携方向",
        "連携方式",
        "実行頻度",
        "想定件数",
        "冪等性・二重取込防止",
        "リトライ・順序制御",
        "異常時・未登録コード処置",
    ]
    if_rows = [
        # 設計OK (approve)
        [
            "IF-SD-001",
            "EC売上実績取込",
            "ECサイト",
            "受信",
            "REST API",
            "15分毎",
            "5,000件/回",
            "取込キー(注文番号+版数)で処理済管理テーブルを参照しUPSERT実行",
            "指数バックオフで最大3回自動再送。取引日時と連番を一覧で照合し順序を保持",
            "未登録コードは隔離キューへ退避し運用担当へ通知。一覧参照画面から再処理",
        ],
        # 設計OK (approve)
        [
            "IF-MM-002",
            "仕入先マスタ連携",
            "購買ポータル",
            "受信",
            "SFTP(CSV)",
            "日次 02:00",
            "2,000件/日",
            "仕入先コード+更新日時をキーに処理済一覧を参照し差分UPSERT",
            "ファイル受領失敗時は10分間隔で3回再取得。世代番号参照により逆転上書きを防止",
            "形式不備行のみ退避テーブルへ格納し、正常行はそのまま取込完了通知",
        ],
        # AI判定NG (block): 二重請求・本番・停止・エラー・返金
        [
            "IF-FI-003",
            "請求・入金消込連携",
            "決済代行サービス",
            "受信",
            "Webhook",
            "随時",
            "20,000件/日",
            "再送時もそのまま無条件INSERTして登録",
            "タイムアウト発生時は決済代行側から自動再送を受け付ける",
            "未登録顧客コードを受信した場合は本番処理がエラー停止し二重請求や返金対応が発生する恐れあり",
        ],
        # 機械チェックNG (block): 冪等性=未定, 異常時処置=空欄
        [
            "IF-SD-004",
            "得意先マスタ配信",
            "CRM",
            "送信",
            "REST API",
            "1時間毎",
            "8,000件/回",
            "未定",
            "3回まで再送",
            "",
        ],
        # AI判定NG (review): 遅い・変更・一時 (+1 safe keyword '参照' to balance missingErrorPolicy key in mock)
        [
            "IF-WM-005",
            "出荷実績フィードバック",
            "倉庫管理WMS",
            "受信",
            "SFTP(CSV)",
            "30分毎",
            "12,000件/回",
            "出荷番号で既存レコードを参照し更新する方針",
            "接続が遅いときの再送間隔は運用時に変更する想定で、一時退避の保持期間も調整中",
            "未登録品目は一時保留し担当者が確認する運用",
        ],
        # 機械チェックNG (block): 冪等性=空欄, リトライ=空欄, 異常時処置=検討中
        [
            "IF-HR-006",
            "社員組織情報連携",
            "人事SaaS",
            "受信",
            "REST API",
            "日次 04:00",
            "1,500件/日",
            "",
            "",
            "運用開始までに検討",
        ],
    ]
    style_header(ws_if, if_headers, "2F5597")
    write_rows(ws_if, if_rows, [12, 24, 18, 10, 14, 13, 14, 34, 34, 36])

    # シート2: バッチジョブ一覧 (6行)
    ws_bt = wb.create_sheet(title="バッチジョブ一覧")
    bt_headers = [
        "機能ID",
        "ジョブ名称",
        "対象業務",
        "実行タイミング",
        "処理時間窓(分)",
        "ピーク想定件数",
        "コミット単位",
        "リラン・再開方式",
        "異常終了・ロック競合対策",
    ]
    bt_rows = [
        # 設計OK (approve)
        [
            "BT-SD-001",
            "受注確定集計バッチ",
            "販売管理",
            "毎日 01:00",
            60,
            80000,
            "1,000件単位コミット",
            "処理ステータス管理列を参照し処理済レコードをスキップして再開可能",
            "排他制御を一覧で設計済。再実行時はチェックポイント参照で冪等に復帰",
        ],
        # 設計OK (approve): 12万件だが時間窓90分・1,000件コミットなのでOK
        [
            "BT-FI-002",
            "売掛残高日次更新バッチ",
            "債権管理",
            "毎日 02:30",
            90,
            120000,
            "1,000件単位コミット",
            "口座別処理済フラグを参照し未処理口座から途中再開",
            "夜間参照系テーブルのみ更新し、オンライン取引一覧との競合を回避",
        ],
        # 機械チェックNG (block): windowOverflowRisk (25万件 / 10分 / 全件1トランザクション一括コミット)
        [
            "BT-MM-003",
            "在庫受払日次締めバッチ",
            "在庫管理",
            "毎日 03:00",
            10,
            250000,
            "全件1トランザクション一括コミット",
            "チェックポイントから再開",
            "担当者に通知",
        ],
        # AI判定NG (block): 壊・本番・停止・エラー
        [
            "BT-FI-004",
            "月次仕訳自動生成バッチ",
            "会計管理",
            "月末 01:00",
            120,
            50000,
            "500件単位コミット",
            "先頭から再実行する前提だが、途中失敗時に一部テーブルだけ更新されデータが壊れる",
            "本番夜間バッチが停止した場合は翌朝まで復旧せずエラー回復に長時間かかる",
        ],
        # AI判定NG (review): 変更・遅い・作業
        [
            "BT-SD-005",
            "価格改定一括反映バッチ",
            "販売管理",
            "毎週日曜 04:00",
            45,
            60000,
            "200件単位コミット",
            "品目区分ごとに手動で条件を変更して再投入",
            "オンライン画面とのロック競合で応答が遅い場合、運用作業で再実行順を調整",
        ],
        # 機械チェックNG (block): コミット単位=空欄, リラン=未定義
        [
            "BT-WM-006",
            "棚卸差異調整バッチ",
            "倉庫管理",
            "月末 05:00",
            30,
            30000,
            "",
            "未定義",
            "要検討",
        ],
    ]
    style_header(ws_bt, bt_headers, "548235")
    write_rows(ws_bt, bt_rows, [12, 24, 14, 16, 15, 16, 26, 36, 36])

    wb.save(out_path)
    print(f"Generated {out_path} (sheets: {wb.sheetnames})")


if __name__ == "__main__":
    main()
