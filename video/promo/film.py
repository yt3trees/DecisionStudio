"""紹介動画の演出。時刻はすべて小節で書く (1 小節 = 108 BPM の 4 拍)。scene(秒) がその瞬間の中身を返す。

机の上に場面を離して置き、カメラが飛んで移る。青は AI が答えた分、黄は人が見る分。
冒頭のカードは仕事を 1 つに絞らず、設計書のレビューは使い方を見せるための例として扱う。
"""
import json
from pathlib import Path
import numpy as np
from engine import *

BAR, START, END = 60 / 108 * 4, .167, 149.
BOX = json.loads((HERE / 'shots/boxes.json').read_text('utf8'))
BLUE, YELLOW, RED, UNLIT = '#2467b4', '#ffc42e', '#d93a3a', .62  # UNLIT: 画面の板は光の色に染まりにくくする
clamp = lambda x: np.clip(x, 0., 1.); mix = lambda a, b, k: a + (b - a) * k
line = lambda x: x; out = lambda x: 1 - (1 - x) ** 4; expo = lambda x: 1 - 2. ** (-10 * x) * (1 - x); soft = lambda x: np.where(x < .5, 4 * x ** 3, 1 - (-2 * x + 2) ** 3 / 2); sine = lambda x: .5 - np.cos(np.pi * x) / 2; inn = lambda x: x * x * x
back = lambda x: 1 + 2.4 * (x - 1) ** 3 + 1.4 * (x - 1) ** 2
seg = lambda b, a, z, e=soft: e(clamp((b - a) / (z - a)))
bump = lambda b, a, d: np.sin(np.pi * clamp((b - a) / d))
settle = lambda b, a, f=5., d=5.: np.where(b < a, 0., np.exp(-np.maximum(b - a, 0) * d) * np.sin(np.maximum(b - a, 0) * f * 2 * np.pi))  # 着地の揺れ
sec = lambda b: START + b * BAR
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

# ========== 1,000 枚のカード ==========
N, COLS, PX, PY = 1000, 40, 168., 105.6; CW, CH, CT = 152., 90.25, 3.
I = np.arange(N); Cc, Rr = I % COLS, I // COLS; HOME = 12 * COLS + 20
hx, hy = (Cc - 19.5) * PX, (12 - Rr) * PY; J = rng.random((N, 6)); near = np.hypot(hx - hx[HOME], (hy - hy[HOME]) * 1.35); rank = np.argsort(np.argsort(near))
free = [i for i in range(N) if rank[i] > 8]; YOU = np.zeros(N, bool); YOU[HOME - COLS + 1] = True; YOU[rng.choice([i for i in free if i != HOME - COLS + 1], 62, replace=False)] = True
K = np.where(YOU, np.cumsum(YOU) - 1, np.cumsum(~YOU) - 1)
LF = LAYER['front'] + np.where(rank < COUNT['front'], rank, (rank * 7) % COUNT['front']); LB = np.where(YOU, LAYER['yellow'] + (K * 7 + 3) % COUNT['yellow'], LAYER['blue'] + (LF - LAYER['front']) % COUNT['blue'])
LAND = np.where(rank == 0, -9., 1.02 + 1.5 * (np.log(np.maximum(rank, 1) + .6) / np.log(1000.)) ** 1.12)
w_ = near / near.max(); WAVE = np.where(rank == 0, 4.16, 4.30 + 1.2 * w_ ** .62 + .05 * J[:, 0]); WAVE[HOME - COLS + 1] = 4.52
PILES = [(-1250 + 186 * (k % 5), 150 - 140 * (k // 5)) for k in range(10)]
# 黄の並び: 9 列 7 段。手前の中央に、読ませたいカードを置く
GC, GR = K % 9, K // 9
SPREAD = np.stack([400 + (GC - 4) * 166, 90 + (3 - GR) * 104.], 1)
NICE = {(3, 5): 0, (4, 5): 1, (5, 5): 2, (3, 6): 3, (4, 6): 5, (5, 6): 4, (3, 4): 6, (4, 4): 7, (5, 4): 8, (2, 5): 9, (6, 5): 10, (2, 6): 11, (6, 6): 12}
REST = [c for c in sorted(((x, y) for x in range(9) for y in range(7)), key=lambda c: abs(c[0] - 4) + abs(c[1] - 5)) if c not in NICE]; NICE.update({c: 13 + n % (COUNT['yellow'] - 13) for n, c in enumerate(REST)})  # 見える範囲で同じ文を繰り返さない
for i in I[YOU]: LB[i] = LAYER['yellow'] + NICE[int(GC[i]), int(GR[i])]
LOGO, LS = np.array([0., 190.]), 320.
MOS = np.stack([LOGO[0] - LS / 2 + (K % 31 + .5) * LS / 31, LOGO[1] + LS / 2 - (np.minimum(30, K // 31) + .5) * LS / 31], 1); BARW = 700.

def cards(b):
    """冒頭から題名まで。どのカードがどこにあるか。"""
    pos = np.stack([hx, hy, np.full(N, CT / 2)], 1); size = np.tile([CW, CH, CT], (N, 1)); rx = np.zeros(N); ry = np.zeros(N); rz = np.zeros(N); show = np.ones(N, bool); rad = np.full(N, 7.)
    # 降ってくる
    if b < 3.3:
        u = clamp((b - (LAND - .42 - .1 * J[:, 1])) / (.42 + .1 * J[:, 1])); f = 1 - u; show &= u > 0
        zm = np.exp(np.interp(LAND - .4, [1., 1.35, 2.55], np.log([5.9, 3.6, .285]))); side = f * 1500 / zm * clamp((2.3 - LAND) / .5) / np.maximum(np.hypot(hx - 84, hy), 1)  # レンズの前に急に現れないよう、低く、画面の外から入れる
        pos[:, 2] += np.minimum(900 + 1500 * J[:, 2] * clamp((LAND - 1) / 1.2), .45 * DIST / zm) * (1 - u ** 1.8); pos[:, 0] += (hx - 84) * side; pos[:, 1] += hy * side; pos[:, 0] += f * 260 * (J[:, 3] - .5) + np.sign(hx - 84) * f * 120; pos[:, 1] += f * 200 * (J[:, 4] - .5) - f * 60
        rx += f ** 1.2 * 170 * (J[:, 3] - .5); ry += f ** 1.2 * 150 * (J[:, 4] - .5); rz += f * 90 * (J[:, 5] - .5) + settle(b, LAND, 4, 12) * 2.2 * (J[:, 5] - .5) * (rank > 0)
    # めくれて答えが出る
    d = np.where(rank == 0, .34, .24); v = clamp((b - WAVE) / d); rx = rx + 180 * soft(v); pos[:, 2] += np.sin(v * np.pi) * (CH * .5 + np.where(rank == 0, 46, 24)) + 4 * settle(b, WAVE + d, 4, 9) * (v >= 1)
    # 青は積み、黄は手前に広げる
    a = 6.02 + .30 * J[:, 0] + .10 * (Cc / COLS); s = soft(clamp((b - a) / .42))
    if b > 6:
        pi = K % 10; lay = K // 10; T = np.where(YOU[:, None], np.concatenate([SPREAD, np.full((N, 1), 30.)], 1), np.stack([np.array(PILES)[pi, 0] + 5 * (J[:, 3] - .5), np.array(PILES)[pi, 1] + 4 * (J[:, 4] - .5), 2 + lay * 3.3], 1))
        arc = np.sin(s * np.pi) * np.where(YOU, 520, 220 + 160 * J[:, 1]); pos = mix(pos, T, s[:, None]); pos[:, 2] += arc; rz = rz + np.sin(s * np.pi) * 40 * (J[:, 2] - .5) + s * (J[:, 5] - .5) * np.where(YOU, 0, 2.4); ry = ry + np.sin(s * np.pi) * 50 * (J[:, 3] - .5)
        pos[:, 2] += np.where(YOU, 7 * np.sin(b * 5 + GC * .8 + GR) * s, 0)
    # ロゴに集まる
    if b > 7.7:
        a = 7.82 + .16 * J[:, 1] + .08 * w_; m = soft(clamp((b - a) / .38)); T = np.where(YOU[:, None], np.stack([-BARW / 2 + (K + .5) * BARW / 63, np.full(N, BARY), np.full(N, 4.)], 1), np.concatenate([MOS, np.full((N, 1), 24.)], 1))
        th = J[:, 2] * 6.283; sw = np.sin(m * np.pi); pos = mix(pos, T, m[:, None]) + np.stack([np.cos(th) * sw * 300, np.sin(th) * sw * 200, sw * (260 + 420 * J[:, 3])], 1); size = mix(size, np.where(YOU[:, None], [BARW / 63 + .6, 26, 6.], [LS / 31 + .3, LS / 31 + .3, 44.]), m[:, None]); rad = mix(rad, np.where(YOU, .6, .8), m)
        rx = rx + sw * 260 * (J[:, 4] - .5); ry = ry + sw * 260 * (J[:, 5] - .5); rz = rz * (1 - m) + sw * 200 * (J[:, 1] - .5); show &= ~((b > 8.42) & ~YOU & (m >= 1))
    return pos, size, euler(rx, ry, rz), rad, show
BARY = -326.
def gather(b, a0):
    """最後: 机の外から舞い戻って、もう一度ロゴになる。"""
    a = a0 + .40 * J[:, 1]; m = clamp((b - a) / .52); e = soft(m); th = J[:, 2] * 6.283 + (1 - e) * 2.2; R = (1 - e) * (1500 + 700 * J[:, 3]); T = np.where(YOU[:, None], np.stack([-BARW / 2 + (K + .5) * BARW / 63, np.full(N, BARY), np.full(N, 4.)], 1), np.concatenate([MOS, np.full((N, 1), 24.)], 1))
    pos = T + np.stack([np.cos(th) * R, np.sin(th) * R * .8, np.sin(m * np.pi) * (300 + 500 * J[:, 4])], 1); size = mix(np.array([70., 42., 3.]), np.where(YOU[:, None], [BARW / 63 + .6, 26, 6.], [LS / 31 + .3, LS / 31 + .3, 44.]), e[:, None]); f = 1 - e
    return pos, size, euler(180 + f * 400 * (J[:, 4] - .5), f * 400 * (J[:, 5] - .5), f * 300 * (J[:, 1] - .5)), mix(3., .8, e), ~((b > a0 + .93) & ~YOU) & (m > 0)
def field(s, b, got):
    pos, size, R, rad, show = got; h = show.copy(); h[HOME] = False; plain = b > 7.95
    s.add(slabs(int(h.sum()), pos=pos[h], rot=R[h], size=size[h], radius=rad[h] if np.ndim(rad) else rad, bevel=.7, rough=.38, spec=.8, front='#ffffff', back=np.where(YOU[h][:, None], linear(YELLOW), linear(BLUE)), lf=LF[h] if not plain else -1, lb=LB[h] if not plain else -1), mesh='low')
    if show[HOME]:
        o = slabs(1, pos=pos[HOME], rot=R[HOME], size=size[HOME], radius=np.ravel(rad)[HOME] if np.ndim(rad) else rad, bevel=.7, rough=.38, spec=.8, front='#ffffff', back=BLUE, lf=-2)
        if R[HOME][2, 2] < 0 and not plain: # 大きな絵は表だけに貼れるので、裏が見えたら向きを替えて描く
            o = slabs(1, pos=pos[HOME], rot=R[HOME] @ euler(180, 0, 0), size=size[HOME], radius=7, bevel=.7, rough=.38, spec=.8, front='#ffffff', back='#ffffff', lf=-2); s.add(o, 'cards/hero-back')
        elif plain: o[:, 23] = -1; s.add(o)
        else: s.add(o, 'cards/hero-front')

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
def hook(s, b):
    H = np.array([84., 0, 0])
    if b < 3.02:
        s.cam = cam(b, [(-.3, H + [0, 6, 0], 5.8, 30, -12, 5, (0, 4)), (1.0, H + [0, 4, 0], 5.35, 27, -9, 5, (0, 12)), (1.35, H * .9, 3.6, 28, -7, 4, (0, 90)), (2.55, (0, 60, 0), .285, 24, -1, 2.5, (0, 130)), (3.05, (0, 60, 0), .262, 23, 0, 2.5, (0, 130))]); s.veil = (float(seg(b, .92, 1.12)), 0, 0)
    elif b < 4.02:
        s.cam = cam(b, [(3.0, (-1700, -1050, 0), 1.5, 66, 34, 18, (0, 190)), (4.05, (500, -420, 0), 1.25, 58, 8, 18, (0, 170))]); s.veil = (1., 0, 0)
    else:
        s.cam = cam(b, [(4.0, H + [30, 40, 0], 3.5, 38, 12, 9, (0, 120)), (4.62, H + [40, 60, 0], 3.0, 33, 7, 8, (0, 120)), (5.5, (0, 40, 0), .275, 26, -5, 2.5, (0, 140)), (6.02, (0, 40, 0), .262, 27, -6, 2.5, (0, 140))]); s.veil = (1., 0, 0)

FIT, HOME_, LIST, SEND, SHEET, LOOK, SAVE, AGAIN, USES, START_ = np.array([3072., 0, 0]), (6240., -400.), (9000., 0.), (11600., -600.), (14400., -1600.), (17700., -600.), (20300., 0.), (23700., -800.), np.array([33600., -1008., 0]), np.array([36768., -1008., 0])  # カードを並べる 3 か所は、机の点の間隔 48 の倍数
SIZE = (1280, 720); home, listed, send, look_, save, again = (Panel(p, SIZE, 1.5) for p in (HOME_, LIST, SEND, LOOK, SAVE, AGAIN)); sheet = Panel(SHEET, tuple(BOX['sheet.size']), 1.5); book = Panel((SAVE[0] + 150, SAVE[1] - 1750), (1350, 1000), 1.5, crop=(0, 0, 1350, 942))
CELLS = BOX['sheet.cells']; HERO = next(c for c in CELLS if c['row'] == 3 and c['col'] == 1); SP = sheet.at(HERO['x'] + 37, HERO['y'] + 16); SEEN = BOX['look.cells']; ASK = next(c for c in SEEN if c['row'] == 3 and c['col'] == 4); AP = look_.at(ASK['x'] + 38, ASK['y'] + 16)
DP, EP = SP + np.array([560., -420., 90.]), AP + np.array([420., -80., 90.]); rule, cons, flow = Panel((26900., -800.), SIZE, 1.5), Panel((29900., -300.), SIZE, 1.5), Panel((30300., -1900.), SIZE, 1.5, crop=(16, 196, 782, 352)); PILE = np.array([AGAIN[0] + 60, AGAIN[1] - 1450, 0.])
L, W_ = (380, -60), (0, -45)  # 見たい点を置く場所: 左に見出しがあるとき、画面いっぱいに使うとき
TOUR = [  # 63 件に分かれるところから、始め方のカードまで、1 本につながった動き。止まって読む間は、傾きを小さくする
    (6.0, (0, 40, 0), .262, 27, -6, 2.5, (0, 140)), (6.5, (-75, 60, 0), .60, 40, -6, 4, (0, 130)), (7.0, (-75, 60, 0), .635, 38, -3, 4, (0, 130)), (7.34, (405, -130, 30), 2.35, 30, 7, 9, (0, 60)), (7.84, (405, -160, 30), 2.55, 27, 9, 9, (0, 60)),
    (8.36, (0, 0, 0), 1., 9, 0, 3, (0, 0)), (10.02, (0, 0, 0), 1.06, 6, 1.5, 3, (0, 0)),
    (10.36, FIT, .93, 18, -3, 5, (0, 20)), (12.9, FIT, .97, 8, 1, 5, (0, 20)),
    (13.26, home.at(635, 330), .98, 24, -8, 6, L), (14.6, home.at(635, 300), 1.0, 13, -4, 6, L), (15.3, home.at(600, 335), 1.1, 10, -3, 5, L), (16.9, home.at(600, 345), 1.13, 7, -2, 5, L),
    (17.28, listed.at(300, 420), 1.27, 22, -7, 6, L), (17.9, listed.at(300, 466), 1.27, 11, -3, 5, L), (20.86, listed.at(300, 474), 1.29, 6, -1, 5, L), (21.24, listed.at(635, 462), .96, 12, -2, 4, W_), (22.9, listed.at(635, 462), .98, 6, 0, 4, W_),
    (23.28, send.at(640, 366), 1.30, 22, -7, 6, L), (23.8, send.at(640, 362), 1.38, 10, -3, 5, L), (27.88, send.at(640, 362), 1.42, 5, -1, 5, L),
    (28.24, sheet.at(560, 690), 1.02, 30, -9, 6, L), (28.7, sheet.at(570, 740), .96, 22, -6, 5, L), (29.6, sheet.at(620, 1010), .52, 14, -4, 3, L), (30.3, sheet.at(640, 1256), .335, 7, -2, 2, (340, -85)), (32.86, sheet.at(640, 1256), .34, 3, 0, 2, (340, -85)),
    (33.26, SP + [170, -30, 0], 1.45, 22, -7, 7, L), (33.62, SP + [170, -40, 0], 1.5, 18, -5, 7, L), (34.05, DP, .815, 11, -3, 4, L), (36.4, DP, .845, 4, -1, 4, L),
    (36.76, look_.at(600, 240), 1.10, 22, -7, 6, L), (37.1, look_.at(600, 245), 1.12, 16, -5, 5, L), (37.48, look_.at(850, 420), .93, 11, -3, 4, L), (38.06, look_.at(850, 420), .95, 9, -2, 4, L), (38.48, EP, .815, 11, -3, 4, L), (39.96, EP, .835, 6, -1, 4, L), (40.36, look_.at(225, 225), 1.42, 12, -4, 5, L), (41.4, look_.at(225, 225), 1.47, 6, -1, 5, L),
    (41.66, save.at(700, 200), 1.15, 20, -6, 6, L), (41.96, save.at(700, 200), 1.17, 15, -4, 5, L), (42.44, book.at(560, 380), .70, 18, -5, 4, L), (42.72, book.at(580, 370), .71, 14, -4, 4, L), (43.08, book.at(675, 322), .90, 9, -1, 4, W_), (43.92, book.at(675, 322), .915, 5, 0, 4, W_),
    (44.28, again.at(385, 215), 1.05, 22, -7, 6, L), (44.9, again.at(385, 212), 1.08, 11, -3, 5, L), (45.95, again.at(385, 212), 1.1, 8, -2, 5, L), (46.34, PILE + [0, 20, 0], .92, 34, -8, 5, L), (47.2, PILE + [0, 20, 0], .96, 28, -4, 5, L), (47.6, again.at(400, 500), .99, 12, -3, 5, L), (48.92, again.at(400, 500), 1.02, 6, -1, 5, L),
    (49.28, rule.at(312, 392), 1.26, 22, -7, 6, L), (49.8, rule.at(312, 392), 1.36, 11, -3, 5, L), (50.95, rule.at(312, 392), 1.39, 8, -2, 5, L), (51.32, rule.at(655, 335), 1.22, 11, -4, 5, L), (52.9, rule.at(655, 335), 1.26, 5, -1, 5, L),
    (53.26, cons.at(635, 410), .92, 22, -7, 6, L), (53.62, cons.at(500, 425), 1.36, 11, -3, 5, L), (54.28, cons.at(510, 425), 1.38, 9, -3, 5, L), (54.56, cons.at(650, 425), 1.06, 8, -2, 5, L), (54.86, cons.at(650, 425), 1.08, 7, -2, 5, L), (55.22, flow.at(379, 372), 1.48, 12, -2, 4, W_), (56.92, flow.at(379, 372), 1.55, 5, 0, 4, W_),
    (57.3, USES, .93, 18, -3, 5, (0, 20)), (60.92, USES, .975, 7, 1, 5, (0, 20)),
    (61.3, START_, .93, 18, -3, 5, (0, 20)), (64.0, START_, .975, 9, 1, 5, (0, 20)), (64.5, START_, .8, 9, 3, 5, (0, 20))]  # 64.0 からは ending() が、同じ動きを原点で引き継ぐ

TOUR = [(b, at, z, p * .8, y * .45, *r) if 13 < b < 57 else (b, at, z, p, y, *r) for b, at, z, p, y, *r in TOUR]  # 画面の文字を読む間は、さらに正面に近づける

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
    dip = -6 * float(settle(b, ADD, 2.6, 8)); s.add(listed.body(dip), 'list-0' if b < UNFOLD else 'list-1' if b < LINE[-1] + .2 else 'list-2' if b < ADD + .03 else 'list-3')
    if LINE[0] - .2 < b < LINE[-1] + .2: # 観点が 1 行ずつ、貼り付く
        for n, t in enumerate(LINE):
            k = float(seg(b, t - .02, t + .16, out))
            if b > t - .02: s.add(listed.piece(36, 300.7 + 20 * n, 560, 20, lift=.4 + 60 * (1 - k), off=(260 * (1 - k), 0), radius=2, thick=1.6, alpha=min(1, k * 2)), 'list-2')
    mark(s, listed, b, BOX['list-0.box'][:2] + [420, 29.5], 17.34, UNFOLD + .1, SKY, 2); mark(s, listed, b, BOX['list-2.text'][:2] + [640, 262], 19.05, 20.4, SKY, 3); g_ = BOX['list-2.add']; mark(s, listed, b, g_, 20.42, ADD + .04, BLUE, 4)
    listed.pointer(s, b, [(17.24, 420, 420), (17.54, 180, 249), (17.68, 180, 249), (17.95, 420, 360)] if b < 18 else [(20.2, 420, 540), (20.62, *mid(g_)), (20.82, *mid(g_)), (21.0, 300, 660)], [UNFOLD, ADD])
    if b > 21.1:
        for c in CELLS[:12]: # 見出しの 12 列が、順に浮く
            t = 21.24 + .05 * c['col']; k = float(seg(b, t, t + .18, back)); x, w = c['x'] - 4, c['w'] + 8
            if b > t: s.add(listed.piece(x, 409, w, 47, lift=1 + 16 * k, scale=1 + .05 * k, radius=8, thick=6, tint='#cfe3f8'), 'list-3')

SEND_AT, M = 27.74, BOX['send.box']
def ask_send(s, b):
    k = float(seg(b, 23.26, 23.56, out)); s.add(send.body(), 'list-3', 'send', float(seg(b, 23.2, 23.4, line))); D = Panel(send.pos[:2] + [(M[0] + M[2] / 2 - 640) * 1.5, -(M[1] + M[3] / 2 - 360) * 1.5], SIZE, 1.5, z=60 + 420 * (1 - k), thick=12, crop=tuple(M))
    if b > 23.26: s.add(slabs(1, pos=D.pos, rot=euler(24 * (1 - k), 0, 0), size=(M[2] * 1.5, M[3] * 1.5, 12), radius=20, bevel=2.4, unlit=UNLIT, spec=.6, front='#ffffff', back='#ffffff', lf=-2, uv=D.uv(*M)), 'send')
    r = BOX['send.rows']; two = lambda a, c: [417, a[1], 446, c[1] + c[3] - a[1]]; mark(s, D, b, two(r[0], r[1]), 23.75, 24.76); mark(s, D, b, two(r[3], r[4]), 24.86, 26.2); mark(s, D, b, [417, r[0][1], 446, r[0][3]], 26.3, 27.4)
    g_ = BOX['send.ok']; mark(s, D, b, g_, 27.42, 28.2, BLUE, 4); D.pointer(s, b, [(27.2, 700, 460), (27.6, *mid(g_)), (27.8, *mid(g_)), (28.0, 860, 580)], [SEND_AT])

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
    s.add(sheet.body(), 'sheet-bare'); n = int((np.array([t for t, c in zip(CELLT, CELLS) if c['col'] == 12]) <= NOW[0]).sum()); top = f'sheet-b{min(30, n):02d}' if b < 30.3 else 'sheet-end'; h = tall(top); s.add(sheet.patch(1, 60, 1278, 378)); s.add(sheet.piece(0, 60, 1280, h - 61, lift=1.2, radius=0, thick=1.2, css=(1280, h), front='#f5f5f5'), top)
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

HIT, SIGHT, NO = 37.02, [c for c in SEEN if c['text'] == '？' and c['y'] < 690], 39.8; AWAY, SPOT = 39.98, (16, 134, 242, 27)
def ask_look(s, b):
    s.add(look_.body(-8 * float(settle(b, HIT, 2.6, 8))), 'save' if b < HIT else 'look'); X = BOX['look.tile']
    up = float(seg(b, 36.64, 36.82, back)) * (1 - float(seg(b, HIT - .06, HIT, inn)))
    if b < HIT: s.add(look_.patch(*X)); s.add(look_.frame(*X, 4.5, 3, 40 * up + 4, YELLOW, 1.)); s.add(look_.piece(*X, lift=42 * up + 4, radius=9, thick=7, tint='#ffd873'), 'save')
    else:
        s.add(look_.frame(*X, 4.5, 3, 4, YELLOW))
        for n, c in enumerate(SIGHT):
            t = 37.36 + .05 * n; k = float(seg(b, t, t + .16, back))
            if b > t: s.add(look_.piece(c['x'], c['y'], c['w'], c['h'], lift=2 + 22 * k, scale=1 + .10 * k, radius=9, thick=8, tint='#ffc93c'), 'look')
    if b < 37.7: look_.pointer(s, b, [(36.55, 760, 330), (36.9, *mid(X)), (37.08, *mid(X)), (37.34, 780, 260)], [HIT - .02], z=90)
    else: look_.pointer(s, b, [(37.74, 720, 600), (38.0, ASK['x'] + 42, ASK['y'] + 18), (38.14, ASK['x'] + 42, ASK['y'] + 18), (38.3, ASK['x'] + 90, ASK['y'] + 70)], [38.08], z=70)
    if 38.16 < b < AWAY + .4:
        D = slip(s, b, EP, 38.16, FD, 'doubt', None, 99, AWAY); k = float(seg(b, 38.6, 38.92, out)); q = (838, 264, 412, 108)
        if b > 38.6: s.add(D.frame(q[0], q[1] + 158, q[2], q[3], 1, 4, 40, YELLOW, k, k)); s.add(D.piece(*q, lift=26 + 260 * (1 - k), off=(0, 158), radius=16, thick=8, alpha=min(1., k * 2)), 'doubt-found')
        g_ = [934, 370, 48, 28]; mark(s, D, b, g_, 39.5, AWAY, YELLOW, 4); D.pointer(s, b, [(39.3, 1130, 640), (39.66, *mid(g_)), (39.88, *mid(g_)), (40.0, 1000, 400)], [NO], z=60)
    if b > 40.2: raised(s, look_, 'look', SPOT, b, 40.3, 41.3, 26.); mark(s, look_, b, SPOT, 40.46, 41.6, BLUE, 6, 34.) # 迷わなかった答えの抜き取り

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

# ========== 細かく作る ==========
QUEST = [(204, 272, 216, 68), (204, 356, 216, 68), (204, 440, 216, 68)]; WAYS = [(616, 272, 234, 68), (616, 356, 234, 68), (616, 440, 234, 68)]
STEPS = [((28, 332, 112, 64), 55.30), ((157, 306, 112, 116), 55.48), ((286, 331, 113, 66), 55.66), ((573, 260, 154, 67), 55.90), ((573, 337, 154, 67), 56.04)]
def raised(s, P, shot_, box, b, t, z=99., lift=20.):
    """画面の部品を浮かせる。z を過ぎたら戻す。"""
    k = float(seg(b, t, t + .18, back)) * (1 - float(seg(b, z, z + .2)))
    if b > t and k > .002: s.add(P.piece(*box, lift=1 + lift * k, scale=1 + .05 * k, radius=14, thick=6), shot_)
def ask_rule(s, b):
    s.add(rule.body(), 'rule')
    for n, q in enumerate(QUEST): raised(s, rule, 'rule', q, b, 49.72 + .16 * n, 51.0)
    mark(s, rule, b, (524, 134, 336, 34), 51.38, 52.86, YELLOW, 3)
    for n, q in enumerate(WAYS): raised(s, rule, 'rule', q, b, 51.86 + .16 * n)
TYPED = [(53.50 + .024 * n, n + 1) for n in range(40)]; GO = 54.72
def ask_consult(s, b):
    n = sum(NOW[0] >= t for t, _ in TYPED); s.add(cons.body(-8 * float(settle(b, GO, 2.6, 8))), 'consult-text' if n else 'consult')
    for y, w, a, m in ((391, 222, 0, 16), (414, 302, 16, 24)): # まだ書いていない所を隠す
        k = clamp((n - a) / m)
        if n and k < 1: s.add(cons.patch(279 + w * k, y - 11, w * (1 - k) + 6, 22, '#ffffff'))
    g_ = (883, 460, 111, 30); mark(s, cons, b, g_, 54.5, 55.2, BLUE, 4); cons.pointer(s, b, [(54.3, 760, 540), (54.6, *mid(g_)), (54.78, *mid(g_)), (55.0, 860, 560)], [GO])
def ask_flow(s, b):
    s.add(flow.body(), 'flow')
    for q, t in STEPS: raised(s, flow, 'flow', q, b, t, lift=16)

# ========== 横に並べるカード ==========
THREE = [('cards/fit1', -652, 440, 460, 10.42, -1.6), ('cards/fit2', -178, 440, 460, 10.78, 1.2), ('cards/fit3', 448, 740, 460, 11.62, -.6)]
OTHERS = [(f'cards/use{n + 1}', -672 + 448 * n, 420, 470, 57.42 + .5 * n, r) for n, r in enumerate((-1.2, .8, -.6, 1.2))]
BEGIN = [(f'cards/start{n + 1}', -596 + 596 * n, 560, 430, 61.42 + .5 * n, r) for n, r in enumerate((-1.2, .6, 1.))]
def slide(s, b, cards_, at, leave=99.):
    for name, x, w, h, t, r in cards_: # 横から滑り込む。見出しの上は通らない
        u = clamp((b - t + .34) / .34); f = float((1 - u) ** 2.2); q = leave + (x + 700) * .00012; o = float(seg(b, q, q + .38, inn)); d = float(settle(b, t, 3, 9))
        if u > 0: s.add(slabs(1, pos=at + [x + 1900 * f, -36 - 60 * f - 1500 * o, 14 + 190 * float(np.sin(np.pi * min(1, f))) + 260 * o + 8 * abs(d)], rot=euler(f * 16 - 50 * o, -f * 38 + d * 2, r * .4 - f * 16), size=(w, h, 18), radius=30, bevel=3.2, rough=.26, spec=.8, unlit=.3, front='#ffffff', back='#e6eaee', lf=-2), name)

def ending(s, b):
    s.cam = cam(b, [(61.3, (0, 0, 0), .93, 18, -3, 5, (0, 20)), (64.0, (0, 0, 0), .975, 9, 1, 5, (0, 20)), (64.5, (0, 0, 0), .8, 9, 3, 5, (0, 20)), (65.05, (0, -30, 0), 1., 9, 0, 3, (0, -60)), (67.2, (0, -30, 0), 1.05, 5, 1.5, 3, (0, -60))]); field(s, b, gather(b, 64.05))
    if b < 64.7: slide(s, b, BEGIN, np.zeros(3), 64.02)
    if b > 64.92: title(s, b, 65.0, True)
    say(s, 'desc', 960, 836, 65.55, 99, b, align='c', step=.005, rise=24); say(s, 'e2', 960, 912, 65.75, 99, b, align='c', step=.004, rise=20); say(s, 'e3', 960, 1000, 65.9, 99, b, align='c', step=.0012, rise=12)

# ========== 文字 ==========
def words(s, b, n):
    """画面に固定した文字。件数は n (コマの時刻) で決めて、1 コマの中で数字が混ざらないようにする。"""
    if b < 2.94: # 件数は、着地した枚数
        txt = f'{max(1, int((LAND <= n).sum())):,}'; G = {c['c']: c['w'] for c in TYPE['digits']['chars']}; wn = sum(G[ch] * (.62 if ch == ',' else 1) for ch in txt); w1, w2 = TYPE['h1a']['w'], TYPE['h1b']['w']; x = 960 - (w1 + wn + w2 + 44) / 2; o = 1 - float(seg(b, 2.84, 2.94, line)); i = float(seg(b, .02, .2, out)); k = 1 + .14 * float(bump(b, 2.5, .16))
        say(s, 'h1a', x, 90, -.12, 2.94, b); digits(s, txt, x + w1 + 14 - wn * (k - 1) / 2, 92 - 34 * (1 - o) - 75 * (k - 1), k, a=o * i, id='digitsb' if n > 2.5 else 'digits'); say(s, 'h1b', x + w1 + wn + 40, 90, -.05, 2.94, b)
    say(s, 'h2', 960, 88, 3.03, 4.0, b, align='c')
    if 4.0 < b < 6: w1, w2 = TYPE['h3a']['w'], TYPE['h3b']['w']; x = 960 - (w1 + w2 + 26) / 2; say(s, 'h3a', x, 88, 4.05, 5.94, b); say(s, 'h3b', x + w1 + 26, 88, 4.40, 5.94, b)
    if 6 < b < 7.12:
        W = [TYPE[k]['w'] for k in ('h4a', 'h4b')]; x = 960 - (W[0] + W[1] + 188 + TYPE['h4c']['w'] + 60) / 2; say(s, 'h4a', x, 88, 6.03, 7.06, b); say(s, 'h4b', x + W[0] + 20, 88, 6.12, 7.06, b); x += W[0] + W[1] + 40; pop(s, 'mark63', x, 99, 6.28, 7.06, b); say(s, 'h4n', x + 94, 108, 6.32, 7.06, b, align='c'); say(s, 'h4c', x + 208, 88, 6.24, 7.06, b)
        for id, big, x, y, colour, t in [('sure', '937', 200, 905, 'digitsb', 6.5), ('you', '63', 1060, 905, 'digits', 6.62)]:
            if b > t: k = float(expo(clamp((b - t) / .26))) ; o = 1 - float(seg(b, 6.95, 7.06, line)); w = digits(s, big, x, y + 40 * (1 - k), .74, a=k * o, id=colour); s.ink.whole('ken', x + w + 34, y + 66 + 40 * (1 - k), 1, k * o); say(s, id, x + w + 76, y + 40, t + .05, 7.06, b)
    say(s, 'f1', 960, 96, 10.2, 12.92, b, align='c'); say(s, 'o1', 960, 96, 57.12, 60.92, b, align='c'); say(s, 'g1', 960, 96, 61.12, 64.1, b, align='c')
    for a, z in ((13.12, 20.86), (23.0, 42.72), (44.0, 48.94)): pop(s, 'eg', 104, 58, a, z, b)  # 表を画面いっぱいに見せる間は、重なるので出さない
    for id, a, z in (('1', 13.08, 16.96), ('2', 17.08, 20.86), ('3', 23.08, 27.96), ('4', 28.08, 32.96), ('5', 33.08, 36.46), ('6', 36.58, 41.38), ('7', 41.5, 42.72)): column(s, b, 'b6y' if id == '6' else 'b' + id, 's' + id, a, z)
    column(s, b, 'again', 's8', 44.08, 48.94); column(s, b, 'more', 's9', 49.08, 52.96); column(s, b, 'more', 's10', 53.08, 54.94); pop(s, 'eg2', 104, 58, 49.12, 54.94, b)
    for i in range(3): pop(s, f't{i + 1}', 104, 580 + 68 * i, 49.72 + .16 * i, 51.1, b)  # 浮かせる質問と同時に、答え方の名前を出す
    for i in range(2): pop(s, f'w{i + 1}', 104, 580 + 68 * i, 51.4 + .16 * i, 52.94, b)
    def count(txt, label, y, a, z, scale=.56, id='digitsb', x=104, dy=31):
        if a < b < z: k = float(seg(b, a, a + .2, out)); o = 1 - float(seg(b, z - .11, z, line)); w = digits(s, txt, x, y + 30 * (1 - k), scale, a=k * o, id=id); say(s, label, x + w + 14, y + dy, a + .04, z, b)
    if 26.2 < b < 27.96: # 選べる AI
        say(s, 'ai', 106, 580, 26.3, 27.94, b)
        for i, (id, x, y) in enumerate((('a1', 104, 640), ('a2', 104, 704), ('a3', 390, 640), ('a4', 410, 704))): pop(s, id, x, y, 26.4 + .09 * i, 27.94, b)
    count(f'{int((CELLT <= n).sum())}', 'masu', 600, 28.4, 30.36, .9, dy=68)
    for k in range(3): pop(s, f'k{k + 1}', 104, 572 + 96 * k, SHOWN[k], 32.94, b); count(str(MANY[k]), f'l{k + 1}', 566 + 96 * k, SHOWN[k] + .04, 32.94, .54, 'digits', 204, 27)
    count('27', 'm1', 590, 46.3, 48.92); count('5', 'm2', 690, 46.7, 48.92)
    if 13.1 < b < 56.95: o = min(float(seg(b, 13.1, 13.3, line)), 1 - float(seg(b, 56.8, 56.95, line)), 1 - float(seg(b, 42.74, 42.88, line) * (1 - seg(b, 44.0, 44.15, line)))); [s.ink.glyph(c, 104 + c['x'] + c['w'] / 2, 1022 + c['y'] + c['h'] / 2, 1, 1, 0, o) for c in TYPE['note']['chars']]
    for i, (a, z) in enumerate(SAID): # 下の説明
        if a <= b < z: k = float(seg(b, a, a + .12, out)); s.ink.whole(f'c{i}', 960, 944 + 16 * (1 - k), 1, k * (1 - float(seg(b, z - .07, z, line))))

SAID = json.loads((HERE / 'type/captions.json').read_text('utf8'))
SCENES = [(10.0, 13.3, lambda s, b: slide(s, b, THREE, FIT)), (12.9, 17.3, ask_home), (16.9, 23.3, ask_list), (22.9, 28.3, ask_send), (27.9, 36.8, ask_sheet), (36.4, 41.7, ask_look), (41.3, 44.3, ask_save), (43.9, 49.3, ask_again), (48.9, 53.3, ask_rule), (52.9, 55.2, ask_consult), (54.8, 57.3, ask_flow), (56.9, 61.3, lambda s, b: slide(s, b, OTHERS, USES)), (60.9, 64.0, lambda s, b: slide(s, b, BEGIN, START_))]
def score():
    """絵の動きと同じ時刻に、効果音の合図を置く。"""
    side = lambda x, w: .75 * x / w
    cue(.02, 'card', .9)
    for i in range(1, N): # 降る、めくれる、積む
        q = int(rank[i]); cue(LAND[i], 'card', .85 * (1 + q / 5) ** -.62, side(hx[i], 3400))
        cue(WAVE[i] + .16, 'flip', .8 * (1 + q / 5) ** -.6, side(hx[i], 3400))
        cue(6.44 + .30 * J[i, 0] + .10 * (Cc[i] / COLS), 'card', .10 if not YOU[i] else .22, -.5 if not YOU[i] else .4)
    for q in range(9): i = int(np.argsort(rank)[q]); cue(WAVE[i] + .22, 'note', .8, side(hx[i], 600), q % 7)
    cue(WAVE[HOME] + .2, 'flip', 1.); cue(2.0, 'riser', .5, d=.55); cue(2.52, 'boom', .7); cue(3.02, 'whoosh', .8, -.3); cue(4.0, 'whoosh', .5, .3); cue(5.0, 'riser', .7, d=.98)
    cue(5.99, 'boom', .8); cue(6.22, 'whoosh', .9); cue(6.30, 'pop', .9); cue(7.16, 'whoosh', .8, .3); cue(7.55, 'riser', .9, d=.78); cue(8.0, 'whoosh', .9)
    cue(8.33, 'boom', 1.); cue(8.36, 'shine', 1.); cue(8.62, 'pop', .5)
    for b, v in [(10.18, .9), (13.06, .9), (17.06, .9), (21.04, .5), (23.06, .9), (28.06, .9), (29.4, .4), (33.05, .8), (36.56, .9), (38.3, .4), (40.16, .6), (41.46, .8), (42.9, .5), (44.08, .9), (46.14, .7), (47.4, .6), (49.06, .9), (51.12, .4), (53.06, .8), (55.02, .6), (57.1, .9), (61.1, .9), (64.25, .8)]: cue(b, 'whoosh', v, .25)
    for b in (13.1, 17.1, 23.1, 28.1, 33.1, 36.6, 41.52, 44.1, 49.1, 53.1): cue(b, 'pop', .5, -.45)
    for (_, x, w, h, t, r_) in THREE + OTHERS + BEGIN: cue(t - .16, 'slide', .5, .4); cue(t, 'thud', .7, x / 900)
    cue(11.66, 'shine', .5); cue(13.75, 'whoosh', .35, .5); cue(DROPPED, 'thud', .9, .2)
    for t, p in [(OPEN, .1), (UNFOLD, 0), (ADD, 0), (SEND_AT, .4), (33.6, 0), (FIND, .3), (HIT - .02, .2), (38.08, .1), (NO, .3), (SAVED, .3), (RUN, .1), (GO, .3)]: cue(t, 'click', 1., p)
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
    for n in range(3): cue(49.8 + .16 * n, 'note', .6, .1, n + 2); cue(51.94 + .16 * n, 'note', .6, .4, n + 5)
    cue(51.4, 'pop', .5, .3)
    for t, n in TYPED: cue(t, 'key', .55, .1)
    for n, (_, t) in enumerate(STEPS): cue(t + .06, 'note', .7, -.5 + .25 * n, n + 3); cue(t + .06, 'card', .5, -.5 + .25 * n)
    cue(47.72, 'done', .7); cue(64.05, 'riser', 1., d=.93); cue(64.99, 'boom', 1.); cue(65.02, 'shine', 1.)
score()

NOW = [0.]
def scene(t, now=None):
    """その瞬間の中身。now は、いま描いているコマの時刻。"""
    b = (t - START) / BAR; NOW[0] = (t if now is None else now) / BAR - START / BAR; s = Scene(); left = lambda a, z: seg(b, a, a + .22) * (1 - seg(b, z - .1, z + .1))
    if b < 6.0: hook(s, b)
    elif b < 64.0: s.cam = cam(b, TOUR); s.veil = (float(1 - seg(b, 7.02, 7.25)) + float(left(10.1, 13.0) + left(57.0, 61.0) + seg(b, 61.0, 61.2)), float(left(12.9, 20.95) + left(22.9, 42.8) + left(43.9, 49.0) + left(48.9, 54.95)), 0)
    else: ending(s, b)
    s.veil = (*s.veil[:2], float(1 - seg(b, 5.92, 6.04)) + float(left(12.95, 56.9)))
    if b < 10.35:
        field(s, b, cards(min(b, 9.)))
        if b > 8.26: title(s, b, 8.34)
    for a, z, f in SCENES:
        if a <= b < z: f(s, b)
    words(s, b, NOW[0])
    if t > END - .7: s.white = float(seg(t, END - .7, END - .05, line))
    return s
def weight(t):
    """その瞬間に重ねる回数。速く動くときほど増やして、ブレをなめらかにする。"""
    b = (t - START) / BAR
    fast = [(.5, 3.0), (4.5, 5.6), (6.0, 7.4), (7.8, 8.4), (10.0, 10.4), (12.88, 13.28), (16.88, 17.3), (20.84, 21.26), (22.88, 23.3), (27.86, 28.3), (32.86, 33.28), (33.66, 34.05), (36.38, 36.78), (38.1, 38.5), (39.94, 40.4), (41.38, 41.7), (41.94, 42.5), (43.9, 44.3), (45.95, 46.9), (47.2, 47.6), (48.9, 49.3), (50.95, 51.32), (52.9, 53.3), (54.84, 55.24), (56.9, 57.3), (60.9, 61.3), (64.0, 65.0)]
    return 128 if any(a <= b <= z for a, z in fast) else 64
