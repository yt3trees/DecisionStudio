"""紹介動画の演出。時刻はすべて小節で書く (1 小節 = 108 BPM の 4 拍)。scene(秒) がその瞬間の中身を返す。

机の上に場面を離して置き、カメラが飛んで移る。緑は ○、赤は ×、黄は AI が迷った箇所。
冒頭から修正まで、F-104 の再実行手順を追う。
"""
import json
from pathlib import Path
import numpy as np
from engine import *

from timing import BAR, END, bar, sec
BOX = json.loads((HERE / 'shots/boxes.json').read_text('utf8'))
BLUE, YELLOW, RED, UNLIT = '#2467b4', '#ffc42e', '#d93a3a', .62  # UNLIT: 画面の板は光の色に染まりにくくする
clamp = lambda x: np.clip(x, 0., 1.); mix = lambda a, b, k: a + (b - a) * k
line = lambda x: x; out = lambda x: 1 - (1 - x) ** 4; expo = lambda x: 1 - 2. ** (-10 * x) * (1 - x); soft = lambda x: np.where(x < .5, 4 * x ** 3, 1 - (-2 * x + 2) ** 3 / 2); sine = lambda x: .5 - np.cos(np.pi * x) / 2; inn = lambda x: x * x * x
back = lambda x: 1 + 2.4 * (x - 1) ** 3 + 1.4 * (x - 1) ** 2
seg = lambda b, a, z, e=soft: e(clamp((b - a) / (z - a)))
bump = lambda b, a, d: np.sin(np.pi * clamp((b - a) / d))
settle = lambda b, a, f=5., d=5.: np.where(b < a, 0., np.exp(-np.maximum(b - a, 0) * d) * np.sin(np.maximum(b - a, 0) * f * 2 * np.pi))  # 着地の揺れ
rng = np.random.default_rng(20261226)
CUES = []
def cue(b, kind, v=1., pan=0., n=0, d=0.):
    """効果音の合図。b: 小節。v: 強さ。pan: 左右。n: 音の高さの番号。d: 長さ (小節)。"""
    CUES.append(dict(t=round(float(sec(b)), 4), kind=kind, v=round(float(v), 4), pan=round(float(np.clip(pan, -1, 1)), 3), n=int(n), d=round(float(d * BAR), 4)))

PATHS = {}
def cam(b, keys):
    """keys: [(小節, at, zoom, pitch, yaw, lens, shift), ...]。通過点を、行き過ぎのないなめらかな曲線 (PCHIP) でつなぐ。zoom は対数で動かす。"""
    if keys[-1][0] not in PATHS:
        x = np.array([k[0] for k in keys]); y = np.array([[*k[1], np.log(k[2]), *k[3:6], *k[6]] for k in keys], 'f8'); h = np.diff(x)[:, None]; d = np.diff(y, axis=0) / h; m = np.zeros_like(y); m[0], m[-1] = d[0], d[-1]
        if len(x) > 2: w1, w2 = 2 * h[1:] + h[:-1], h[1:] + 2 * h[:-1]; ok = d[1:] * d[:-1] > 0; q = np.where(ok, d[:-1], 1), np.where(ok, d[1:], 1); m[1:-1] = np.where(ok, (w1 + w2) / (w1 / q[0] + w2 / q[1]), 0)
        PATHS[keys[-1][0]] = x, y, m
    x, y, m = PATHS[keys[-1][0]]; b_ = float(np.clip(b, x[0], x[-1])); i = int(np.clip(np.searchsorted(x, b_, 'right') - 1, 0, len(x) - 2)); h = x[i + 1] - x[i]; u = (b_ - x[i]) / h
    v = (2 * u ** 3 - 3 * u * u + 1) * y[i] + (u ** 3 - 2 * u * u + u) * h * m[i] + (3 * u * u - 2 * u ** 3) * y[i + 1] + (u ** 3 - u * u) * h * m[i + 1]
    return Cam(at=v[:3], zoom=float(np.exp(v[3])), pitch=float(v[4]) + .5 * np.sin(b * 1.9), yaw=float(v[5]) + .6 * np.cos(b * 1.43), lens=float(v[6]), shift=(float(v[7]), float(v[8])))

# ---------- 文字 ----------
def say(s, id, x, y, a, z, b, scale=1., align='l', step=.011, rise=54, dur=.26):
    """1 文字ずつ下から起き上がる。x, y は左上 (align='c' なら中央上)。"""
    if not a <= b < z: return
    T = TYPE[id]; x0 = x - (T['w'] * scale / 2 if align == 'c' else T['w'] * scale if align == 'r' else 0); o = float(seg(b, z - .11, z, lambda v: v * v))
    for n, c in enumerate(T['chars']):
        i = clamp((b - a - n * step) / dur); e = float(expo(i))
        s.ink.glyph(c, x0 + (c['x'] + c['w'] / 2) * scale, y + (c['y'] + c['h'] / 2) * scale + (1 - e) * rise * scale - o * 34, scale, scale * (.35 + .65 * e), 0, float(clamp(i * 3.2)) * (1 - o), .5 * (1 - e))
    return x0, T['w'] * scale
def digits(s, text, x, y, scale=1., align='l', a=1., id='digits', gap=0):
    C = {c['c']: c for c in TYPE[id]['chars']}; W = C['0']['w']; w = lambda ch: C[ch]['w'] * (.62 if ch == ',' else 1.) + gap; total = sum(w(ch) for ch in text) * scale; x -= dict(l=0, c=total / 2, r=total)[align]
    for ch in text: s.ink.glyph(C[ch], x + w(ch) * scale / 2, y + C[ch]['h'] * scale / 2, scale, scale, 0, a); x += w(ch) * scale
    return total
def pop(s, id, x, y, a, z, b, scale=1.):
    """1 枚の絵を弾ませて出す。x, y は左上。"""
    if not a <= b < z: return
    T = TYPE[id]; k = float(back(clamp((b - a) / .22))); o = float(seg(b, z - .11, z, lambda v: v * v)); s.ink.whole(id, x + T['w'] * scale / 2, y + T['h'] * scale / 2 - o * 34, scale * mix(.5, 1, k), float(clamp((b - a) / .07)) * (1 - o))

# ---------- 画面の板 ----------
class Panel:
    """実際の画面を貼った板。座標は撮影時の CSS 画素。"""
    def __init__(s, pos, css, scale, z=18., thick=16., crop=None): s.pos, s.css, s.s, s.thick, s.crop = np.array([*pos, z], 'f8'), css, scale, thick, crop or (0, 0, *css); s.c = np.array([s.crop[0] + s.crop[2] / 2, s.crop[1] + s.crop[3] / 2])
    def at(s, px, py, lift=0.): return s.pos + np.array([(px - s.c[0]) * s.s, -(py - s.c[1]) * s.s, s.thick / 2 + lift])
    def uv(s, x, y, w, h, css=None): W, H = css or s.css; return x / W, y / H, w / W, h / H
    def body(s, dz=0., alpha=1., rot=None): x, y, w, h = s.crop; return slabs(1, pos=s.pos + [0, 0, dz], size=(w * s.s, h * s.s, s.thick), radius=16 * s.s, bevel=2.2, rough=.3, unlit=UNLIT, spec=.6, front='#f5f5f5', back='#e8ebee', lf=-2, uv=s.uv(x, y, w, h), alpha=alpha, rot=rot)
    def piece(s, x, y, w, h, lift=0., scale=1., alpha=1., radius=7., thick=5., rot=None, tint=None, css=None, front='#ffffff', off=(0, 0), uv=None, unlit=UNLIT): return slabs(1, pos=s.at(x + w / 2 + off[0], y + h / 2 + off[1], lift + thick / 2), size=(w * s.s * scale, h * s.s * scale, thick), radius=radius * s.s * scale * .5, bevel=min(1.6, thick * .4), rough=.3, unlit=unlit, spec=.6, front=tint or front, back='#dfe3e7', lf=-3 if tint else -2, uv=uv or s.uv(x, y, w, h, css), alpha=alpha, rot=rot)
    def patch(s, x, y, w, h, colour='#f5f5f5'): return slabs(1, pos=s.at(x + w / 2, y + h / 2, .8), size=((w + 3) * s.s, (h + 3) * s.s, 1), radius=6, bevel=.3, unlit=UNLIT, spec=.6, front=colour)  # 浮かせた部品の、元の絵を隠す
    def frame(s, x, y, w, h, pad=5., width=3.4, lift=6., colour=YELLOW, k=1., alpha=1.): g_ = mix(1.22, 1., k); return slabs(1, pos=s.at(x + w / 2, y + h / 2, lift), size=((w + pad * 2) * s.s * mix(1.1, 1., k), (h + pad * 2) * s.s * g_, 6), radius=(pad + 6) * s.s * .8, bevel=1.5, front=colour, back=colour, frame=width * s.s, alpha=alpha, unlit=.3)
    def pointer(s, S, b, moves, clicks=(), z=46., size=1.):
        if not moves[0][0] <= b < moves[-1][0]: return
        i = max(k for k, m in enumerate(moves) if b >= m[0]); a, c = moves[i], moves[min(i + 1, len(moves) - 1)]; k = float(seg(b, a[0], c[0])); p = mix(np.array(a[1:3], 'f8'), np.array(c[1:3], 'f8'), k)
        press = max([0., *[1 - abs(b - t) / .06 for t in clicks]]); vis = min(clamp((b - moves[0][0]) / .08), clamp((moves[-1][0] - b) / .08)); w = 66 * size; S.add(slabs(1, pos=s.at(*p, z * (1 - .8 * press)) + [w * .30, -w * .52, 0], size=(w, w * 190 / 150, 2), radius=.5, bevel=.3, front='#ffffff', lf=-2, cut=1, spec=0, unlit=.6, alpha=float(vis), rot=euler(0, 0, 0)), 'cards/cursor')

def pick(b, table): return max((r for r in table if b >= r[0]), key=lambda r: r[0], default=table[0])

# 冒頭の30冊。F-104を中央に置き、同じカードを裏返して結果を見せる。
N = 30
I = np.arange(N)
order = np.arange(N)
order[3], order[15] = 15, 3
hx, hy = (order % 6 - 2.5) * 168., (2 - order // 6) * 106.
rank = np.argsort(np.argsort(np.hypot(hx - 84, hy)))
LAND = np.where(rank == 0, -1., 1.48 + rank * .035)
WAVE = 4.12 + rank * .044
LOGO, LS, BARW, BARY = np.array([0., 190.]), 320., 700., -326.
# ロゴのモザイクは書類の数とは独立。
J = rng.random((1024, 6))
YOU = np.arange(1024) >= 961
K = np.arange(1024) % 961
MOS = np.stack([-160 + (K % 31 + .5) * LS / 31, 350 - (K // 31 + .5) * LS / 31], 1)

def review_cards(s, b):
    fall = 1 - seg(b, LAND - .46, LAND, out)
    flip = seg(b, WAVE, WAVE + .36)
    leave = seg(b, 7.64 + rank * .006, 8.08 + rank * .006, inn)
    pos = np.stack([hx + fall * 500, hy - 670 * leave,
                    2 + fall * 320 + 57 * np.sin(flip * np.pi) + leave * 180], 1)
    # 表裏とも文字を正立させる。
    rot = euler(180 * (flip - (flip > .5)), 38 * fall, -16 * fall + 40 * leave)
    faces = np.where(flip > .5, LAYER['results'], LAYER['review']) + I
    visible = (fall < 1) & (leave < 1)
    pieces = slabs(N, pos=pos, rot=rot, size=(152,90.25,3), radius=6, bevel=.8,
                   unlit=.46, lf=faces)
    if visible.any(): s.add(pieces[visible])

def gather(b, a0):
    """冒頭と最後に、机の外から小さなタイルが集まってロゴになる。"""
    a = a0 + .40 * J[:, 1]; m = clamp((b - a) / .52); e = soft(m); th = J[:, 2] * 6.283 + (1 - e) * 2.2; R = (1 - e) * (1500 + 700 * J[:, 3]); T = np.where(YOU[:, None], np.stack([-BARW / 2 + (K + .5) * BARW / 63, np.full(len(K), BARY), np.full(len(K), 4.)], 1), np.concatenate([MOS, np.full((len(K), 1), 24.)], 1))
    pos = T + np.stack([np.cos(th) * R, np.sin(th) * R * .8, np.sin(m * np.pi) * (300 + 500 * J[:, 4])], 1); size = mix(np.array([70., 42., 3.]), np.where(YOU[:, None], [BARW / 63 + .6, 26, 6.], [LS / 31 + .3, LS / 31 + .3, 44.]), e[:, None]); f = 1 - e
    return pos, size, euler(180 + f * 400 * (J[:, 4] - .5), f * 400 * (J[:, 5] - .5), f * 300 * (J[:, 1] - .5)), mix(3., .8, e), ~((b > a0 + .93) & ~YOU) & (m > 0)
def mosaic(s, b, start):
    pos, size, rot, radius, visible = gather(b, start)
    if visible.any():
        pieces = slabs(len(K), pos=pos, size=size, rot=rot, radius=radius, bevel=.7,
                       back=np.where(YOU[:,None], linear(YELLOW), linear(BLUE)))
        s.add(pieces[visible], mesh='low')

def rod(p, q, r, z, h, colour='#ffffff'):
    p, q = np.array(p), np.array(q); d = q - p; return slabs(1, pos=(*(p + q) / 2, z), rot=euler(0, 0, np.degrees(np.arctan2(d[1], d[0]))), size=(np.hypot(*d) + 2 * r, 2 * r, h), radius=r, bevel=r * .55, rough=.22, front=colour, back=colour, spec=1.2)
def emblem(s, b, at, size=LS, pop_=1., rise=1., alpha=1.):
    """立体のロゴ。青い台に、白い輪と線を載せる。"""
    k = size / 32; c = lambda x, y: (at[0] + (x + 4 - 16) * k, at[1] - (y + 4 - 16) * k); z = 46 * size / 320; o = []
    s.add(slabs(1, pos=(*at, z / 2 + 1), size=(size * pop_, size * pop_, z), radius=8 * k * pop_, bevel=7 * size / 320, rough=.16, spec=1.5, front='#ffffff', back=BLUE, lf=-2, alpha=alpha), 'cards/logo')
    if rise <= 0: return
    h = 15 * size / 320; zz = z + 1 + h * (rise - .5) * 1.0
    for x, y in [(5, 12), (12, 5.5), (12, 18.5), (19, 12)]:
        n = 44; t = np.arange(n) / n * 2 * np.pi; R = 2.4 * k; X, Y = c(x, y); o.append(slabs(n, pos=np.stack([X + R * np.cos(t), Y + R * np.sin(t), np.full(n, zz)], 1), rot=euler(0, 0, np.degrees(t) + 90), size=(2 * np.pi * R / n + 2.2 * k * .72, 2.2 * k, h), radius=1.1 * k * .72, bevel=1.1 * k * .55, rough=.22, front='#ffffff', back='#ffffff', spec=1.2, alpha=alpha))
    for p, q in [((7.2, 10.6), (9.9, 7.4)), ((7.2, 13.4), (9.9, 16.6)), ((14.1, 7.4), (16.8, 10.6)), ((14.1, 16.6), (16.8, 13.4))]: a = rod(c(*p), c(*q), 1.1 * k, zz, h); a[:, 32] = alpha; o.append(a)
    s.add(np.concatenate(o))

# ========== カメラ ==========
FIT, HOME_, LIST, SEND, SHEET, LOOK, SAVE, AGAIN, USES, START_ = np.array([3072., 0, 0]), (6240., -400.), (9000., 0.), (11600., -600.), (14400., -1600.), (17700., -600.), (20300., 0.), (23700., -800.), np.array([37440., -1008., 0]), np.array([40608., -1008., 0])  # カードを並べる 3 か所は、机の点の間隔 48 の倍数
SIZE = (1280, 720); home, listed, send, look_, save, again = (Panel(p, SIZE, 1.5) for p in (HOME_, LIST, SEND, LOOK, SAVE, AGAIN)); sheet = Panel(SHEET, tuple(BOX['sheet.size']), 1.5); book = Panel((SAVE[0] + 150, SAVE[1] - 1750), (1350, 1000), 1.5, crop=(0, 0, 1350, 942))
CELLS = BOX['sheet.cells']; HERO = next(c for c in CELLS if c['row'] == 3 and c['col'] == 1); SP = sheet.at(HERO['x'] + 37, HERO['y'] + 16); SEEN = BOX['look.cells']; ASK = next(c for c in SEEN if c['row'] == 3 and c['col'] == 4); AP = look_.at(ASK['x'] + 38, ASK['y'] + 16)
DP, EP = SP + np.array([560., -420., 90.]), AP + np.array([420., -80., 90.]); PILE = np.array([AGAIN[0] + 60, AGAIN[1] - 1450, 0.])
L, W_ = (380, -60), (0, -45)  # 見たい点を置く場所: 左に見出しがあるとき、画面いっぱいに使うとき
REVIEW = np.array([28800., -768., 0.])
FOCUS = np.array([84., 0., 0.])
BOX.update(json.loads((HERE / 'shots/pipe-boxes.json').read_text('utf8')))
ask_pipe = Panel((31728., -768.), (1520, 850), 1.5, crop=(369, 167, 778, 348))
flow = Panel((34560., -960.), (1520, 850), 1.5, crop=(16, 130, 1014, 653))
TOUR = [
    (-.1, FOCUS, 6.65, 13, -4, 4, (0, 38)), (1.14, FOCUS, 6.40, 7, -2, 4, (0, 38)),
    (2.6, (0,0,0), 1.15, 16, -4, 3, (0, 45)), (3.94, (0,0,0), 1.16, 9, 1, 3, (0, 42)),
    (5.65, (0,0,0), 1.16, 8, 0, 3, (0, 42)), (6.37, FOCUS, 6.72, 8, -3, 3, (0, 40)),
    (7.65, FOCUS, 6.84, 4, 1, 3, (0, 40)),
    (8.36, (0, 0, 0), 1., 9, 0, 3, (0, 0)), (10.02, (0, 0, 0), 1.06, 6, 1.5, 3, (0, 0)),
    (10.36, FIT, .93, 18, -3, 5, (0, 20)), (12.9, FIT, .97, 8, 1, 5, (0, 20)),
    (13.26, home.at(635, 330), .98, 24, -8, 6, L), (14.6, home.at(635, 300), 1.0, 13, -4, 6, L), (15.3, home.at(600, 335), 1.1, 10, -3, 5, L), (16.9, home.at(600, 345), 1.13, 7, -2, 5, L),
    (17.28, listed.at(308, 362), 1.28, 15, -4, 4, L), (19.96, listed.at(330, 360), 1.38, 5, -1, 4, L), (20.8, listed.at(320, 376), 1.28, 6, -1, 5, L), (21.24, listed.at(635, 455), .96, 12, -2, 4, W_), (22.9, listed.at(635, 455), .98, 6, 0, 4, W_),
    (23.28, send.at(330, 322), 1.47, 12, -3, 4, L), (24.68, send.at(326, 315), 1.56, 5, -1, 4, L),
    (25.1, send.at(673, 315), 1.61, 5, -1, 4, L), (26.19, send.at(676, 315), 1.65, 5, -1, 4, L),
    (26.65, send.at(229, 315), 1.60, 5, -1, 4, L), (27.88, send.at(225, 315), 1.65, 5, -1, 4, L),
    (28.24, sheet.at(560, 690), 1.02, 30, -9, 6, L), (28.7, sheet.at(570, 740), .96, 22, -6, 5, L), (29.6, sheet.at(620, 760), .52, 14, -4, 3, L), (30.3, sheet.at(640, 730), .355, 7, -2, 2, (340, -85)), (32.86, sheet.at(640, 730), .36, 3, 0, 2, (340, -85)),
    (33.26, SP + [170, -30, 0], 1.45, 22, -7, 7, L), (33.62, SP + [170, -40, 0], 1.5, 18, -5, 7, L), (34.05, DP, .815, 11, -3, 4, L), (36.4, DP, .845, 4, -1, 4, L),
    (36.76, look_.at(464, 215), 1.10, 22, -7, 6, L), (37.1, look_.at(464, 215), 1.12, 16, -5, 5, L), (37.48, look_.at(573, 377), .93, 11, -3, 4, L), (38.06, look_.at(573, 377), .95, 9, -2, 4, L), (38.48, EP, .815, 11, -3, 4, L), (39.96, EP, .835, 6, -1, 4, L), (40.36, look_.at(415, 162), 1.42, 12, -4, 5, L), (41.4, look_.at(415, 162), 1.47, 6, -1, 5, L),
    (41.66, save.at(700, 200), 1.15, 20, -6, 6, L), (41.96, save.at(700, 200), 1.17, 15, -4, 5, L), (42.44, book.at(560, 380), .70, 18, -5, 4, L), (42.72, book.at(580, 370), .71, 14, -4, 4, L), (43.08, book.at(675, 322), .90, 9, -1, 4, W_), (43.92, book.at(675, 322), .915, 5, 0, 4, W_),
    (44.28, again.at(980, 220), 1.05, 22, -7, 6, L), (44.9, again.at(980, 220), 1.08, 11, -3, 5, L), (45.95, again.at(980, 220), 1.1, 8, -2, 5, L), (46.34, PILE + [0, 20, 0], .92, 34, -8, 5, L), (47.2, PILE + [0, 20, 0], .96, 28, -4, 5, L), (47.6, again.at(420, 242), .99, 12, -3, 5, L), (48.92, again.at(420, 242), 1.02, 6, -1, 5, L),
    (49.28, REVIEW, 1.21, 15, -5, 4, L), (52.87, REVIEW, 1.30, 5, -1, 4, L),
    (53.38, REVIEW, 1.21, 12, 4, 4, L), (56.92, REVIEW, 1.30, 6, 1, 4, L),
    (57.31, ask_pipe.pos, 1.25, 14, -5, 4, (0, 24)), (59.92, ask_pipe.pos, 1.31, 6, -1, 4, (0, 24)),
    (60.29, flow.at(416, 416), 1.18, 13, -3, 5, W_), (61.88, flow.at(416, 426), 1.23, 6, -1, 4, W_),
    (62.24, flow.at(135, 427), 1.78, 9, -3, 4, L), (62.92, flow.at(139, 427), 1.82, 6, -1, 4, L),
    (63.27, flow.at(483, 427), 1.87, 7, 2, 4, L), (63.92, flow.at(490, 427), 1.90, 6, 1, 4, L),
    (64.23, flow.at(704, 422), 2.03, 7, -2, 4, L), (65.18, flow.at(704, 422), 2.08, 6, 0, 4, L),
    (65.5, flow.at(872, 549), 1.55, 6, 1, 4, L), (66.47, flow.at(872, 549), 1.59, 4, 0, 4, L),
    (66.84, flow.at(761, 344), 1.75, 8, -2, 4, L), (68.0, flow.at(761, 344), 1.77, 6, -1, 4, L),
    (68.3, flow.at(761, 442), 1.78, 6, -1, 4, L), (69.36, flow.at(761, 442), 1.8, 5, 0, 4, L),
    (69.8, flow.at(510, 423), 1.09, 9, -2, 4, W_), (72.92, flow.at(510, 423), 1.13, 6, 0, 4, W_),
    (73.3, USES, .93, 18, -3, 5, (0, 20)), (76.92, USES, .975, 7, 1, 5, (0, 20)),
    (77.3, START_, .93, 18, -3, 5, (0, 20)), (80.0, START_, .975, 9, 1, 5, (0, 20)), (80.5, START_, .8, 9, 3, 5, (0, 20))]  # 80.0 からは ending() が、同じ動きを原点で引き継ぐ

TOUR = [(b, at, z, p * .8, y * .45, *r) if 13 < b < 71 else (b, at, z, p, y, *r) for b, at, z, p, y, *r in TOUR]  # 画面の文字を読む間は、さらに正面に近づける

# ========== 題名 ==========
def title(s, b, t0, end=False):
    k = float(back(clamp((b - t0 + .06) / .26))); emblem(s, b, LOGO, pop_=mix(.9, 1, k), rise=float(back(clamp((b - t0 - .05) / .26))) if b > t0 + .05 else 0.)
    x, y, k = s.cam.project((0, -128, 0)); T = TYPE['name']; z = 10.04 if not end else 99
    say(s, 'name', x, y - T['h'] * k / 2, t0 + .06, z, b, scale=k, align='c', step=.012); x, y, k = s.cam.project((0, -292, 0)); T = TYPE['tag']; say(s, 'tag', x, y - T['h'] * k / 2, t0 + .3, z, b, scale=k, align='c', step=.02)
    if not end: say(s, 'desc', 960, 932, t0 + .62, z, b, align='c', step=.006, rise=24)
    s.white = .35 * float(np.exp(-max(b - t0, 0) * 12)) if b > t0 else 0

# ========== 使い方 ==========
def rain(s, P, chips, t, b, shot_, css, spin=90, fall=560, thick=4.5, dur=.2, seed=0, lift=None, tint=None):
    """札が 1 枚ずつ、正しい位置に落ちてくる。lift: 札ごとの浮かせ具合。tint: 札ごとの色 (元の絵に掛ける)。"""
    r = np.random.default_rng(seed).random((len(chips), 4)); u = clamp((b - t + dur) / dur); f = 1 - u; ok = u > 0; up = np.zeros(len(chips)) if lift is None else lift
    if not ok.any(): return
    c = np.array([[q['x'], q['y'], q['w'], q['h']] for q in chips]); p = np.stack([P.pos[0] + (c[:, 0] + c[:, 2] / 2 - P.c[0]) * P.s, P.pos[1] - (c[:, 1] + c[:, 3] / 2 - P.c[1]) * P.s, P.pos[2] + P.thick / 2 + thick / 2 + .3 + fall * f ** 1.4 + up * 22], 1); p[:, 0] += f * 140 * (r[:, 0] - .5); p[:, 1] += f * 120 * (r[:, 1] - .5)
    a = slabs(len(chips), pos=p, rot=euler(f * spin * (r[:, 2] - .5) * 2, f * spin * (r[:, 3] - .5) * 2, f * 40 * (r[:, 0] - .5)), size=np.concatenate([c[:, 2:] * P.s * (1 + .12 * up[:, None]), np.full((len(c), 1), thick)], 1), radius=5 * P.s, bevel=1.3, rough=.3, unlit=UNLIT, spec=.6, front='#ffffff' if tint is None else tint, back='#dfe5ea', lf=-2 if tint is None else -3, uv=np.stack([c[:, 0] / css[0], c[:, 1] / css[1], c[:, 2] / css[0], c[:, 3] / css[1]], 1)); s.add(a[ok], shot_, mesh='low')
SKY = '#3f8ae0'
def mark(s, P, b, box, a, z, colour=SKY, pad=5., lift=6.):
    """見てほしい所を囲む。"""
    if a <= b < z: s.add(P.frame(*box, pad, 3.4, lift, colour, float(seg(b, a, a + .18, back)), min(float(seg(b, a, a + .06, line)), 1 - float(seg(b, z - .12, z, line)))))
mid = lambda q: (q[0] + q[2] * .5, q[1] + q[3] * .62)
def column(s, b, badge, h, a, z, y=300):
    """左の見出し。badge は番号か札。"""
    T = TYPE[badge]; pop(s, badge, 104, y - T['h'] - 30, a, z, b); say(s, h, 104, y, a + .05, z, b)

DROPPED, OPEN = 14.62, 16.72
def ask_home(s, b):
    dip = -9 * float(settle(b, DROPPED - .01, 2.6, 7))
    if DROPPED <= b < DROPPED + .08: s.add(home.body(dip), 'home', 'home-file', float(seg(b, DROPPED, DROPPED + .08, line)))
    else: s.add(home.body(dip), 'home' if b < DROPPED else 'home-file')
    if 13.5 < b < DROPPED + .08: # ファイルを運んで落とす
        k = float(seg(b, 13.55, 14.42)); d = float(seg(b, 14.50, DROPPED, inn)); e = home.at(1330, 520, 0); t = home.at(635, 218, 0); p = mix(e, t, k); p[2] += mix(190, 16, d); a = 1 - float(seg(b, DROPPED, DROPPED + .07, line)); R = euler(mix(16, 0, d) * (1 - k * .4), mix(-24, 0, k), mix(-14, -2, k) * (1 - d)); s.add(slabs(1, pos=p, rot=R, size=(470, 150, 9), radius=20, bevel=2.4, rough=.3, unlit=UNLIT, front='#ffffff', back='#ffffff', lf=-2, alpha=a), 'cards/file')
        s.add(slabs(1, pos=p + R @ np.array([70, -74, 26]), rot=R, size=(64, 81, 2), radius=.5, bevel=.3, front='#ffffff', lf=-2, cut=1, spec=0, unlit=.6, alpha=a), 'cards/cursor')
    if 14.1 < b < 15.6: k = float(seg(b, DROPPED, DROPPED + .1)); q, r = BOX['home.drop'], BOX['home-file.files']; mark(s, home, b, [mix(q[n], r[n], k) for n in range(4)], 14.1, 15.6)
    g_ = BOX['home-file.go']; home.pointer(s, b, [(16.25, 560, 420), (16.6, *mid(g_)), (16.78, *mid(g_)), (17.0, 420, 500)], [OPEN]); mark(s, home, b, g_, 16.4, 17.2, BLUE, 4)

UNFOLD, ADD = 17.62, 20.76; LINE = [18.0 + .075 * n for n in range(12)]
def ask_list(s, b):
    frame = 'list-0' if b < UNFOLD else 'list-1' if b < 18 else 'list-questions' if b < 20.08 else 'list-2' if b < ADD + .03 else 'list-3'
    s.add(listed.body(), frame)
    mark(s, listed, b, BOX['list-0.box'][:2] + [420, 32], 17.34, UNFOLD + .1, SKY, 2)
    mark(s, listed, b, BOX['list-questions.first'], 18.12, 20.04, SKY, 3)
    g_ = BOX['list-2.add']
    mark(s, listed, b, g_, 20.18, ADD + .04, BLUE, 4)
    listed.pointer(s, b, [(17.24, 420, 420), (17.54, 180, 272), (17.68, 180, 272), (17.95, 420, 360)] if b < 18 else [(20.2, 420, 540), (20.62, *mid(g_)), (20.82, *mid(g_)), (21.0, 300, 660)], [UNFOLD, ADD])
    if b > 21.1:
        for c in CELLS[:12]: # 見出しの 12 列が、順に浮く
            t = 21.24 + .05 * c['col']; k = float(seg(b, t, t + .18, back)); x, w = c['x'] - 4, c['w'] + 8
            if b > t: s.add(listed.piece(x, BOX['list-3.head'][1], w, 48, lift=1 + 16 * k, scale=1 + .05 * k, radius=8, thick=6, tint='#cfe3f8'), 'list-3')

SEND_AT = 27.74
def ask_send(s, b):
    s.add(send.body(), 'send')
    first, count, _, cols = BOX['send.rows']
    mark(s, send, b, [first[0], first[1]-14, count[0]+count[2]-first[0], 33], 23.44, 24.83)
    mark(s, send, b, [cols[0], cols[1]-14, cols[2], 35], 25.02, 26.25)
    button = BOX['send.ok']
    mark(s, send, b, button, 26.66, 28.1)
    send.pointer(s, b, [(27.11, 326, 415), (27.6, *mid(button)), (27.82, *mid(button)), (28, 215, 472)], [SEND_AT])

CELLT = np.array([(28.42 + 1.10 * (c['row'] / 19) ** .8 if c['row'] < 20 else 29.70 + .30 * (c['row'] - 20) / 9) + .16 * (c['col'] - 1) / 11 for c in CELLS]); KIND = np.array([{'○': 0, '×': 1, '？': 2}[c['text']] for c in CELLS]); MANY = [int((KIND == k).sum()) for k in range(3)]; TALL = {}
GLOW = linear('#ffffff'), linear('#ff9f98'), linear('#ffc02a'); SHOWN = (30.42, 30.84, 31.26)  # ○ × ？ の件数を出す時刻
FIND, FD, LINES = 34.42, BOX['found.detail'], BOX['found.lines']
def tall(n):
    if n not in TALL: from PIL import Image; TALL[n] = Image.open(HERE / f'shots/{n}.png').height / 3
    return TALL[n]
def slip(s, b, at, a, crop, A, B, t, leave=99.):
    """詳細の紙が、右から滑り込む。leave からは、右へ抜ける。"""
    z = 2.; k = float(seg(b, a, a + .34, out)); p = at + np.array([500, -300, 300.]) * (1 - k) + np.array([1900, -120, 260.]) * float(seg(b, leave, leave + .36, inn)); D = Panel(p[:2], SIZE, z, z=p[2], thick=14, crop=tuple(crop)); s.add(slabs(1, pos=p, rot=euler(10 * (1 - k), -46 * (1 - k), 8 * (1 - k)), size=(crop[2] * z, crop[3] * z, 14), radius=20, bevel=2.4, unlit=UNLIT, spec=.6, front='#f5f5f5', back='#e8ebee', lf=-2, uv=D.uv(*crop)), A, B, float(seg(b, t + .02, t + .08, line))); return D
def ask_sheet(s, b):
    s.add(sheet.body(), 'sheet-bare'); n = int((np.array([t for t, c in zip(CELLT, CELLS) if c['col'] == 12]) <= NOW[0]).sum()); top = f'sheet-b{min(30, n):02d}' if b < 30.3 else 'sheet-end'; h = tall(top); s.add(sheet.piece(0, 60, 1280, min(h, BOX["sheet.grid"][1]) - 61, lift=1.2, radius=0, thick=1.2, css=(1280, h), front='#f5f5f5'), top)
    out_ = 1 - float(seg(b, 32.8, 33.05, line)); up = np.array([0. if k == 0 else float(seg(b, SHOWN[k] + .0006 * i, SHOWN[k] + .16 + .0006 * i, back)) for i, k in enumerate(KIND)]) * out_; col = np.array([mix(GLOW[0], GLOW[k], min(1., max(0., u))) for k, u in zip(KIND, up)])
    if b < 33.3: rain(s, sheet, CELLS, CELLT, b, 'sheet', sheet.css, spin=150, fall=700, thick=6, dur=.24, seed=3, lift=up * 1.6, tint=col)
    else:
        X = (HERO['x'], HERO['y'], HERO['w'], HERO['h']); rest = [c for c in CELLS if c is not HERO and c['row'] < 14]; rain(s, sheet, rest, np.zeros(len(rest)), b, 'sheet', sheet.css, thick=6)
        k = float(seg(b, 33.30, 33.48, back)); s.add(sheet.piece(*X, lift=30 * k, scale=1 + .18 * k, thick=8, radius=9), 'sheet'); s.add(sheet.frame(*X, 5, 3, 30 * k + 8, RED, k, min(1., k)))
    sheet.pointer(s, b, [(33.1, HERO['x'] + 240, HERO['y'] + 150), (33.5, HERO['x'] + 42, HERO['y'] + 18), (33.68, HERO['x'] + 42, HERO['y'] + 18), (33.9, HERO['x'] + 90, HERO['y'] + 70)], [33.6], z=60)
    if b > 33.7:
        D = slip(s, b, DP, 33.7, FD, 'cell', 'found', FIND); g_ = BOX['cell.find']; mark(s, D, b, g_, 34.1, FIND + .06, BLUE, 4)
        if b > 34.05: D.pointer(s, b, [(34.06, 1120, 620), (34.32, *mid(g_)), (34.48, *mid(g_)), (34.8, 1180, 640)], [FIND], z=60)
        for n, (x, y, w, h) in enumerate(LINES): # 蛍光ペン
            t = 34.86 + .42 * n; k = float(seg(b, t, t + (.42 if n == 0 else .24), sine))
            if k > 0: s.add(D.piece(x, y - 1, max(2, w * k), h + 2, lift=.4, radius=3, thick=2, tint='#ffd23c'), 'found')

HIT, SIGHT = 37.02, [c for c in SEEN if c['text'] == '？' and c['y'] < 690]; AWAY, SPOT = 39.98, (441, 95, 109, 30)
def ask_look(s, b):
    s.add(look_.body(-8 * float(settle(b, HIT, 2.6, 8))), 'save' if b < HIT or b >= 40.1 else 'look'); X = BOX['look.tile']
    up = float(seg(b, 36.64, 36.82, back)) * (1 - float(seg(b, HIT - .06, HIT, inn)))
    if b < HIT: s.add(look_.patch(*X)); s.add(look_.frame(*X, 4.5, 3, 40 * up + 4, YELLOW, 1.)); s.add(look_.piece(*X, lift=42 * up + 4, radius=9, thick=7, tint='#ffd873'), 'save')
    elif b < 40.1:
        s.add(look_.frame(*X, 4.5, 3, 4, YELLOW))
        for n, c in enumerate(SIGHT):
            t = 37.36 + .05 * n; k = float(seg(b, t, t + .16, back))
            if b > t: s.add(look_.piece(c['x'], c['y'], c['w'], c['h'], lift=2 + 22 * k, scale=1 + .10 * k, radius=9, thick=8, tint='#ffc93c'), 'look')
    if b < 37.7: look_.pointer(s, b, [(36.55, 760, 330), (36.9, *mid(X)), (37.08, *mid(X)), (37.34, 780, 260)], [HIT - .02], z=90)
    else: look_.pointer(s, b, [(37.74, 720, 600), (38.0, ASK['x'] + 42, ASK['y'] + 18), (38.14, ASK['x'] + 42, ASK['y'] + 18), (38.3, ASK['x'] + 90, ASK['y'] + 70)], [38.08], z=70)
    if 38.16 < b < AWAY + .4:
        D = slip(s, b, EP, 38.16, FD, 'doubt', 'doubt-found', 38.62, AWAY)
        mark(s, D, b, BOX['doubt-found.passage'], 38.78, AWAY, YELLOW, 3)
    if b > 40.2: raised(s, look_, 'save', SPOT, b, 40.3, 41.3, 26.); mark(s, look_, b, SPOT, 40.46, 41.6, BLUE, 6, 34.) # 迷わなかった答えの抜き取り

SAVED = 41.92; ROWN = [4, 5, 6, 7, 8, 13, 14, 22, 23]
def ask_save(s, b):
    if b < 42.8:
        s.add(save.body(), 'save'); X = BOX['save.excel']; mark(s, save, b, X, 41.6, 42.3, BLUE, 4); save.pointer(s, b, [(41.48, 620, 200), (41.78, *mid(X)), (41.98, *mid(X)), (42.2, 860, 160)], [SAVED])
    if b < SAVED: return
    k = float(seg(b, SAVED + .02, SAVED + .46)); a = save.at(769, 29, 40); p = mix(a, book.pos, k); p[2] += 420 * np.sin(np.pi * k); z = mix(.1, 1., k); x, y, w, h = book.crop; s.add(slabs(1, pos=p, rot=euler(30 * np.sin(np.pi * k), 0, -10 * np.sin(np.pi * k)), size=(w * 1.5 * z, h * 1.5 * z, 14), radius=12, bevel=2, rough=.3, unlit=UNLIT, spec=.6, front='#ffffff', back='#ffffff', lf=-2, uv=book.uv(x, y, w, h)), 'excel')
    if b > 43.0:
        for n, r in enumerate(ROWN): # 人が確かめる観点の列
            t = 43.08 + .04 * n; u = float(seg(b, t, t + .16, back)); s.add(book.piece(1235, 71 + 28.05 * (r - 1), 113, 27, lift=.5 + 14 * u, scale=1 + .04 * u, radius=5, thick=5, tint='#ffe08a'), 'excel') if b > t else None

RUN = 45.84; BOOKS = [(-330, 60, 46.38), (0, 60, 46.46), (330, 60, 46.54), (-165, -165, 46.66), (165, -165, 46.74)]
def ask_again(s, b):
    s.add(again.body(), 'again-before' if b < 46.6 else 'again'); X = BOX['again-before.run']; mark(s, again, b, X, 45.3, 46.2, BLUE, 4)
    again.pointer(s, b, [(45.2, 420, 330), (45.66, *mid(X)), (45.9, *mid(X)), (46.2, 380, 300)], [RUN])
    if 45.9 < b < 47.8: # 前に見た 27 冊は奥に積んだまま。新しい分と直した分だけが手前に来る
        n = 27; i = np.arange(n); r = np.random.default_rng(5).random((n, 3)); s.add(slabs(n, pos=np.stack([PILE[0] - 330 + 330 * (i % 3) + 8 * (r[:, 0] - .5), PILE[1] + 330 + 6 * (r[:, 1] - .5), 4 + (i // 3) * 8.4], 1), rot=euler(0, 0, 3 * (r[:, 2] - .5)), size=(290, 180, 8), radius=14, bevel=1.4, front='#b9c6d3', back='#b9c6d3'), mesh='low')
        for n, (x, y, t) in enumerate(BOOKS):
            u = float(clamp((b - t + .3) / .3)); f = 1 - u; d = float(settle(b, t, 3, 9))
            if u > 0: s.add(slabs(1, pos=PILE + [x + 700 * f, y - 200 * f, 9 + 420 * (1 - u ** 1.8) + 6 * abs(d)], rot=euler(f * 60, -f * 50 + 2 * d, -f * 30 + (n % 3 - 1) * 1.2), size=(300, 196, 12), radius=18, bevel=2.4, rough=.28, spec=.8, unlit=.35, front='#ffffff', back='#e6eaee', lf=-2), f'cards/book{n}')
    q = BOX['again.head']; mark(s, again, b, q, 47.7, 49.2, YELLOW, 5)

def compare(s, b):
    k = float(seg(b, 52.86, 53.34))
    s.add(slabs(1, pos=REVIEW + [0,0,12 + 390*np.sin(k*np.pi)],
                rot=euler(180*(k - int(k > .5)),0,0), size=(840,502,16),
                radius=22, bevel=3, unlit=.55, lf=-2), 'cards/before' if k < .5 else 'cards/after')

def raised(s, P, shot_, box, b, t, z=99., lift=20.):
    """画面の部品を浮かせる。z を過ぎたら戻す。"""
    k = float(seg(b, t, t + .18, back)) * (1 - float(seg(b, z, z + .2)))
    if b > t and k > .002: s.add(P.piece(*box, lift=1 + lift * k, scale=1 + .05 * k, radius=14, thick=6), shot_)
# 設計書レビューのパイプライン。送信や実行はせず、設定の例を見せる。
def pipeline(s, b):
    if b < 60.35:
        s.add(ask_pipe.body(), 'pipe-ask')
        mark(s, ask_pipe, b, BOX['pipe-ask.ask'], 57.72, 59.95)
    if b < 59.9: return
    shot = pick(b, [(59.9,'pipe-start'), (62.27,'pipe-input'), (63.33,'pipe-start'),
                    (64.31,'pipe-route'), (65.2,'pipe-add'), (66.57,'pipe-done')])[1]
    s.add(flow.body(), shot)
    for key, start, end in [('input',62.2,63.03),('judge',63.29,64.02),
                            ('lane',64.26,65.15),('teams',66.82,68.1),('excel',68.26,69.51)]:
        box = BOX[('pipe-done.' if key in ('teams','excel') else 'pipe-start.') + key]
        if start <= b < end:
            raised(s, flow, shot, box, b, start, end-.2, 14)
            mark(s, flow, b, box, start, end, SKY, 7, 23)
    flow.pointer(s, b, [(62.03,200,521),(62.24,105,423),(62.37,105,423),(62.73,211,518)],
                 [62.27], z=58)
    flow.pointer(s, b, [(63.05,344,524),(63.3,450,435),(63.44,450,435),(63.78,570,520)],
                 [63.33], z=58)
    # 完成図を左からたどって、条件付きの通知と全件の記録を区別する。
    for box, start in [((33,374,148,110),69.99), ((372,387,148,84),70.55),
                       (BOX['pipe-done.teams'],71.12), (BOX['pipe-done.excel'],71.82)]:
        mark(s, flow, b, box, start, start+.74, SKY, 6)
    plus = mid(BOX['pipe-start.plus'])
    mark(s, flow, b, (770, 513, 279, 72), 65.51, 66.56)
    flow.pointer(s, b, [(64.56,664,490),(65.1,*plus),(65.24,*plus),(65.83,838,534),
                        (66.4,838,534),(66.6,943,619)], [65.2,66.4], z=56)

# ========== 横に並べるカード ==========
THREE = [('cards/fit1', -652, 440, 460, 10.42, -1.6), ('cards/fit2', -178, 440, 460, 10.78, 1.2), ('cards/fit3', 448, 740, 460, 11.62, -.6)]
OTHERS = [(f'cards/use{n + 1}', -672 + 448 * n, 420, 470, 73.42 + .5 * n, r) for n, r in enumerate((-1.2, .8, -.6, 1.2))]
BEGIN = [(f'cards/start{n + 1}', -596 + 596 * n, 560, 430, 77.42 + .5 * n, r) for n, r in enumerate((-1.2, .6, 1.))]
def slide(s, b, cards_, at, leave=99.):
    for name, x, w, h, t, r in cards_: # 横から滑り込む。見出しの上は通らない
        u = clamp((b - t + .34) / .34); f = float((1 - u) ** 2.2); q = leave + (x + 700) * .00012; o = float(seg(b, q, q + .38, inn)); d = float(settle(b, t, 3, 9))
        if u > 0: s.add(slabs(1, pos=at + [x + 1900 * f, -36 - 60 * f - 1500 * o, 14 + 190 * float(np.sin(np.pi * min(1, f))) + 260 * o + 8 * abs(d)], rot=euler(f * 16 - 50 * o, -f * 38 + d * 2, r * .4 - f * 16), size=(w, h, 18), radius=30, bevel=3.2, rough=.26, spec=.8, unlit=.3, front='#ffffff', back='#e6eaee', lf=-2), name)

def ending(s, b):
    s.cam = cam(b, [(77.3, (0, 0, 0), .93, 18, -3, 5, (0, 20)), (80.0, (0, 0, 0), .975, 9, 1, 5, (0, 20)), (80.5, (0, 0, 0), .8, 9, 3, 5, (0, 20)), (81.05, (0, -30, 0), 1., 9, 0, 3, (0, -60)), (83.2, (0, -30, 0), 1.05, 5, 1.5, 3, (0, -60))]); mosaic(s, b, 80.05)
    if b < 80.7: slide(s, b, BEGIN, np.zeros(3), 80.02)
    if b > 80.92: title(s, b, 81.0, True)
    say(s, 'desc', 960, 836, 81.55, 99, b, align='c', step=.005, rise=24); say(s, 'e2', 960, 912, 81.75, 99, b, align='c', step=.004, rise=20); say(s, 'e3', 960, 1000, 81.9, 99, b, align='c', step=.0012, rise=12)

# ========== 文字 ==========
def words(s, b, n):
    """画面に固定した文字。件数は n (コマの時刻) で決めて、1 コマの中で数字が混ざらないようにする。"""
    if b < 2.94: # 最初に全体の冊数を示す
        txt = '30'; G = {c['c']: c['w'] for c in TYPE['digits']['chars']}; wn = sum(G[ch] * (.62 if ch == ',' else 1) for ch in txt); w1, w2 = TYPE['h1a']['w'], TYPE['h1b']['w']; x = 960 - (w1 + wn + w2 + 44) / 2; o = 1 - float(seg(b, 2.84, 2.94, line)); i = float(seg(b, .02, .2, out)); k = 1 + .14 * float(bump(b, 2.5, .16))
        say(s, 'h1a', x, 90, -.12, 2.94, b); digits(s, txt, x + w1 + 14 - wn * (k - 1) / 2, 92 - 34 * (1 - o) - 75 * (k - 1), k, a=o * i, id='digitsb' if n > 2.5 else 'digits'); say(s, 'h1b', x + w1 + wn + 40, 90, -.05, 2.94, b)
    say(s, 'h2', 960, 88, 3.03, 4.0, b, align='c')
    if 4.0 < b < 6: w1, w2 = TYPE['h3a']['w'], TYPE['h3b']['w']; x = 960 - (w1 + w2 + 26) / 2; say(s, 'h3a', x, 88, 4.05, 5.94, b); say(s, 'h3b', x + w1 + 26, 88, 4.40, 5.94, b)
    say(s, 'h4', 960, 84, 6.05, 7.81, b, align='c')
    say(s, 'f1', 960, 96, 10.2, 12.92, b, align='c'); say(s, 'o1', 960, 96, 73.12, 76.92, b, align='c'); say(s, 'g1', 960, 96, 77.12, 80.1, b, align='c')
    for a, z in ((13.12, 20.86), (23.0, 42.72), (44.0, 48.94)): pop(s, 'eg', 104, 58, a, z, b)  # 表を画面いっぱいに見せる間は、重なるので出さない
    for id, a, z in (('1', 13.08, 16.96), ('2', 17.08, 20.86), ('3', 23.08, 27.96), ('4', 28.08, 32.96), ('5', 33.08, 36.46), ('6', 36.58, 41.38), ('7', 41.5, 42.72)): column(s, b, 'b6y' if id == '6' else 'b' + id, 's' + id, a, z)
    column(s, b, 'again', 's8', 44.08, 48.94)
    column(s, b, 'more', 's9', 49.08, 52.92)
    column(s, b, 'eg2', 's10', 53.1, 56.92)
    say(s, 'flowTitle', 960, 77, 57.13, 59.98, b, align='c')
    say(s, 'flowBuild', 960, 77, 60.12, 61.93, b, align='c')
    column(s, b, 'pipeEdit', 'flowRead', 62.07, 63.98)
    column(s, b, 'pipeEdit', 'flowRoute', 64.09, 66.52)
    column(s, b, 'pipeApprove', 'flowNotify', 66.65, 68.12)
    column(s, b, 'pipeApprove', 'flowLog', 68.16, 69.52)
    pop(s, 'pipeTag', 104, 58, 62.08, 69.5, b)
    say(s, 'flowReady', 960, 77, 69.65, 72.97, b, align='c')
    def count(txt, label, y, a, z, scale=.56, id='digitsb', x=104, dy=31):
        if a < b < z: k = float(seg(b, a, a + .2, out)); o = 1 - float(seg(b, z - .11, z, line)); w = digits(s, txt, x, y + 30 * (1 - k), scale, a=k * o, id=id); say(s, label, x + w + 14, y + dy, a + .04, z, b)
    count(f'{int((CELLT <= n).sum())}', 'masu', 600, 28.4, 30.36, .9, dy=68)
    for k in range(3): pop(s, f'k{k + 1}', 104, 572 + 96 * k, SHOWN[k], 32.94, b); count(str(MANY[k]), f'l{k + 1}', 566 + 96 * k, SHOWN[k] + .04, 32.94, .54, 'digits', 204, 27)
    count('27', 'm1', 590, 46.3, 48.92); count('5', 'm2', 690, 46.7, 48.92)
    if 13.1 < b < 56.95: o = min(float(seg(b, 13.1, 13.3, line)), 1 - float(seg(b, 56.8, 56.95, line)), 1 - float(seg(b, 42.74, 42.88, line) * (1 - seg(b, 44.0, 44.15, line)))); [s.ink.glyph(c, 104 + c['x'] + c['w'] / 2, 1022 + c['y'] + c['h'] / 2, 1, 1, 0, o) for c in TYPE['note']['chars']]
    for i, (a, z) in enumerate(SAID): # 下の説明
        if a <= b < z: k = float(seg(b, a, a + .12, out)); s.ink.whole(f'c{i}', 960, 944 + 16 * (1 - k), 1, k * (1 - float(seg(b, z - .07, z, line))))

SAID = json.loads((HERE / 'type/captions.json').read_text('utf8'))
SCENES = [(10.0, 13.3, lambda s, b: slide(s, b, THREE, FIT)), (12.9, 17.3, ask_home), (16.9, 23.3, ask_list), (22.9, 28.3, ask_send), (27.9, 36.8, ask_sheet), (36.4, 41.7, ask_look), (41.3, 44.3, ask_save), (43.9, 49.3, ask_again), (48.9, 57.3, compare), (56.9, 73.3, pipeline), (72.9, 77.3, lambda s, b: slide(s, b, OTHERS, USES)), (76.9, 80.0, lambda s, b: slide(s, b, BEGIN, START_))]
def score():
    """絵の動きと同じ時刻に、効果音の合図を置く。"""
    side = lambda x, w: .75 * x / w
    cue(.02, 'card', .9)
    for i in I:
        if rank[i]: cue(LAND[i], 'card', .55, side(hx[i], 520))
        cue(WAVE[i] + .18, 'flip', .65, side(hx[i], 520))
    cue(2.52, 'boom', .55)
    cue(5.99, 'whoosh', .65)
    cue(7.55, 'riser', .9, d=.78)
    cue(8.33, 'boom', 1.); cue(8.36, 'shine', 1.); cue(8.62, 'pop', .5)
    for b, v in [(10.18, .9), (13.06, .9), (17.06, .9), (21.04, .5), (23.06, .9), (28.06, .9), (29.4, .4), (33.05, .8), (36.56, .9), (38.3, .4), (40.16, .6), (41.46, .8), (42.9, .5), (44.08, .9), (46.14, .7), (47.4, .6), (49.06, .9), (51.12, .4), (53.06, .8), (55.02, .6), (57.08, .85), (60.08, .75), (62.08, .5), (66.62, .5), (69.58, .5), (73.1, .9), (77.1, .9), (80.25, .8)]: cue(b, 'whoosh', v, .25)
    for b in (13.1, 17.1, 23.1, 28.1, 33.1, 36.6, 41.52, 44.1, 49.1, 53.1): cue(b, 'pop', .5, -.45)
    for (_, x, w, h, t, r_) in THREE + OTHERS + BEGIN: cue(t - .16, 'slide', .5, .4); cue(t, 'thud', .7, x / 900)
    cue(11.66, 'shine', .5); cue(13.75, 'whoosh', .35, .5); cue(DROPPED, 'thud', .9, .2)
    for t, p in [(OPEN, .1), (UNFOLD, 0), (ADD, 0), (SEND_AT, .4), (33.6, 0), (FIND, .3), (HIT - .02, .2), (38.08, .1), (SAVED, .3), (RUN, .1)]: cue(t, 'click', 1., p)
    for n, t in enumerate(LINE): cue(t + .1, 'key', .8, .1)
    for n in range(12): cue(21.34 + .05 * (n + 1), 'note', .42, -.4 + .07 * n, n)
    cue(23.4, 'slide', .7, .3)
    for t in (23.75, 24.86, 26.3): cue(t, 'pop', .45, .3)
    for n in range(4): cue(26.4 + .09 * n, 'note', .4, -.4, n)
    for c, t in zip(CELLS, CELLT): cue(t, 'card', .20, .1 + .06 * (c['col'] - 5))
    for n, t in enumerate(SHOWN): cue(t, 'note', .8, -.4, n + 3); cue(t + .02, 'pop', .4, -.4)
    cue(30.3, 'done', .6); cue(33.76, 'slide', .8, .4); cue(34.86, 'marker', 1., .3, d=.42); cue(35.28, 'marker', .8, .1, d=.24)
    cue(36.7, 'pop', .6, .2)
    for n in range(len(SIGHT)): cue(37.44 + .05 * n, 'note', .5, .2 + .1 * (n % 3), n + 2)
    cue(38.24, 'slide', .8, .4); cue(38.7, 'slide', .5, .4); cue(40.38, 'pop', .6, .1); cue(42.1, 'slide', .8, .2); cue(42.4, 'thud', .7, .2)
    for n in range(len(ROWN)): cue(43.16 + .04 * n, 'note', .4, .5, n)
    for x, y, t in BOOKS: cue(t, 'card', .9, x / 700)
    cue(53.1, 'flip', 1.)
    cue(53.34, 'done', .65)
    for t in [62.27, 63.33, 65.2, 66.4]: cue(t, 'click', .9, .3)
    for t in [62.25,63.32,64.29,66.85,68.29]: cue(t, 'pop', .56, .28)
    for t in [69.99, 70.55, 71.12, 71.82]: cue(t, 'pop', .38)
    cue(72.45, 'done', .5)
    cue(47.72, 'done', .7); cue(80.05, 'riser', 1., d=.93); cue(80.99, 'boom', 1.); cue(81.02, 'shine', 1.)
score()

NOW = [0.]
def scene(t, now=None):
    """その瞬間の中身。now は、いま描いているコマの時刻。"""
    b = bar(t); NOW[0] = bar(t if now is None else now); s = Scene(); left = lambda a, z: seg(b, a, a + .22) * (1 - seg(b, z - .1, z + .1))
    if b < 80.0: s.cam = cam(b, TOUR); s.veil = (float(1 - seg(b, 7.72, 7.97)) + float(left(10.1, 13.0) + left(73.0, 77.0) + seg(b, 77.0, 77.2)), float(left(12.9, 20.95) + left(22.9, 42.8) + left(43.9, 49.0) + left(48.9, 56.95) + left(61.94, 69.54)), 0)
    else: ending(s, b)
    s.veil = (*s.veil[:2], float(1 - seg(b, 7.76, 8.02)) + float(left(12.95, 73.0)))
    if b < 7.8:
        s.veil = (.15 + .85 * float(left(.89, 2.6) + left(5.82, 7.68)), 0, s.veil[2])
    if b < 10.35:
        if b < 8.3: review_cards(s, b)
        if b > 7.41: mosaic(s, b, 7.41)
        if b > 8.26: title(s, b, 8.34)
    for a, z, f in SCENES:
        if a <= b < z: f(s, b)
    words(s, b, NOW[0])
    if t > END - .7: s.white = float(seg(t, END - .7, END - .05, line))
    return s
def weight(t):
    """その瞬間に重ねる回数。速く動くときほど増やして、ブレをなめらかにする。"""
    b = bar(t)
    fast = [(.5, 3.0), (4.5, 5.6), (6.0, 7.4), (7.8, 8.4), (10.0, 10.4), (12.88, 13.28), (16.88, 17.3), (20.84, 21.26), (22.88, 23.3), (27.86, 28.3), (32.86, 33.28), (33.66, 34.05), (36.38, 36.78), (38.1, 38.5), (39.94, 40.4), (41.38, 41.7), (41.94, 42.5), (43.9, 44.3), (45.95, 46.9), (47.2, 47.6), (48.9, 49.3), (50.95, 51.32), (52.9, 53.3), (54.84, 55.24), (56.9, 57.3), (59.9,60.3), (61.9,62.3), (62.92,63.27), (65.1,65.5), (66.43,66.9), (69.36,69.8), (72.9,73.3), (76.9, 77.3), (80.0, 81.0)]
    return 128 if any(a <= b <= z for a, z in fast) else 64
