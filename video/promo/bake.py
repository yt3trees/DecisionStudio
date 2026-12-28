"""動画で使う文字とカードの面を、ブラウザーの組版で画像にする。文言を変えたら実行し直す。

    python video/promo/bake.py [type|cards]

type/  文字の一覧 (atlas.png) と 1 文字ずつの位置 (atlas.json)。画面の下の説明 (CAPTIONS) もここで絵にする
cards/ 設計書 (review)、回答 (results)、修正前後 (before / after)、使い方と応用例。旧版の front / blue / yellow も生成する。
"""
import json, sys
from pathlib import Path
from playwright.sync_api import sync_playwright
from deck import CARDS, DOUBTS

HERE = Path(__file__).resolve().parent
LOGO = '''<svg viewBox="0 0 32 32" style="width:{0}px;height:{0}px;display:block"><defs><linearGradient id="lg" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#3c82cf"/><stop offset="1" stop-color="#1f5593"/></linearGradient></defs><rect width="32" height="32" rx="8" fill="url(#lg)"/><g transform="translate(4 4)" fill="none" stroke="#fff" stroke-width="2.2" stroke-linecap="round"><circle cx="5" cy="12" r="2.4"/><circle cx="12" cy="5.5" r="2.4"/><circle cx="12" cy="18.5" r="2.4"/><circle cx="19" cy="12" r="2.4"/><path d="M7.2 10.6L9.9 7.4M7.2 13.4L9.9 16.6M14.1 7.4L16.8 10.6M14.1 16.6L16.8 13.4"/></g></svg>'''
CSS = '''
@font-face { font-family:JP; src:local("Noto Sans JP Black"), local("NotoSansJP-Black"); font-weight:900 }
@font-face { font-family:JP; src:local("Noto Sans JP Bold"), local("NotoSansJP-Bold"); font-weight:700 }
@font-face { font-family:JP; src:local("Noto Sans JP Medium"), local("NotoSansJP-Medium"); font-weight:500 }
* { box-sizing:border-box; margin:0; font-feature-settings:"palt" 1; word-break:auto-phrase; text-wrap:pretty } .o { -webkit-text-stroke:.085em currentColor } body { background:transparent; color:#14222d; font-family:JP; font-feature-settings:"palt" 1 }
.fig, .fig * { font-family:Bahnschrift; font-weight:700; font-variant-numeric:tabular-nums; font-feature-settings:"tnum" 1 } em { font-style:normal; color:#2467b4 }
.k { color:#4b5b67 }'''

# id: (大きさ, 太さ, 行送り, 中身)。改行は <br>。
B = 77
O = '<span class="o">○</span>'
TYPE = dict(
    h1a=(92, 900, 1.2, 'チェックする設計書は'), h1b=(92, 900, 1.2, '冊。'),
    h2=(92, 900, 1.2, 'どの設計書も、確認するのは12項目。'),
    h3a=(90, 900, 1.2, '同じ質問に、'), h3b=(90, 900, 1.2, '<em>AI が1冊ずつ回答。</em>'),
    h4=(88, 900, 1.2, '<em>再実行の手順</em>に、なぜ × が？'),
    name=(148, 700, 1.15, '<span style="font-family:Segoe UI;letter-spacing:-.025em">Decision Studio</span>'), tag=(78, 900, 1.3, '置いて、聞くだけ。'),
    desc=(38, 700, 1.4, '複数の文書や一覧に同じ質問をして、AI の回答を表で見比べる Windows アプリ'),
    f1=(90, 900, 1.2, '<em>記載漏れ</em>を探す手順は、この3つ。'),
    s1=(B, 900, 1.3, '設計書を<br>まとめて選ぶ'), s2=(B, 900, 1.3, 'チェック項目を<br>貼り付ける'), s3=(B, 900, 1.3, 'AI に送る内容を<br>確認する'), s4=(B, 900, 1.3, '回答を表で<br>見比べる'),
    s5=(B, 900, 1.3, '× の理由を<br>原文で確かめる'), s6=(B, 900, 1.3, '？ の箇所は<br>人が判断する'), s7=(B, 900, 1.3, '結果を Excel で<br>共有する'), s8=(B, 900, 1.3, '次回も同じ<br>質問を使う'),
    s9=(B, 900, 1.3, '再開位置を<br>書き足す'), s10=(B, 900, 1.3, '修正後の回答を<br>確かめる'),
    flowTitle=(82, 900, 1.3, '判定の前後もつなげる<em>「パイプライン」</em>'),
    flowBuild=(82, 900, 1.3, '<em>判定フロー</em>を図で組み立てる'),
    flowReady=(82, 900, 1.3, '通知と記録までつながりました。'),
    flowRead=(B, 900, 1.3, 'フォルダと<br>判定ルールを選ぶ'),
    flowRoute=(B, 900, 1.3, '判定結果ごとに<br>処理を追加する'),
    flowNotify=(B, 900, 1.3, '記載漏れが<br>あれば通知する'),
    flowLog=(B, 900, 1.3, '全件の結果を<br>台帳に残す'),
    o1=(90, 900, 1.2, 'ほかに、<em>どんな質問ができる？</em>'), g1=(90, 900, 1.2, 'まずは<em>見本のデータ</em>でお試しください。'),
    l1=(34, 700, 1.5, '書いてある'), l2=(34, 700, 1.5, '記載が不十分'), l3=(34, 700, 1.5, 'AI が迷った'), ai=(30, 700, 1.5, '選べる AI'), masu=(40, 700, 1.5, 'か所に答え'), m1=(32, 700, 1.5, '冊は変更なし'), m2=(32, 700, 1.5, '冊を再チェック'),
    e2=(34, 700, 1.5, '<em>GitHub Releases からダウンロード</em>'),
    e3=(20, 500, 1.6, '<span class="k">AI の判定には GitHub Copilot などのアカウントが必要です。画面のデータはすべて架空で、答えと件数は説明用の例です。</span>'),
    note=(20, 500, 1.4, '<span class="k">画面は実際のアプリ。データは架空、答えと件数は説明用の例です。</span>'),
    digits=(150, 700, 1.0, '<span class="fig">0123456789,</span>'), digitsb=(150, 700, 1.0, '<span class="fig" style="color:#2467b4">0123456789,</span>'),
)
CAPTIONS = [  # 画面の下に通しで出す説明: (始まり, 終わり, 文)。時刻は小節。1 秒に 5 文字ほどまでにする
    (.18, 2.94, '処理が止まったら、どこから再開する？'),
    (3.04, 5.96, '30冊に12問ずつ。確認する箇所は全部で360あります。'),
    (6.12, 7.85, '売上計上の設計書を見てみましょう。'),
    (13.15, 16.92, 'まず、Excel の設計書30冊をホームにドラッグします。'),
    (17.12, 20.88, '「どこから再実行するか書いてありますか？」など、1行に1問です。'),
    (21.04, 22.94, '1行が1冊、1列が1問です。'),
    (23.12, 24.84, '送り先と冊数を確認します。'),
    (24.86, 26.32, '送るのは本文だけです。'),
    (26.36, 27.98, 'まず20冊で試します。'),
    (28.12, 30.28, '回答を見て、残り10冊も続けます。'),
    (30.32, 32.97, '売上計上の「再実行」に × が付きました。'),
    (33.1, 34.6, '× を開き、該当箇所を探します。'),
    (34.62, 36.48, '「適宜再実行」では、再開位置が分かりません。'),
    (36.59, 38.22, 'AI が迷った9か所に絞ります。'),
    (38.25, 39.98, '例外の条件は明確でしょうか？'),
    (40.02, 41.42, 'ほかの回答も抜き取りで確認。'),
    (41.55, 43.94, '「？」が付いた項目は右端の列にまとまります。'),
    (44.1, 46.12, '保存した質問で、新規・更新分だけを調べます。'),
    (46.17, 48.94, '今回は、修正した3冊と新しく届いた2冊を確認します。'),
    (49.08, 52.95, '売上計上の設計書を、修正前と後で比べてみましょう。'),
    (53.1, 56.94, '未処理の受注から再開すると書き足したら、今度は ○ です。'),
    (57.15, 59.9, 'チェックの後は、誰に知らせる？　AI に相談してみましょう。'),
    (60.06, 61.98, 'AI の提案をもとに、自分で流れを変えられます。'),
    (62.03, 63.94, '設計書の保存先と、先ほどの12問を指定します。'),
    (64.06, 66.54, '「足りない項目あり」の ＋ から「コネクタ」を選びます。'),
    (66.63, 68.12, '担当者には Teams で知らせます。'),
    (68.17, 69.49, '結果は Excel に記録します。'),
    (69.62, 72.94, 'この例では、通知も記録も人が承認してから実行します。'),
    (73.16, 76.94, '契約書なら更新の条件を、お客様の声なら不満の強さを聞けます。'),
    (77.15, 80.0, 'ホームで「お客様の声」を選ぶと、質問も一緒に開きます。'),
]
pill = lambda t, bg='#14222d', k='#fff': f'<div style="padding:9px 24px 10px;border-radius:99px;background:{bg};color:{k};font:700 27px/1.4 JP;white-space:nowrap">{t}</div>'
badge = lambda t, c='#2467b4', k='#fff', w=112: f'<div class="fig" style="width:{w}px;height:112px;border-radius:28px;background:{c};color:{k};font-size:82px;line-height:120px;text-align:center">{t}</div>'
mark = lambda t, c, k: f'<div style="width:78px;height:62px;border-radius:14px;background:{c};color:{k};font:900 38px/58px JP;text-align:center">{t}</div>'
WHOLE = dict(  # 1 枚の絵として動かすもの
    **{f'b{n}': badge(n) for n in range(1, 8)}, b6y=badge(6, '#ffc42e', '#14222d'), again=pill('毎回の仕事に'), more=pill('修正前'), t1=pill('はい / いいえ', '#fff', '#2467b4'), t2=pill('分類', '#fff', '#2467b4'), t3=pill('段階', '#fff', '#2467b4'), w1=pill('AI に任せる', '#fff', '#2467b4'), w2=pill('人が確かめる', '#ffc42e', '#14212b'), eg2=pill('修正後', '#fff', '#2467b4'), eg=pill('例: Excel の設計書レビュー', '#fff', '#2467b4'),
    k1=mark(O, '#d5ebe2', '#0e6b4b'), k2=mark('×', '#f6d9d8', '#b3202a'), k3=mark('?', '#ffc42e', '#14222d'),
    a1=pill('GitHub Copilot', '#fff', '#14222d'), a2=pill('Microsoft Foundry', '#fff', '#14222d'), a3=pill('OpenAI', '#fff', '#14222d'), a4=pill('TypeSafe Jev', '#fff', '#14222d'),
    pipeTag=pill('設計書レビューの自動化', '#fff', '#2467b4'),
    pipeEdit=pill('パイプラインの編集'), pipeApprove=pill('承認後に実行', '#ffc42e', '#14222d'),
    mark63='<div style="width:188px;height:128px;border-radius:24px;background:#ffc42e"></div>',
    **{f'c{n}': f'<div style="padding:6px 10px;color:#14222d;font:700 46px/1.4 JP;white-space:nowrap">{t}</div>' for n, (_, _, t) in enumerate(CAPTIONS)},
)


def bake_type(p, out):
    out.mkdir(exist_ok=True)
    rows = ''.join(f'<div class="t" id="{k}" style="font-size:{s}px;font-weight:{w};line-height:{lh}">{h}</div>' for k, (s, w, lh, h) in TYPE.items())
    rows += ''.join(f'<div class="w" id="{k}">{h}</div>' for k, h in WHOLE.items())
    p.set_viewport_size(dict(width=2040, height=1000))
    p.set_content(f'<html lang="ja"><style>{CSS} #all {{ display:flex; flex-wrap:wrap; gap:26px 40px; padding:20px; align-items:flex-start }} .t {{ white-space:nowrap; padding:0 6px }}</style><div id="all">{rows}</div>')
    p.evaluate("Promise.all([900,700,500].map(w => document.fonts.load(w + ' 40px JP', '漢字')))"); p.wait_for_timeout(400)
    items = p.evaluate('''() => { const out = {};
      for (const e of document.querySelectorAll('.t,.w')) { const o = e.getBoundingClientRect(), list = [];
        if (e.className === 'w') { const c = e.firstElementChild.getBoundingClientRect(); list.push(['', c.x, c.y, c.width, c.height]); }
        else { const w = document.createTreeWalker(e, NodeFilter.SHOW_TEXT); while (w.nextNode()) for (let i = 0; i < w.currentNode.data.length; i++) {
          if (!w.currentNode.data[i].trim()) continue; const r = document.createRange(); r.setStart(w.currentNode, i); r.setEnd(w.currentNode, i + 1); const b = r.getBoundingClientRect(); list.push([w.currentNode.data[i], b.x, b.y, b.width, b.height]); } }
        const x0 = Math.min(...list.map(c => c[1])), y0 = Math.min(...list.map(c => c[2]));
        out[e.id] = { w: Math.max(...list.map(c => c[1] + c[3])) - x0, h: Math.max(...list.map(c => c[2] + c[4])) - y0, chars: list.map(c => ({ c: c[0], x: c[1] - x0, y: c[2] - y0, w: c[3], h: c[4], u: c[1], v: c[2] })) }; }
      return out; }''')
    p.screenshot(path=out / 'atlas.png', full_page=True, omit_background=True)
    (out / 'atlas.json').write_text(json.dumps(items, ensure_ascii=False), 'utf8'); (out / 'captions.json').write_text(json.dumps([c[:2] for c in CAPTIONS]), 'utf8')


W, H = 512, 304  # カード 1 枚 (この 2 倍で書き出す)
HUE = {'設計書': '#2467b4', '要望の一覧': '#7a4fb0', '問い合わせ': '#0e7f86', '障害票': '#c04a2b', '契約書': '#4d6272'}
def front(c):
    n = len(c[1]); s = 33 if n < 30 else 29 if n < 38 else 27
    return f'''<div class="card" style="background:#fff"><span style="display:inline-block;padding:4px 14px 5px;border-radius:9px;background:{HUE[c[0]]};color:#fff;font:700 19px/1.4 JP">{c[0]}</span>
      <div style="margin-top:18px;font:700 {s}px/1.6 JP;color:#14222d">{c[1]}</div></div>'''
def blue(c):
    row = lambda q, v: f'<div style="display:flex;align-items:center;justify-content:space-between;height:92px;border-top:2px solid rgba(255,255,255,.22)"><span style="font:700 25px JP;color:#d3e4f7">{q}</span><b style="font:900 44px JP;color:#fff">{v}</b></div>'
    return f'''<div class="card" style="background:#2467b4;padding-top:26px"><div style="font:700 19px/1.4 JP;color:#c4daf3;margin-bottom:20px">{c[0]}</div>{row(c[2], c[3])}{row(c[4], c[5])}</div>'''
def yellow(c):
    n = len(c[1]); s = 37 if n < 18 else 32 if n < 26 else 29
    return f'''<div class="card" style="background:#ffc42e;padding-right:112px"><div style="font:700 19px/1.4 JP;color:#6b5412">{c[0]}</div><div style="margin-top:20px;font:900 {s}px/1.56 JP;color:#14222d">{c[1]}</div>
      <div style="position:absolute;right:28px;top:26px;width:70px;height:70px;border-radius:50%;background:#14222d;color:#ffc42e;font:900 46px/68px JP;text-align:center">?</div></div>'''
XL = '<svg viewBox="0 0 40 48" style="width:{0}px;flex:none"><path d="M4 0h22l12 12v32a4 4 0 0 1-4 4H4a4 4 0 0 1-4-4V4a4 4 0 0 1 4-4z" fill="#1d8f5a"/><path d="M26 0l12 12H30a4 4 0 0 1-4-4z" fill="#bfe6d1"/><path d="M9 22h20M9 29h20M9 36h20M16 22v14M23 22v14" stroke="#fff" stroke-width="2"/></svg>'


def bake_cards(p, out):
    out.mkdir(exist_ok=True); p.set_viewport_size(dict(width=W * 4, height=800))
    style = f'<style>{CSS} body {{ display:grid; grid-template-columns:repeat(4,{W}px) }} .card {{ position:relative; width:{W}px; height:{H}px; padding:28px 32px; overflow:hidden }}</style>'
    def sheet(name, cells):
        p.set_content('<html lang="ja">' + style + ''.join(cells)); p.wait_for_timeout(500); p.screenshot(path=out / f'{name}.png', full_page=True)
    sheet('front', map(front, CARDS)); sheet('blue', map(blue, CARDS)); sheet('yellow', map(yellow, DOUBTS))
    big = p.context.browser.new_page(viewport=dict(width=W, height=H), device_scale_factor=4)
    def one(name, html, w=W, h=H, clear=False):
        big.set_viewport_size(dict(width=w, height=h)); big.set_content(f'<html lang="ja"><style>{CSS} .card {{ position:relative; width:{w}px; height:{h}px; padding:28px 32px; overflow:hidden }}</style>' + html); big.wait_for_timeout(250); big.screenshot(path=out / f'{name}.png', omit_background=clear)
    import specs
    def cover(book, answered):
        title = book['id'] + '　' + book['name']
        if answered:
            marks = ''.join(f'<b style="color:{colour};background:{bg};border-radius:9px;text-align:center;{outline}">{v}</b>'
                            for i, v in enumerate(book['answers'].values())
                            for outline in ['box-shadow:inset 0 0 0 4px #bc373a' if i == 0 and book['id'] == 'F-104' else '']
                            for colour, bg in [dict(zip('○×?', [('#146649','#deefe8'),('#b3202a','#ffe2df'),('#714b00','#ffe398')]))[v]])
            body = f'<div style="font:700 21px/1.5 JP;margin:12px 0;color:#2467b4">左上の項目　／　再実行</div><div style="display:grid;grid-template-columns:repeat(6,1fr);gap:8px;font:900 30px/52px JP">{marks}</div>'
        else:
            body = f'<div style="font:700 21px/1.4 JP;color:#2467b4;margin:15px 0 8px">異常終了時の再実行</div><div style="font:700 26px/1.5 JP">{book["parts"]["再実行"] or "―"}</div>'
        return f'<div class="card" style="background:white"><div style="display:flex;gap:16px;align-items:center;font:900 32px/1.4 JP">{XL.format(42)}{title}</div>{body}</div>'
    for face, answered in [('review', False), ('results', True)]:
        sheet(face, [cover(book, answered) for book in specs.books()])
    for key, book, color, answer in [('before', specs.books()[specs.HERO], '#bc373a', '×'), ('after', specs.second()[0], '#137354', '○')]:
        one(key, f'''<div class="card" style="background:white;padding:44px">
          <div style="font:700 24px JP;color:#53687a">{book["id"]}　{book["name"]}　／　異常終了時の再実行</div>
          <div style="font:900 36px/1.5 JP;margin:30px 0;height:172px">{book["parts"]["再実行"]}</div>
          <div style="border-top:2px solid #d8e1ea;padding-top:22px;font:700 28px JP;display:flex;align-items:center;justify-content:space-between">再開位置が書かれていますか？<b style="font:900 46px JP;color:{color}">{answer}</b></div></div>''', 720, 430)
    fit = lambda a, b, t, c, k, s, w: f'<div style="width:{w}px;height:460px;padding:52px 50px;background:{c};color:{k}"><div style="font:700 32px/1.4 JP;opacity:.78">{a}</div><div style="font:900 {s}px/1.4 JP;white-space:nowrap;margin-top:4px">{b}</div><div style="font:500 30px/1.8 JP;margin-top:40px;opacity:.88">{t}</div></div>'
    one('fit1', fit('01　用意する', '設計書', 'Excel ファイル<br>30冊', '#fff', '#14222d', 52, 440), 440, 460)
    one('fit2', fit('02　質問する', 'チェック項目', '再実行の手順など<br>12問', '#fff', '#14222d', 52, 440), 440, 460)
    one('fit3', fit('03　結果を見る', '回答の一覧表', '× や ？ が付いたら、<br>原文を読んで確かめます。', '#2467b4', '#fff', 66, 740), 740, 460)
    ask = lambda q, v, c='#e3eefa', k='#1f5593': f'<div style="display:flex;align-items:center;justify-content:space-between;gap:10px;border-top:2px solid #e4e9ee;height:84px"><span style="font:700 25px/1.35 JP">{q}</span><b style="flex:none;padding:5px 15px 6px;border-radius:10px;background:{c};color:{k};font:900 25px/1.4 JP">{v}</b></div>'
    def use(name, kind, hue, what, *rows): one(name, f'<div style="width:420px;height:470px;padding:34px 34px;background:#fff"><div style="font:900 38px/1.4 JP;color:{hue};white-space:nowrap">{kind}</div><div style="font:500 25px/1.5 JP;color:#4b5b67;margin:4px 0 26px">{what}</div>{"".join(ask(*r) for r in rows)}</div>', 420, 470)
    no, un = ('#fbe0de', '#b3202a'), ('#ffe3a0', '#5b4300')
    use('use1', '要望の一覧', HUE['要望の一覧'], '開発の要望を、1 行ずつ', ('慣れだけが理由?', 'はい'), ('代わりの方法を検討?', 'いいえ', *no), ('業務は?', '販売'))
    use('use2', '障害票・問い合わせ', HUE['障害票'], '毎日届くものを、1 件ずつ', ('業務が止まる?', 'はい', *no), ('急ぎの度合いは?', '高い'), ('担当は?', '在庫'))
    use('use3', '契約書', HUE['契約書'], '書類を、1 通ずつ', ('再委託は承諾が必要?', 'はい'), ('賠償の上限は十分?', 'いいえ', *no), ('更新の条件は明確?', '?', *un))
    use('use4', 'お客様の声', HUE['問い合わせ'], 'アンケートを、1 件ずつ', ('解約しそう?', '?', *un), ('何についての声?', '接客'), ('不満の強さは?', '弱い'))
    def start(name, a, b, t, blue_=False): one(name, f'<div style="width:560px;height:430px;padding:46px 46px;background:{"#2467b4" if blue_ else "#fff"};color:{"#fff" if blue_ else "#14222d"}"><div style="font:700 28px/1.4 JP;opacity:.75">{a}</div><div style="font:900 48px/1.4 JP;margin-top:4px;white-space:nowrap">{b}</div><div style="font:500 29px/1.75 JP;margin-top:30px;opacity:.9">{t}</div></div>', 560, 430)
    start('start1', '必要なもの', 'Windows の PC', 'と、GitHub Copilot などの<br>AI のアカウント'); start('start2', 'はじめに', '見本のデータ', 'お客様の声、問い合わせ、契約書。<br>ファイルの用意は要りません。', True); start('start3', '慣れてきたら', '手元のファイル', 'ホームに置いて、知りたいことを<br>1行ずつ書いてみてください。')
    one('file', f'<div style="width:470px;height:150px;background:#fff;display:flex;align-items:center;gap:26px;padding:0 32px">{XL.format(70)}<div><div style="font:900 38px/1.4 JP">設計書 30 冊</div><div style="font:700 23px/1.4 JP;color:#5b6b77">F-101_受注取込.xlsx ほか</div></div></div>', 470, 150)
    for n, (id, name, tag, c, k) in enumerate([('F-104', '売上計上', '直した', '#2467b4', '#fff'), ('F-105', '請求書発行', '直した', '#2467b4', '#fff'), ('F-106', '入金消込', '直した', '#2467b4', '#fff'), ('F-131', '返品受付', '新しい', '#0e7f5a', '#fff'), ('F-132', '納期回答', '新しい', '#0e7f5a', '#fff')]):
        one(f'book{n}', f'<div style="width:300px;height:196px;background:#fff;padding:24px 26px"><div style="display:flex;justify-content:space-between;align-items:start">{XL.format(46)}<span style="padding:3px 14px 5px;border-radius:9px;background:{c};color:{k};font:900 24px/1.4 JP">{tag}</span></div><div style="font:700 22px/1.3 JP;color:#5b6b77;margin-top:14px">{id}</div><div style="font:900 34px/1.35 JP;white-space:nowrap">{name}</div></div>', 300, 196)
    one('cursor', '<svg viewBox="-2 -2 30 38" style="width:150px;height:190px"><path d="M3 2l21 18.5-9.6.9 5.4 10.4-4.3 2.1-5.3-10.5L3 30z" fill="#14222d" stroke="#fff" stroke-width="2.6" stroke-linejoin="round"/></svg>', 150, 190, True)
    one('logo', '<div style="width:320px;height:320px;background:linear-gradient(135deg,#4a93e6,#1a4f93)"></div>', 320, 320)
    big.close()


if __name__ == '__main__':
    what = sys.argv[1:] or ['type', 'cards']
    with sync_playwright() as pw:
        b = pw.chromium.launch(args=['--force-color-profile=srgb']); p = b.new_page(device_scale_factor=2)
        if 'type' in what: bake_type(p, HERE / 'type')
        if 'cards' in what: bake_cards(p, HERE / 'cards')
        b.close()
