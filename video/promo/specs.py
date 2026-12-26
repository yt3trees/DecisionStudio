"""動画の例に使う、架空の Excel 設計書 30 冊とレビュー観点 12 項目。

    python video/promo/specs.py <出力フォルダ>

本文と答え (○ / × / ?) を同じ表から作るので、画面の答えは設計書の中身と食い違わない。
実在の会社・製品・システムの名前は使わない。openpyxl が必要。
"""
import random, sys
from pathlib import Path

VIEWS = [  # (短い名前, 質問)。アプリの「短い名前: 質問」の形で貼り付ける
    ('再実行', '異常終了した後に、どこから再実行するかが具体的に書かれていますか？'),
    ('二重取込', '同じデータを 2 回受け取っても、二重に登録しない方法が書かれていますか？'),
    ('エラー処理', 'エラーが起きたときに、処理を止めるか続けるかが書かれていますか？'),
    ('未登録コード', 'マスタにないコードを受け取ったときの処理が書かれていますか？'),
    ('排他制御', '同じデータを同時に更新したときの扱いが書かれていますか？'),
    ('処理時間', '処理を終える時刻や時間の目標が、数字で書かれていますか？'),
    ('想定件数', '1 回に処理する件数の見込みが、数字で書かれていますか？'),
    ('権限', 'この機能を使える人や役割が書かれていますか？'),
    ('ログ', 'ログに残す内容が書かれていますか？'),
    ('端数処理', '金額や数量の端数をどう処理するかが書かれていますか？'),
    ('連携先の停止', '連携先のシステムが止まっているときの動きが書かれていますか？'),
    ('通知先', '異常が起きたときに、誰に知らせるかが書かれていますか？'),
]
CHECKLIST = '\n'.join(f'{a}: {q}' for a, q in VIEWS)
NAMES = '''受注取込 与信チェック 出荷指示連携 売上計上 請求書発行 入金消込 仕入先マスタ照会 発注承認 入荷予定取込 検収計上
支払依頼連携 在庫引当 棚卸差異調整 在庫受払締め 倉庫間移動 仕訳自動生成 経費精算連携 固定資産償却 予算実績照会 月次締め
生産計画取込 部品表展開 製造実績計上 原価計算 品質検査連携 組織マスタ配信 権限申請 得意先マスタ配信 為替レート取込 帳票一括出力'''.split()
AREA = ['販売'] * 6 + ['購買'] * 5 + ['在庫'] * 4 + ['会計'] * 5 + ['生産'] * 5 + ['共通'] * 5

GOOD = {
    '再実行': ['処理済みフラグが未処理の{k}から再開する。運用担当がジョブ {j} を再実行する。', '最後に確定したチェックポイントの次の{k}から再開する。', '当日分を取り消してから、先頭の{k}から再実行する。'],
    '二重取込': ['{k}番号と版数が同じデータは登録済みとみなし、読み飛ばす。', '取込管理表に{k}番号を記録し、登録済みなら更新だけを行う。'],
    'エラー処理': ['1 件ごとに判定し、エラーの{k}はエラー一覧に出して次の{k}へ進む。', 'エラーが 1 件でもあれば全体を取り消し、処理を止める。'],
    '未登録コード': ['マスタにないコードは保留テーブルに移し、登録後に取り込み直す。', 'マスタにないコードの{k}は登録せず、エラー一覧に出す。'],
    '排他制御': ['更新日時を比べ、先に更新されていれば画面に知らせて保存しない。', '対象の{k}に行ロックをかけ、30 秒待っても取れなければ終了する。'],
    '処理時間': ['{h} 時までに終える。目標の処理時間は {m} 分以内とする。', '目標の処理時間は {m} 分以内とする。'],
    '想定件数': ['1 回あたり {n} 件、月末は {n2} 件を見込む。', '1 回あたり最大 {n2} 件を見込む。'],
    '権限': ['{a}部の担当者は照会と登録、{a}部の課長は承認ができる。', '運用管理者だけが実行できる。{a}部の利用者は結果の照会だけができる。'],
    'ログ': ['開始と終了の時刻、処理件数、エラーになった{k}番号を記録する。', '実行者、実行時刻、変更前後の値を記録する。'],
    '端数処理': ['消費税は明細ごとに計算し、1 円未満は切り捨てる。', '数量は小数第 3 位を四捨五入する。', '金額と数量の計算はない。端数は発生しない。'],
    '連携先の停止': ['連携先に接続できないときは 10 分おきに 3 回まで試し、だめなら翌朝の処理に回す。', '接続できないときは送信待ちに残し、復旧後に古い順に送る。'],
    '通知先': ['異常終了したときは、運用担当と{a}部の担当者にメールで知らせる。', '異常終了したときは、運用監視に知らせ、運用担当が 30 分以内に確認する。'],
}
BAD = {  # 空なら、項目そのものを書いていない
    '再実行': ['異常終了した場合は、担当者が状況を確認のうえ適宜再実行する。', ''], '二重取込': ['', '運用で注意する。'], 'エラー処理': ['エラー処理は共通仕様に準ずる。'],
    '未登録コード': ['', 'マスタは事前に整備されているものとする。'], '排他制御': [''], '処理時間': ['業務に支障のない時間で終えること。'], '想定件数': ['件数は現行システムと同程度とする。', ''],
    '権限': ['権限は別紙を参照。'], 'ログ': ['必要なログを出力する。'], '端数処理': [''], '連携先の停止': ['', '連携先は常に稼働しているものとする。'], '通知先': ['関係者に連絡する。', ''],
}
MAYBE = {
    '再実行': '原則として先頭から再実行する。ただし、処理済みの{k}の扱いは運用と協議のうえ決める。', '二重取込': '同じ{k}番号のデータは、内容を見て登録するかどうかを判断する。',
    '未登録コード': '原則として取り込まない。ただし、{a}部が必要と認めた場合は仮のコードで取り込む。', '排他制御': '同時に更新されることは少ないため、後から保存した内容を優先する想定とする。',
    '連携先の停止': '連携先の停止時間は事前に知らせを受け、その時間は処理を行わない予定とする。', '通知先': '重大な異常は運用担当に知らせる。重大かどうかは都度判断する。',
}
SHEETS = [('処理概要', ['想定件数', '処理時間', '権限']), ('処理詳細', ['二重取込', '未登録コード', '端数処理', '排他制御', 'エラー処理']), ('異常時の運用', ['再実行', '連携先の停止', '通知先', 'ログ'])]
HEAD = {'再実行': '異常終了時の再実行', '二重取込': '重複データの扱い', 'エラー処理': 'エラー時の処理', '未登録コード': '未登録コードの扱い', '排他制御': '同時更新の扱い', '処理時間': '処理時間', '想定件数': '処理件数', '権限': '利用者と権限', 'ログ': 'ログ出力', '端数処理': '端数の扱い', '連携先の停止': '連携先の停止時', '通知先': '異常時の連絡'}
HERO, HERO_VIEW = 3, 0            # × の根拠を見せるマス: F-104 売上計上 × 再実行
ASK, ASK_VIEW = 5, 3              # 「？」を見せるマス: F-106 入金消込 × 未登録コード


def books():
    """[{id, name, area, file, parts: {観点: 文}, answers: {観点: '○' | '×' | '?'}}]"""
    rng = random.Random(108); cells = [(r, c) for r in range(30) for c in range(12) if (r, c) not in ((HERO, HERO_VIEW), (ASK, ASK_VIEW))]; rng.shuffle(cells)
    maybe = {(ASK, ASK_VIEW)}; bad = {(HERO, HERO_VIEW)}
    for r, c in cells:
        if len(maybe) < 9 and VIEWS[c][0] in MAYBE and all(r != x[0] for x in maybe): maybe.add((r, c))
        elif len(bad) < 38 and (r, c) not in maybe and sum(x[0] == r for x in bad) < 3 and sum(x[1] == c for x in bad) < 6: bad.add((r, c))
    out = []
    for r, name in enumerate(NAMES):
        key = {'販売': '受注', '購買': '発注', '在庫': '在庫', '会計': '伝票', '生産': '指図', '共通': 'データ'}[AREA[r]]
        n = rng.choice([800, 1200, 3000, 5000, 12000]); fill = dict(k=key, a={'共通': '情報システム'}.get(AREA[r], AREA[r]), j=f'JB{r + 1:03d}', h=rng.choice([5, 6, 7]), m=rng.choice([10, 20, 30, 45]), n=f'{n:,}', n2=f'{n * 4:,}')
        parts, ans = {}, {}
        for c, (v, _) in enumerate(VIEWS):
            ans[v] = '?' if (r, c) in maybe else '×' if (r, c) in bad else '○'
            text = MAYBE[v] if ans[v] == '?' else BAD[v][0] if (r, c) == (HERO, HERO_VIEW) else rng.choice(BAD[v] if ans[v] == '×' else GOOD[v]); parts[v] = text.format(**fill)
        out.append(dict(id=f'F-{r + 101}', name=name, area=AREA[r], key=key, file=f'F-{r + 101}_{name}.xlsx', parts=parts, answers=ans))
    return out


def write(folder, only=None):
    """方眼紙の設計書らしい体裁で書き出す。"""
    from openpyxl import Workbook
    from openpyxl.styles import Alignment, Border, Font, PatternFill, Side
    from openpyxl.utils import get_column_letter
    folder = Path(folder); folder.mkdir(parents=True, exist_ok=True); thin = Side(style='thin', color='8A98A5'); edge = Border(left=thin, right=thin, top=thin, bottom=thin); grey = PatternFill('solid', fgColor='DCE6F0')
    for b in only or books():
        wb = Workbook(); wb.remove(wb.active)
        def sheet(title):
            ws = wb.create_sheet(title); ws.sheet_view.showGridLines = False
            for i in range(1, 41): ws.column_dimensions[get_column_letter(i)].width = 2.8
            return ws
        def cell(ws, r, a, z, v, head=False, h=1):
            ws.merge_cells(start_row=r, end_row=r + h - 1, start_column=a, end_column=z); x = ws.cell(r, a, v); x.alignment = Alignment(wrap_text=True, vertical='center'); x.font = Font(name='Yu Gothic', size=10, bold=head)
            for y in range(r, r + h):
                for c in range(a, z + 1):
                    ws.cell(y, c).border = edge
                    if head: ws.cell(y, c).fill = grey
        def top(ws, title):
            cell(ws, 1, 1, 5, '機能 ID', True); cell(ws, 1, 6, 12, b['id']); cell(ws, 1, 13, 17, '機能名', True); cell(ws, 1, 18, 40, b['name']); cell(ws, 2, 1, 5, '業務', True); cell(ws, 2, 6, 12, b['area']); cell(ws, 2, 13, 17, '資料名', True); cell(ws, 2, 18, 40, f'基本設計書 / {title}')
        ws = sheet('表紙'); top(ws, '表紙'); cell(ws, 6, 6, 34, f'{b["name"]} 基本設計書', h=3); ws.cell(6, 6).font = Font(name='Yu Gothic', size=18, bold=True); ws.cell(6, 6).alignment = Alignment(horizontal='center', vertical='center'); cell(ws, 11, 6, 12, '版', True); cell(ws, 11, 13, 34, '0.9 (レビュー用)')
        for title, views in SHEETS:
            ws = sheet(title); top(ws, title); r = 4
            if title == '処理概要': cell(ws, r, 1, 9, '目的', True, 2); cell(ws, r, 10, 40, f'{b["area"]}業務の{b["name"]}を行う。', h=2); r += 2
            if title == '処理詳細': cell(ws, r, 1, 9, '処理の流れ', True, 3); cell(ws, r, 10, 40, f'1. 対象の{b["key"]}を読み込む\n2. 内容を確認する\n3. 結果を登録する', h=3); r += 3
            for v in views:
                if b['parts'][v]: cell(ws, r, 1, 9, HEAD[v], True, 2); cell(ws, r, 10, 40, b['parts'][v], h=2); r += 2
        wb.save(folder / b['file'])


def answers():
    """画面に流す答え。確かさは説明用。"""
    rng = random.Random(12); out = []
    for b in books():
        a = {}
        for n, (v, _) in enumerate(VIEWS, 1):
            p = dict(zip('○×?', (rng.uniform(.94, .99), rng.uniform(.01, .05), rng.uniform(.44, .60))))[b['answers'][v]]; a[f'q{n}'] = dict(kind='boolean', probability=p, confidence=max(p, 1 - p), unsure=b['answers'][v] == '?')
        out.append(a)
    return out


def judge(text, questions):
    """撮影中だけ動く判定 API の答え。渡された本文に、どの書き方が含まれるかで決める。"""
    import re
    has = lambda s: bool(s) and re.search('.{1,8}?'.join(map(re.escape, re.split(r'\{\w+\}', s))), text)
    out = []
    for q, (v, _) in zip(questions, VIEWS):
        p = .52 if has(MAYBE.get(v, '')) else .97 if any(map(has, GOOD[v])) else .03; out.append(dict(type='boolean', name=q['name'], probability=p))
    return out


def second():
    """再レビュー: 直した 3 冊と、新しい 2 冊。"""
    B = books(); fixed = []
    for i, bad in [(HERO, {}), (4, {'通知先'}), (ASK, {})]:
        b = B[i]; key = dict(k=b['key'], a=b['area'], j=f'JB{i + 1:03d}', h=6, m=30, n='3,000', n2='12,000'); b = dict(b, parts=dict(b['parts'])); fixed.append(b)
        for v, x in b['answers'].items():
            if x != '○' and v not in bad: b['parts'][v] = GOOD[v][0].format(**key)
    fresh = [dict(B[k], id=n, name=name, file=f'{n}_{name}.xlsx') for k, n, name in [(12, 'F-131', '返品受付'), (8, 'F-132', '納期回答')]]
    return fixed + fresh


if __name__ == '__main__':
    from collections import Counter
    B = books(); print(Counter(x for b in B for x in b['answers'].values()))
    for b in B: print(b['id'], b['name'], ''.join(b['answers'].values()))
    print(B[HERO]['parts'][VIEWS[HERO_VIEW][0]], '|', B[ASK]['parts'][VIEWS[ASK_VIEW][0]])
    if len(sys.argv) > 1: write(sys.argv[1])
