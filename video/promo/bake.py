"""動画で使う文字とカードの面を、ブラウザーの組版で画像にする。文言を変えたら実行し直す。

    python video/promo/bake.py [type|cards]

type/  文字の一覧 (atlas.png) と 1 文字ずつの位置 (atlas.json)
cards/ 声のカードの表 (front)、答えの面 (blue)、迷った声の面 (yellow)、使い分けのカードなど
"""
import json, sys
from pathlib import Path
from playwright.sync_api import sync_playwright
import answers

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
TYPE = dict(
    h1a=(104, 900, 1.2, 'お客様の声が、'), h1b=(104, 900, 1.2, '件。'),
    h2=(104, 900, 1.2, '全部は、読みきれない。'),
    h3a=(104, 900, 1.2, '1 件ずつ全部に、'), h3b=(104, 900, 1.2, '<em>AI が答えを付ける。</em>'),
    h4a=(104, 900, 1.2, '人が見るのは、'), h4b=(104, 900, 1.2, '迷った'), h4c=(104, 900, 1.2, '件だけ。'), h4n=(116, 700, 1.0, '<span class="fig">63</span>'),
    sure=(34, 700, 1.5, 'AI が迷わず答えた'), you=(34, 700, 1.5, 'あなたが見る'), ken=(44, 900, 1.2, '件'),
    name=(148, 700, 1.15, '<span style="font-family:Segoe UI;letter-spacing:-.025em">Decision Studio</span>'), tag=(78, 900, 1.3, '置いて、聞くだけ。'),
    s1=(B, 900, 1.3, 'ファイルを、<br>置く。'), s1p=(33, 500, 1.7, 'Excel も CSV も、<br>Word や PDF の文書も。'),
    s2=(B, 900, 1.3, '知りたいことを、<br>書く。'), s2p=(33, 500, 1.7, 'ふだんの言葉で、<br>1 行に 1 つ。'),
    s3=(B, 900, 1.3, '全部に、<br>答えが付く。'), s3p=(33, 500, 1.7, 'まず 20 件でためして、<br>よければ残りも。'),
    s4=(B, 900, 1.3, '見るのは、<br>迷った分だけ。'), s4p=(33, 500, 1.7, 'AI が自信を持てなかったものを、<br>アプリが知らせます。'),
    c1=(B, 900, 1.3, '書類の山も、<br><span class="o">○</span>×で総点検。'), c1p=(33, 500, 1.7, '抜けや不利な条件が、<br>ひと目で分かります。'),
    c2=(B, 900, 1.3, '根拠の一文も、<br>AI が探す。'), c2p=(33, 500, 1.7, '契約書の該当する一文に、<br>線が引かれます。'),
    c3=(B, 900, 1.3, 'どこまで任せるか、<br>数字で決める。'), c3p=(33, 500, 1.7, '人が判断し終えた一覧で、<br>まず答え合わせ。'),
    c4=(B, 900, 1.3, '一度見たものは、<br>もう読まない。'), c4p=(33, 500, 1.7, '前に見た 559 件は飛ばして、<br>新しい分だけを読みます。'),
    c5=(B, 900, 1.3, '危ない操作だけ、<br>止める。'), c5p=(33, 500, 1.7, 'Claude Code が動く直前に、<br>毎回たしかめます。'),
    f1=(104, 900, 1.2, '得意なのは、<em>大量の <span class="o">○</span>× と仕分け。</em>'),
    e1=(40, 700, 1.5, '見本のデータ付き。すぐに試せます。'), e2=(30, 700, 1.5, '<em>Windows 用アプリ　GitHub Releases からダウンロード</em>'),
    e3=(20, 500, 1.6, '<span class="k">AI の判定には GitHub Copilot などのアカウントが必要です。画面のデータはすべて架空で、答えと件数は説明用の例です。</span>'),
    note=(20, 500, 1.4, '<span class="k">画面は実際のアプリ。データは架空、答えと件数は説明用の例です。</span>'),
    digits=(150, 700, 1.0, '<span class="fig">0123456789,</span>'), digitsb=(150, 700, 1.0, '<span class="fig" style="color:#2467b4">0123456789,</span>'),
    m1=(30, 700, 1.5, '件を任せて'), m2=(30, 700, 1.5, '件が、人と同じ判断'), m3=(30, 700, 1.5, '件届いて、あなたが見るのは'), m4=(30, 700, 1.5, '件'), m5=(30, 700, 1.5, '件 ×'), m6=(30, 700, 1.5, '項目'),
)
pill = lambda t: f'<div style="padding:9px 24px 10px;border-radius:99px;background:#14222d;color:#fff;font:700 27px/1.4 JP;white-space:nowrap">{t}</div>'
badge = lambda t, c, k='#fff', w=112: f'<div class="fig" style="width:{w}px;height:112px;border-radius:28px;background:{c};color:{k};font-size:82px;line-height:120px;text-align:center">{t}</div>'
WHOLE = dict(  # 1 枚の絵として動かすもの
    b1=badge(1, '#2467b4'), b2=badge(2, '#2467b4'), b3=badge(3, '#2467b4'), b4=badge(63, '#ffc42e', '#14222d', 150),
    k1=pill('契約書の点検'), k3=pill('過去の判断から作る'), k4=pill('毎朝の新着チェック'), k5=pill('AI の見張り番'),
    mark63='<div style="width:188px;height:128px;border-radius:24px;background:#ffc42e"></div>', mark3='<div style="width:104px;height:116px;border-radius:22px;background:#ffc42e"></div>', line='<div style="width:700px;height:26px;border-radius:5px;background:#ffc42e"></div>',
    brand=f'<div style="display:flex;align-items:center;gap:14px;font:700 28px \'Segoe UI\'">{LOGO.format(44)}Decision Studio</div>',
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
    (out / 'atlas.json').write_text(json.dumps(items, ensure_ascii=False), 'utf8')


W, H = 512, 304  # カード 1 枚 (この 2 倍で書き出す)
def front(r, size=None):
    n = len(r['本文']); s = size or (31 if n < 34 else 27 if n < 62 else 23.5 if n < 84 else 20.5)
    return f'''<div class="card" style="background:#fff"><div style="font:700 15px/1 JP;color:#7b8a95;display:flex;justify-content:space-between"><span>{r['店舗']}</span><span style="font-family:Bahnschrift">{r['番号']}</span></div>
      <div style="margin-top:20px;font:700 {s}px/1.62 JP;color:#14222d">{r['本文']}</div></div>'''
def blue(r, a):
    row = lambda q, v: f'<div style="display:flex;align-items:center;justify-content:space-between;height:72px;border-top:2px solid rgba(255,255,255,.22)"><span style="font:500 24px JP;color:#d3e4f7">{q}</span><b style="font:900 37px JP;color:#fff">{v}</b></div>'
    yes = 'はい' if a['q1']['probability'] > .5 else 'いいえ'
    return f'''<div class="card" style="background:#2467b4;padding-top:24px"><div style="font:700 15px/1 JP;color:#a9c9ec;display:flex;justify-content:space-between;margin-bottom:16px"><span>{r['店舗']}</span><span style="font-family:Bahnschrift">{r['番号']}</span></div>
      {row('解約しそう?', yes)}{row('何についての声?', a['q2']['value'].split('・')[0])}{row('不満の強さは?', a['q3']['value'])}</div>'''
def yellow(r):
    n = len(r['本文']); s = 35 if n < 24 else 30 if n < 44 else 25 if n < 72 else 22
    return f'''<div class="card" style="background:#ffc42e;padding-right:118px"><div style="font:700 16px/1 JP;color:#6b5412">{r['店舗']}</div><div style="margin-top:22px;font:900 {s}px/1.56 JP;color:#14222d">{r['本文']}</div>
      <div style="position:absolute;right:28px;top:26px;width:70px;height:70px;border-radius:50%;background:#14222d;color:#ffc42e;font:900 46px/68px JP;text-align:center">?</div></div>'''
FRONTS, BLUES = 64, 40
SARCASM = ['V-0414', 'V-0512', 'V-0064', 'V-0411', 'V-0023', 'V-0597', 'V-0618', 'V-0094', 'V-0721', 'V-0887', 'V-0795', 'V-0785', 'V-0708', 'V-0125', 'V-0768', 'V-0812', 'V-0854', 'V-0789', 'V-0980', 'V-0342',
  'V-0805', 'V-0090', 'V-0106', 'V-0903', 'V-0817', 'V-0303', 'V-0718', 'V-0346', 'V-0252', 'V-0353', 'V-0561', 'V-0651', 'V-0222', 'V-0135', 'V-0540', 'V-0966', 'V-0234', 'V-0938', 'V-0719', 'V-0679']


def bake_cards(p, out):
    out.mkdir(exist_ok=True)
    rows, ans = answers.voices(); pair = {r['番号']: (r, a) for r, a in zip(rows, ans)}
    ids = json.loads((HERE / 'near.json').read_text('utf8'))
    sure = [k for k in ids if not (pair[k][1]['q1']['unsure'] or pair[k][1]['q2']['unsure'])][:FRONTS]
    p.set_viewport_size(dict(width=W * 4, height=800))
    style = f'<style>{CSS} body {{ display:grid; grid-template-columns:repeat(4,{W}px) }} .card {{ position:relative; width:{W}px; height:{H}px; padding:28px 32px; overflow:hidden }}</style>'
    def sheet(name, cells):
        p.set_content('<html lang="ja">' + style + ''.join(cells)); p.wait_for_timeout(500); p.screenshot(path=out / f'{name}.png', full_page=True)
    sheet('front', [front(pair[k][0]) for k in sure]); sheet('blue', [blue(*pair[k]) for k in sure[:BLUES]]); sheet('yellow', [yellow(pair[k][0]) for k in SARCASM])
    # 主役の 1 枚と、使い分けのカードは大きく作る
    big = p.context.browser.new_page(viewport=dict(width=W, height=H), device_scale_factor=5)
    def one(name, html, w=W, h=H, clear=False):
        big.set_viewport_size(dict(width=w, height=h)); big.set_content(f'<html lang="ja"><style>{CSS} .card {{ position:relative; width:{w}px; height:{h}px; padding:28px 32px; overflow:hidden }}</style>' + html); big.wait_for_timeout(250); big.screenshot(path=out / f'{name}.png', omit_background=clear)
    one('hero-front', front(pair[sure[0]][0])); one('hero-back', blue(*pair[sure[0]]))
    fit = lambda a, b, t, c, k, s, w: f'<div style="width:{w}px;height:460px;padding:52px 50px;background:{c};color:{k}"><div style="font:700 32px/1.4 JP;opacity:.78">{a}</div><div style="font:900 {s}px/1.4 JP;white-space:nowrap;margin-top:4px">{b}</div><div style="font:500 29px/1.8 JP;margin-top:44px;opacity:.86">{t}</div></div>'
    one('fit1', fit('計算は', 'プログラムに', '合計、日付、重複。<br>正解が決まるもの。', '#fff', '#14222d', 52, 440), 440, 460)
    one('fit2', fit('文章は', 'チャット AI に', '返信文、要約、報告書。<br>じっくり書くもの。', '#fff', '#14222d', 52, 440), 440, 460)
    one('fit3', fit('大量の <span class="o">○</span>× と仕分けは', 'Decision Studio に', '怒っている? どの部署? 急ぎ? 条項はある?<br>抜き取りだった確認を、全件に。', '#2467b4', '#fff', 66, 740), 740, 460)
    one('file', '''<div style="width:420px;height:150px;background:#fff;display:flex;align-items:center;gap:24px;padding:0 32px"><svg viewBox="0 0 40 48" style="width:70px"><path d="M4 0h22l12 12v32a4 4 0 0 1-4 4H4a4 4 0 0 1-4-4V4a4 4 0 0 1 4-4z" fill="#1d8f5a"/><path d="M26 0l12 12H30a4 4 0 0 1-4-4z" fill="#bfe6d1"/><path d="M9 22h20M9 29h20M9 36h20M16 22v14M23 22v14" stroke="#fff" stroke-width="2"/></svg><div><div style="font:900 34px/1.4 JP">お客様の声.csv</div><div style="font:700 24px/1.4 JP;color:#5b6b77">1,000 件</div></div></div>''', 420, 150)
    one('cursor', '<svg viewBox="-2 -2 30 38" style="width:150px;height:190px"><path d="M3 2l21 18.5-9.6.9 5.4 10.4-4.3 2.1-5.3-10.5L3 30z" fill="#14222d" stroke="#fff" stroke-width="2.6" stroke-linejoin="round"/></svg>', 150, 190, True)
    one('logo', '<div style="width:320px;height:320px;background:linear-gradient(135deg,#4a93e6,#1a4f93)"></div>', 320, 320)
    one('stop', '<div style="width:300px;height:110px;border-radius:26px;background:#d93a3a;color:#fff;font:900 58px/104px JP;text-align:center">止めた</div>', 300, 110, True)
    big.close()


if __name__ == '__main__':
    what = sys.argv[1:] or ['type', 'cards']
    with sync_playwright() as pw:
        b = pw.chromium.launch(args=['--force-color-profile=srgb']); p = b.new_page(device_scale_factor=2)
        if 'type' in what: bake_type(p, HERE / 'type')
        if 'cards' in what: bake_cards(p, HERE / 'cards')
        b.close()
