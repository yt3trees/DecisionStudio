# ERP詳細設計「項目定義・IFマッピング品質チェック」サンプルExcel生成スクリプト
# 実行: python samples/erp-field-mapping/New-SampleFieldMappings.py
# 出力: samples/erp-field-mapping/inbox/if-field-mapping.xlsx
import os
from openpyxl import Workbook
from openpyxl.styles import Alignment, Border, Font, PatternFill, Side
from openpyxl.utils import get_column_letter

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
INBOX_DIR = os.path.join(SCRIPT_DIR, "inbox")
OUT_PATH = os.path.join(INBOX_DIR, "if-field-mapping.xlsx")

SHEET_NAME = "項目マッピング"

HEADERS = [
    "項目ID",
    "IF・画面名",
    "転送元項目",
    "転送元型",
    "転送元桁数",
    "転送元必須",
    "転送先項目(ERP)",
    "転送先型",
    "転送先桁数",
    "転送先必須",
    "初期値・補完値",
    "変換・編集ルール",
    "異常時・境界値処置",
]

ROWS = [
    # 機械チェック NG: 桁落ち (20桁 -> 10桁、切り詰め/分割の記載なし) -> rework
    [
        "MAP-001",
        "販売受注IF",
        "得意先名(漢字)",
        "NVARCHAR",
        20,
        "必須",
        "CUSTOMER_SHORT_NAME",
        "NVARCHAR",
        10,
        "必須",
        "",
        "そのまま転送する",
        "未登録得意先は隔離テーブルへ退避する",
    ],
    # 機械チェック NG: 必須逆転 (任意 -> 必須、初期値空欄) -> rework
    [
        "MAP-002",
        "販売受注IF",
        "出荷希望時間帯",
        "VARCHAR",
        10,
        "任意",
        "DELIVERY_SLOT_CD",
        "VARCHAR",
        10,
        "必須",
        "",
        "時間帯コード一覧を参照して1対1で変換する",
        "未登録コードは隔離テーブルへ退避し、確認一覧に記録する",
    ],
    # 機械チェック 注意: 型変換未確認 (VARCHAR -> DECIMAL、数値変換/フォーマット記載なし) -> review
    [
        "MAP-003",
        "会計仕訳IF",
        "伝票金額(文字)",
        "VARCHAR",
        18,
        "必須",
        "DOC_AMOUNT",
        "DECIMAL",
        18,
        "必須",
        "0",
        "金額項目へそのまま格納する",
        "桁超過時は取込対象から除外し、確認一覧へ出力する",
    ],
    # 機械チェック NG: 必須記述欄の欠落 (変換・編集ルールが空欄) -> rework
    [
        "MAP-004",
        "購買発注画面",
        "納品先倉庫コード",
        "CHAR",
        6,
        "必須",
        "PLANT_CD",
        "CHAR",
        6,
        "必須",
        "",
        "",
        "未登録コードは画面メッセージで入力を促す",
    ],
    # AI判定 NG: 曖昧表現 + 本番停止させない等の危険な記述 -> rework
    [
        "MAP-005",
        "会計仕訳IF",
        "勘定科目コード",
        "VARCHAR",
        10,
        "必須",
        "GL_ACCOUNT",
        "VARCHAR",
        10,
        "必須",
        "",
        "旧科目コードを適宜変換して新科目へマッピングする。",
        "異常時はエラーログを出力して本番停止させない。データ消失がないようよしなに継続処理する。",
    ],
    # AI判定 要確認: 外貨換算・消費税端数・マイナス返品符号・権限チェックが曖昧 -> review
    [
        "MAP-006",
        "販売受注IF",
        "税抜単価",
        "DECIMAL",
        15,
        "必須",
        "UNIT_PRICE",
        "DECIMAL",
        15,
        "必須",
        "0",
        "外貨換算および消費税の端数計算、マイナス金額時の符号変更を業務要件に合わせて実施する。",
        "上限超過や承認権限の不足時は一時保留として担当者へ引き継ぐ。",
    ],
    # 正常系: 1対1マスタ参照 + 隔離テーブル退避 -> approve
    [
        "MAP-007",
        "購買発注画面",
        "通貨コード",
        "CHAR",
        3,
        "必須",
        "CURRENCY_CD",
        "CHAR",
        3,
        "必須",
        "JPY",
        "通貨コードマスタ一覧を参照し、ISO 4217形式の3桁コードで1対1変換する。",
        "未登録コードの場合は隔離テーブルZ_IF_QUARANTINEへ退避し、日次確認一覧へ件数を出力する。",
    ],
    # 正常系: 任意 -> 必須だが初期値明確 + NULL補完明確 -> approve
    [
        "MAP-008",
        "販売受注IF",
        "支払条件コード",
        "CHAR",
        4,
        "任意",
        "PAYMENT_TERMS",
        "CHAR",
        4,
        "必須",
        "Z030",
        "支払条件マスタを参照して1対1変換する。NULLまたは空文字の場合は初期値Z030(月末締翌月末払)を補完する。",
        "未登録コードの場合は隔離テーブルZ_IF_QUARANTINEへ退避し、取込結果一覧にレコードIDを記録する。",
    ],
    # 正常系: 有効期間内の1対1変換 + 境界明確 -> approve
    [
        "MAP-009",
        "会計仕訳IF",
        "原価センタコード",
        "VARCHAR",
        10,
        "必須",
        "COST_CENTER",
        "VARCHAR",
        10,
        "必須",
        "",
        "旧部門コードと新原価センタ対応表の一覧を参照し、転記日時点で有効な1対1変換を行う。",
        "有効期間外または未登録コードの場合は隔離テーブルZ_IF_QUARANTINEへ退避し、経理向け確認一覧で参照可能にする。",
    ],
    # 正常系: 桁数縮小だが切り詰めルールとNULL処置を明記 -> approve
    [
        "MAP-010",
        "購買発注画面",
        "明細備考テキスト",
        "NVARCHAR",
        100,
        "任意",
        "ITEM_TEXT",
        "NVARCHAR",
        40,
        "任意",
        "",
        "先頭40文字で切り詰めて転送する(41文字目以降は補足テキスト一覧テーブルを参照する)。",
        "NULLの場合は空文字を補完し、改行コードは半角スペース1文字に置換する。",
    ],
]

COL_WIDTHS = [11, 15, 18, 11, 10, 10, 21, 11, 10, 10, 14, 46, 46]


def main() -> None:
    os.makedirs(INBOX_DIR, exist_ok=True)
    wb = Workbook()
    ws = wb.active
    ws.title = SHEET_NAME

    thin = Side(style="thin", color="BFBFBF")
    border = Border(left=thin, right=thin, top=thin, bottom=thin)
    header_fill = PatternFill("solid", fgColor="1F4E78")
    header_font = Font(name="Yu Gothic UI", size=10, bold=True, color="FFFFFF")
    body_font = Font(name="Yu Gothic UI", size=9.5, color="000000")
    zebra_fill = PatternFill("solid", fgColor="F5F8FC")

    for col_idx, header in enumerate(HEADERS, start=1):
        cell = ws.cell(row=1, column=col_idx, value=header)
        cell.fill = header_fill
        cell.font = header_font
        cell.border = border
        cell.alignment = Alignment(horizontal="center", vertical="center", wrap_text=True)

    ws.row_dimensions[1].height = 28

    center_cols = {1, 4, 5, 6, 8, 9, 10, 11}
    for row_idx, row_data in enumerate(ROWS, start=2):
        for col_idx, value in enumerate(row_data, start=1):
            cell = ws.cell(row=row_idx, column=col_idx, value=value)
            cell.font = body_font
            cell.border = border
            if row_idx % 2 == 1:
                cell.fill = zebra_fill
            cell.alignment = Alignment(
                horizontal="center" if col_idx in center_cols else "left",
                vertical="center",
                wrap_text=True,
            )
        ws.row_dimensions[row_idx].height = 42

    for col_idx, width in enumerate(COL_WIDTHS, start=1):
        ws.column_dimensions[get_column_letter(col_idx)].width = width

    ws.freeze_panes = "A2"
    ws.auto_filter.ref = f"A1:{get_column_letter(len(HEADERS))}{len(ROWS) + 1}"

    wb.save(OUT_PATH)
    print(f"Generated {OUT_PATH} ({len(ROWS)} rows)")


if __name__ == "__main__":
    main()
