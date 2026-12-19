# 障害報告 Excel のサンプル (inbox/bug-reports.xlsx) を作る。
# Excel→Excel パイプラインのサンプル (pipelines/Sample/excel/*.pipeline.json) が読み込む。
# 実行: python samples/bug-triage-excel/New-SampleBugReports.py
import datetime
import os

from openpyxl import Workbook
from openpyxl.styles import Alignment, Font, PatternFill

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "inbox", "bug-reports.xlsx")

ROWS = [
    ("BR-001", "保存ボタンを押すとエラーになる", "編集画面で保存ボタンを押すと「500 Internal Server Error」が表示され、入力内容が失われる。毎回再現する。", "佐藤", datetime.date(2026, 12, 1)),
    ("BR-002", "ダークモードに対応してほしい", "夜間に使うと画面が眩しいので、ダークモードを追加してほしい。", "鈴木", datetime.date(2026, 12, 2)),
    ("BR-003", "ログイン後すぐにセッションが切れる", "ログインして 1 分ほどで再ログインを求められる。昨日のリリース以降に発生。回避策なし。", "高橋", datetime.date(2026, 12, 3)),
    ("BR-004", "CSV 出力の手順がわからない", "結果を CSV に出力したいが、どのメニューから行えばよいか教えてほしい。", "田中", datetime.date(2026, 12, 4)),
    ("BR-005", "CI のビルドがときどき失敗する", "main へのマージ後、CI のビルドが 3 回に 1 回ほどタイムアウトで失敗する。再実行すると通る。", "伊藤", datetime.date(2026, 12, 5)),
    ("BR-006", "ヘルプの画面写真が古い", "利用ガイドの画面写真が旧デザインのままで、ボタンの位置が違う。", "渡辺", datetime.date(2026, 12, 6)),
]

wb = Workbook()
ws = wb.active
ws.title = "報告一覧"
ws.append(["No", "件名", "報告内容", "報告者", "報告日"])
for r in ROWS:
    ws.append(list(r))

header_fill = PatternFill("solid", fgColor="DDEBF7")
for cell in ws[1]:
    cell.font = Font(bold=True)
    cell.fill = header_fill
for row in ws.iter_rows(min_row=2):
    row[2].alignment = Alignment(wrap_text=True, vertical="top")
    row[4].number_format = "yyyy-mm-dd"
for col, width in zip("ABCDE", (10, 34, 60, 10, 12)):
    ws.column_dimensions[col].width = width
ws.freeze_panes = "A2"

os.makedirs(os.path.dirname(OUT), exist_ok=True)
wb.save(OUT)
print(f"Wrote {OUT}")
