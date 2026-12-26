"""紹介動画の演出。時刻はすべて小節で書く (1 小節 = 0.5535 秒 × 4 拍)。scene(秒) がその瞬間の中身を返す。

机の上に場面を離して置き、カメラが飛んで移る。青は AI が答えた分、黄は人が見る分。
"""
import json
from pathlib import Path
import numpy as np
from engine import *

BAR, START, END = .5535 * 4, .095, 76.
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
def gather(b, a0=31.05):
    """最後: 机の外から舞い戻って、もう一度ロゴになる。"""
    a = a0 + .40 * J[:, 1]; m = clamp((b - a) / .52); e = soft(m); th = J[:, 2] * 6.283 + (1 - e) * 2.2; R = (1 - e) * (1500 + 700 * J[:, 3]); T = np.where(YOU[:, None], np.stack([-BARW / 2 + (K + .5) * BARW / 63, np.full(N, BARY), np.full(N, 4.)], 1), np.concatenate([MOS, np.full((N, 1), 24.)], 1))
    pos = T + np.stack([np.cos(th) * R, np.sin(th) * R * .8, np.sin(m * np.pi) * (300 + 500 * J[:, 4])], 1); size = mix(np.array([70., 42., 3.]), np.where(YOU[:, None], [BARW / 63 + .6, 26, 6.], [LS / 31 + .3, LS / 31 + .3, 44.]), e[:, None]); f = 1 - e
    return pos, size, euler(180 + f * 400 * (J[:, 4] - .5), f * 400 * (J[:, 5] - .5), f * 300 * (J[:, 1] - .5)), mix(3., .8, e), ~((b > 31.98) & ~YOU) & (m > 0)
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
        s.cam = cam(b, [(-.3, H + [0, 6, 0], 6.6, 30, -12, 5, (0, 100)), (1.0, H + [0, 4, 0], 5.9, 27, -9, 5, (0, 110)), (1.35, H * .9, 3.6, 28, -7, 4, (0, 120)), (2.55, (0, 60, 0), .285, 24, -1, 2.5, (0, 130)), (3.05, (0, 60, 0), .262, 23, 0, 2.5, (0, 130))]); s.veil = (float(seg(b, .92, 1.12)), 0, 0)
    elif b < 4.02:
        s.cam = cam(b, [(3.0, (-1700, -1050, 0), 1.5, 66, 34, 18, (0, 190)), (4.05, (500, -420, 0), 1.25, 58, 8, 18, (0, 170))]); s.veil = (1., 0, 0)
    else:
        s.cam = cam(b, [(4.0, H + [30, 40, 0], 3.5, 38, 12, 9, (0, 120)), (4.62, H + [40, 60, 0], 3.0, 33, 7, 8, (0, 120)), (5.5, (0, 40, 0), .275, 26, -5, 2.5, (0, 140)), (6.02, (0, 40, 0), .262, 27, -6, 2.5, (0, 140))]); s.veil = (1., 0, 0)

P1, P2, P4, P5, P7, P8, P9, F = (2700., 0.), (4760., -1300.), (7300., -1000.), (9640., -2200.), (11800., -1300.), (13500., -1300.), (15900., -1300.), np.array([17904., -1296., 0.])
home = Panel(P1, (1280, 720), 1.5); table = Panel(P2, (1040, 2906), 1.5); done = Panel(P4, (1040, 640), 1.7)
sheet = Panel(P5, (1280, 2667), 1.4); lab = Panel(P7, (1280, 720), 1.62, crop=(190, 62, 890, 640)); post = Panel(P8, (1280, 720), 1.5, crop=(0, 52, 930, 640)); gate = Panel(P9, (1280, 720), 1.62, crop=(14, 62, 866, 652))
CELLS = BOX['cont.chips']; SPOT = next(c for c in CELLS if c['row'] == 2 and c['col'] == 6); SP = sheet.at(SPOT['x'] + 36, SPOT['y'] + 16); PC = np.array([*P8, 0.])
TOUR = [  # 63 件に分かれるところから、使い分けのカードまで、1 本につながった動き
    (6.0, (0, 40, 0), .262, 27, -6, 2.5, (0, 140)), (6.5, (-75, 60, 0), .60, 40, -6, 4, (0, 130)), (7.0, (-75, 60, 0), .635, 38, -3, 4, (0, 130)), (7.34, (405, -130, 30), 2.35, 30, 7, 9, (0, 60)), (7.84, (405, -160, 30), 2.55, 27, 9, 9, (0, 60)),
    (8.36, (0, 0, 0), 1., 9, 0, 3, (0, 0)), (9.72, (0, 0, 0), 1.06, 6, 1.5, 3, (0, 0)),
    (10.04, home.at(635, 300), .94, 32, -12, 6, (350, 40)), (10.9, home.at(635, 262), 1.02, 25, -8, 6, (350, 30)), (11.2, home.at(635, 296), 1.03, 21, -6, 6, (350, 0)), (11.95, home.at(635, 300), 1.05, 18, -5, 6, (350, 0)), (12.3, home.at(495, 288), 1.58, 16, -5, 6, (330, 10)), (13.4, home.at(500, 296), 1.66, 13, -3, 6, (330, 10)), (13.62, home.at(490, 326), 1.66, 13, -3, 6, (330, 30)), (13.84, home.at(490, 328), 1.68, 13, -3, 6, (330, 30)),
    (14.12, table.at(700, 640), 1.08, 30, -10, 6, (320, 40)), (14.72, table.at(700, 650), 1.12, 26, -8, 6, (320, 40)), (14.95, table.at(700, 660), 1.32, 32, -10, 8, (300, 60)), (15.24, table.at(690, 760), 1.32, 34, -12, 8, (300, 60)), (15.7, table.at(520, 1190), .47, 33, -13, 4, (330, 40)), (16.04, table.at(520, 1270), .45, 32, -13, 4, (330, 40)),
    (16.34, done.at(420, 196), 1.16, 27, -10, 6, (390, 0)), (16.92, done.at(420, 180), 1.3, 22, -7, 6, (390, -20)), (17.24, done.at(716, 420), 1.18, 24, -8, 7, (330, 20)), (17.88, done.at(716, 470), 1.24, 20, -6, 7, (330, 20)),
    (18.16, sheet.at(650, 800), .95, 48, -16, 7, (340, 50)), (18.5, sheet.at(650, 830), .92, 45, -14, 7, (340, 40)), (19.35, sheet.at(640, 1330), .40, 24, -9, 3, (370, 0)), (19.76, sheet.at(640, 1330), .415, 21, -7, 3, (370, 0)), (20.14, SP + [150, -40, 0], 1.75, 28, -11, 8, (330, 0)), (20.42, SP + [160, -46, 0], 1.82, 26, -10, 8, (330, 0)), (20.8, SP + [400, -330, 60], 1.14, 18, -6, 6, (365, 0)), (21.88, SP + [400, -340, 60], 1.21, 12, -3, 6, (365, 0)),
    (22.16, lab.at(612, 320), .84, 32, -12, 3, (380, 30)), (22.55, lab.at(612, 300), .87, 25, -8, 3, (380, 0)), (23.62, lab.at(612, 306), .89, 19, -5, 3, (380, 0)), (24.88, lab.at(612, 312), .91, 14, -3, 3, (380, 0)),
    (25.14, PC + [40, 40, 0], .80, 42, -13, 6, (350, 30)), (25.9, PC + [40, 40, 0], .86, 37, -9, 6, (350, 30)), (26.2, PC + [50, 60, 0], .94, 27, -7, 6, (350, 20)), (26.88, PC + [50, 60, 0], .98, 23, -5, 6, (350, 20)),
    (27.16, gate.at(404, 400), .88, 36, -13, 6, (370, 40)), (27.9, gate.at(404, 380), .92, 31, -10, 6, (370, 30)), (28.12, gate.at(400, 345), 1.0, 23, -7, 7, (380, 10)), (28.86, gate.at(400, 345), 1.03, 19, -5, 7, (380, 10)),
    (29.14, F, .93, 20, -3, 5, (0, 40)), (31.0, F, .985, 11, 1, 5, (0, 40)), (31.5, F, .8, 9, 3, 5, (0, 40))]  # 31.0 からは ending() が、同じ動きを原点で引き継ぐ (F は机の点の間隔 48 の倍数)

# ========== 1〜3 と 63 件 ==========
def title(s, b, t0, end=False):
    k = float(back(clamp((b - t0 + .06) / .26))); emblem(s, b, LOGO, pop_=mix(.9, 1, k), rise=float(back(clamp((b - t0 - .05) / .26))) if b > t0 + .05 else 0.)
    x, y, k = s.cam.project((0, -128, 0)); T = TYPE['name']; z = 9.80 if not end else 99
    say(s, 'name', x, y - T['h'] * k / 2, t0 + .06, z, b, scale=k, align='c', step=.012); x, y, k = s.cam.project((0, -292, 0)); T = TYPE['tag']; say(s, 'tag', x, y - T['h'] * k / 2, t0 + .3, z, b, scale=k, align='c', step=.02)
    s.white = .35 * float(np.exp(-max(b - t0, 0) * 12)) if b > t0 else 0

WHOLE = '解約しそう?\n何についての声?\n不満の強さは?'
KEYS = [(12.36 + 1.02 * n / len(WHOLE), n + 1) for n in range(len(WHOLE)) if WHOLE[n] != '\n']
CHIPS = BOX['askt.chips']; DROP = np.array([14.98 + (.045 * c['row'] + .018 * (c['col'] - 4) if c['row'] < 6 else .27 + .50 * ((c['row'] - 6) / 50) ** .75 + .012 * (c['col'] - 4)) + (.02 if 'flag' in c['cls'] else 0) for c in CHIPS])
def rain(s, P, chips, t, b, shot_, css, spin=90, fall=560, thick=4.5, dur=.2, seed=0):
    """札が 1 枚ずつ、正しい位置に落ちてくる。"""
    r = np.random.default_rng(seed).random((len(chips), 4)); u = clamp((b - t + dur) / dur); f = 1 - u; ok = u > 0
    if not ok.any(): return
    c = np.array([[q['x'], q['y'], q['w'], q['h']] for q in chips]); p = np.stack([P.pos[0] + (c[:, 0] + c[:, 2] / 2 - P.c[0]) * P.s, P.pos[1] - (c[:, 1] + c[:, 3] / 2 - P.c[1]) * P.s, P.pos[2] + P.thick / 2 + thick / 2 + .3 + fall * f ** 1.4], 1); p[:, 0] += f * 140 * (r[:, 0] - .5); p[:, 1] += f * 120 * (r[:, 1] - .5)
    a = slabs(len(chips), pos=p, rot=euler(f * spin * (r[:, 2] - .5) * 2, f * spin * (r[:, 3] - .5) * 2, f * 40 * (r[:, 0] - .5)), size=np.concatenate([c[:, 2:] * P.s, np.full((len(c), 1), thick)], 1), radius=5 * P.s, bevel=1.3, rough=.3, unlit=UNLIT, spec=.6, front='#ffffff', back='#dfe5ea', lf=-2, uv=np.stack([c[:, 0] / css[0], c[:, 1] / css[1], c[:, 2] / css[0], c[:, 3] / css[1]], 1)); s.add(a[ok], shot_, mesh='low')
COUNTS = [40, 52, 70, 95, 130, 170, 220, 280, 350, 430, 510, 590, 670, 750, 820, 880, 930, 965, 985, 1000]
def progress(b): return float(20 * seg(b, 14.96, 15.24, line) + 980 * seg(b, 15.24, 15.74, lambda x: x ** 1.7))

def column(s, b, badge, h, p, a, z, y=300):
    """左の見出し。badge は番号か札。"""
    T = TYPE[badge]; pop(s, badge, 104, y - T['h'] - 30, a, z, b); say(s, h, 104, y, a + .05, z, b); say(s, p, 106, y + TYPE[h]['h'] + 30, a + .24, z, b, step=.006, rise=26)

DROPPED, SENT = 10.95, 13.76
def ask_home(s, b):
    dip = -9 * float(settle(b, DROPPED - .01, 2.6, 7)); n = max([k for t, k in KEYS if NOW[0] >= t], default=0); A = 'home' if b < DROPPED else 'home-file' if not n else f'home-t{n:02d}'
    if DROPPED <= b < 11.03: s.add(home.body(dip), 'home', 'home-file', float(seg(b, DROPPED, 11.03, line)))
    else: s.add(home.body(dip), A)
    if 10.2 < b < 11.03: # ファイルを運んで落とす
        k = float(seg(b, 10.22, 10.84)); d = float(seg(b, 10.86, DROPPED, inn)); e = home.at(1330, 520, 0); t = home.at(635, 218, 0); p = mix(e, t, k); p[2] += mix(190, 16, d); a = 1 - float(seg(b, DROPPED, 11.02, line)); R = euler(mix(16, 0, d) * (1 - k * .4), mix(-24, 0, k), mix(-14, -2, k) * (1 - d)); s.add(slabs(1, pos=p, rot=R, size=(420, 150, 9), radius=20, bevel=2.4, rough=.3, unlit=UNLIT, front='#ffffff', back='#ffffff', lf=-2, alpha=a), 'cards/file')
        s.add(slabs(1, pos=p + R @ np.array([70, -74, 26]), rot=R, size=(64, 81, 2), radius=.5, bevel=.3, front='#ffffff', lf=-2, cut=1, spec=0, unlit=.6, alpha=a), 'cards/cursor')
    if 10.62 < b < 11.5: k = float(seg(b, DROPPED, 11.05)); s.add(home.frame(263, 152.3, 744, mix(134.2, 304.1, k), 5, 3.6, 5, '#3f8ae0', float(seg(b, 10.62, 10.8, back)), 1 - float(seg(b, 11.3, 11.5, line))))
    if 12.05 < b < 13.62: # 書く
        row = WHOLE[:n].count('\n'); col = len(WHOLE[:n].split('\n')[-1])
        if n < len(WHOLE) and n and WHOLE[n] == '\n' and NOW[0] > dict((k, t) for t, k in KEYS)[n] + .05: row, col = row + 1, 0
        if n or (b * 3) % 1 < .6: s.add(slabs(1, pos=home.at(292.5 + col * 13.55 + (4 if col else 0), 260 + row * 22.6, 4), size=(3.2, 27, 6), radius=1.5, bevel=1, front=BLUE, back=BLUE))
        s.add(home.frame(281, 241.2, 708, 85.2, 4, 3., 5, '#3f8ae0', float(seg(b, 12.1, 12.26, back)), min(float(seg(b, 12.1, 12.15, line)), 1 - float(seg(b, 13.45, 13.6, line)))))
    if b > 13.5: pr = max(0., 1 - abs(b - SENT) / .06); s.add(home.piece(281, 369.4, 94.8, 30, lift=float(seg(b, 13.52, 13.64)) * 16 * (1 - pr), scale=1.04, radius=16, thick=7), 'home-q3')
    home.pointer(s, b, [(13.42, 640, 470), (13.68, 330, 386), (13.80, 330, 386), (14.0, 420, 420)], [SENT])

GO = 14.63
def ask_table(s, b):
    s.add(table.body(), 'askt-bare'); i = max([k for k, c in enumerate(COUNTS) if progress(NOW[0]) >= c], default=0); h = 432 - 2
    s.add(table.piece(0, 118, 1040, h - 118, lift=.6, radius=0, thick=1.2, css=(1040, 432), front='#f5f5f5'), f'askt-b{i:02d}'); rain(s, table, CHIPS, DROP, b, 'askt', (1040, 2906))
    if 14.12 < b < 14.90: # 送る前の確認
        k = float(seg(b, 14.12, 14.34, out)); o = float(seg(b, 14.66, 14.88, inn)); p = table.at(706, 650, 110 + 420 * (1 - k)) + np.array([240 * o, 760 * o, 500 * o]); z = 1.62; D = Panel(p[:2], (1040, 640), z, z=p[2], thick=12, crop=(280, 122, 480, 396)); s.add(slabs(1, pos=p, rot=euler(24 * (1 - k) - 60 * o, 0, -20 * o), size=(480 * z, 396 * z, 12), radius=22, bevel=2.4, unlit=UNLIT, spec=.6, front='#ffffff', back='#ffffff', lf=-2, uv=D.uv(280, 122, 480, 396)), 'ask-confirm')
        D.pointer(s, b, [(14.28, 560, 430), (14.54, 700, 503), (14.67, 700, 503), (14.76, 740, 530)], [GO])

HIT = 16.9
def ask_done(s, b):
    s.add(done.body(-8 * float(settle(b, HIT, 2.6, 8))), 'ask-done' if b < HIT else 'ask-look')
    up = float(seg(b, 16.42, 16.62, back)) * (1 - float(seg(b, 16.84, HIT, inn))); X = (299.8, 94.4, 203.6, 26)
    if 16.42 < b < HIT: s.add(done.patch(*X)); s.add(done.frame(*X, 4.5, 3, 40 * up + 4, YELLOW, 1.)); s.add(done.piece(*X, lift=42 * up + 4, radius=9, thick=7, tint='#ffd873'), 'ask-done')
    if b >= HIT:
        s.add(done.frame(*X, 4.5, 3, 4, YELLOW))
        for n, c in enumerate(BOX['ask-look.chips'][:6]):
            t = 17.04 + .07 * n; k = float(seg(b, t, t + .16, back))
            if b > t and c['y'] < 630: s.add(done.piece(c['x'], c['y'], c['w'], c['h'], lift=2 + 22 * k, scale=1 + .10 * k, radius=9, thick=8, tint='#ffd873'), 'ask-look')
    done.pointer(s, b, [(16.36, 640, 330), (16.72, 420, 108), (16.95, 420, 108), (17.2, 560, 250)], [HIT - .02], z=90)

# ========== 使いみち ==========
CELLT = np.array([18.42 + .92 * (c['row'] / 29) ** .72 + .30 * ((c['col'] - 1) / 11) * (1 - .5 * c['row'] / 29) for c in CELLS])
fd = BOX['con-found.detail']; LINES = BOX['con-found.lines']; FRAC = [BOX[f'learn-s{n:02d}.at'][0] for n in range(15)]; SAME = [BOX[f'learn-s{n:02d}.count'] for n in range(15)]
SL = lambda b: 14 * float(seg(b, 22.62, 23.62, sine)); FIND = 20.96
def contracts(s, b):
    s.add(sheet.body(), 'cont-bare'); n = int((np.array([CELLT[k] for k, c_ in enumerate(CELLS) if c_['col'] == 12]) <= NOW[0]).sum()); i = max(0, min(29, n - 1)); s.add(sheet.piece(0, 142, 1280, 415 - 142, lift=.6, radius=0, thick=1.2, css=(1280, 415), front='#f5f5f5'), f'cont-b{i:02d}')
    X = (SPOT['x'], SPOT['y'], SPOT['w'], SPOT['h'])
    if b < 20.3: rain(s, sheet, CELLS, CELLT, b, 'cont', (1280, 2667), spin=150, fall=700, thick=6, dur=.24, seed=3)
    else:
        rest = [c_ for c_ in CELLS if c_ is not SPOT and c_['row'] < 9]; rain(s, sheet, rest, np.zeros(len(rest)), b, 'cont', (1280, 2667), thick=6)
        up = float(seg(b, 20.30, 20.5, back)); s.add(sheet.piece(*X, lift=30 * up, scale=1 + .18 * up, thick=8, radius=9), 'cont'); s.add(sheet.frame(*X, 5, 3, 30 * up + 8, RED, up, min(1., up)))
    sheet.pointer(s, b, [(19.86, SPOT['x'] + 260, SPOT['y'] + 180), (20.2, SPOT['x'] + 42, SPOT['y'] + 18), (20.34, SPOT['x'] + 42, SPOT['y'] + 18), (20.55, SPOT['x'] + 90, SPOT['y'] + 70)], [20.29], z=60)
    if b > 20.36:
        z = 1.86; k = float(seg(b, 20.38, 20.72, out)); p = SP + np.array([456, -330, 90.]) + np.array([500, -300, 300.]) * (1 - k); D = Panel(p[:2], (1280, 720), z, z=p[2], thick=14, crop=tuple(fd)); s.add(slabs(1, pos=p, rot=euler(10 * (1 - k), -46 * (1 - k), 8 * (1 - k)), size=(fd[2] * z, fd[3] * z, 14), radius=20, bevel=2.4, unlit=UNLIT, spec=.6, front='#f5f5f5', back='#e8ebee', lf=-2, uv=D.uv(*fd)), 'con-cell', 'con-found', float(seg(b, FIND + .02, FIND + .08, line)))
        if b > 20.74: D.pointer(s, b, [(20.76, 1120, 560), (20.9, 950, 456), (21.02, 950, 456), (21.2, 1130, 590)], [FIND], z=60)
        for n, (x, y, w, h) in enumerate(LINES): # 蛍光ペン
            t = 21.10 + .30 * n; k = float(seg(b, t, t + (.30 if n == 0 else .10), sine))
            if k > 0: s.add(D.piece(x, y - 1, max(2, w * k), h + 2, lift=.4, radius=3, thick=2, tint='#ffd23c'), 'con-found')

def learn(s, b):
    v = SL(b); n = int(round(SL(NOW[0]))); x = 228 + 814 * float(np.interp(v, range(15), FRAC)); s.add(lab.body(), f'learn-s{n:02d}')
    press = float(seg(b, 22.5, 22.62, line)) * (1 - float(seg(b, 23.66, 23.8, line))); s.add(slabs(1, pos=lab.at(x, 160.6, 12 + 6 * press), size=(38, 38, 22), radius=19, bevel=6, rough=.18, spec=1.3, front=BLUE, back=BLUE)); s.add(slabs(1, pos=lab.at((228 + x) / 2, 160.6, 3), size=(max(8, (x - 228) * lab.s), 11, 6), radius=5, bevel=2, rough=.25, front=BLUE, back=BLUE))
    lab.pointer(s, b, [(22.3, 470, 330), (22.5, 229, 168), (22.62, 229, 168), (22.63, x, 168), (23.66, x, 168), (23.95, 760, 320)] if b < 22.63 or b > 23.66 else [(22.0, x, 168), (24, x, 168)], [], z=40)
    if not 22.2 < b < 25: return
    # 200 件を小さな札で。青は任せて同じ、赤は違った分、黄はあなたが見る分
    same, wrong, you = SAME[n]; t = np.arange(200); d = seg(b, 22.24 + t * .0012, 22.4 + t * .0012, out); fl = 180 * np.where(t < same + wrong, 1., 0.); flip = fl
    if v < 13.99 and b > 22.62: prev = SAME[max(0, n - 1)]; flip = np.where((t >= prev[0] + prev[1]) & (t < same + wrong), 180 * clamp((v - (n - .5)) * 1.6), fl)
    colour = np.where((t < same)[:, None], linear(BLUE), linear(RED)); yk = seg(b, 23.62 + (t - 175) * .008, 23.8 + (t - 175) * .008) * (t >= 175); front = mix(np.tile(linear('#ffffff'), (200, 1)), np.tile(linear(YELLOW), (200, 1)), yk[:, None])
    o = float(seg(b, 24.76, 24.94, inn)); rows_ = [s.cam.at_depth(116 + 26 * (k % 20), 824 + 18 * (k // 20) + 330 * (1 - d[k]) + 300 * o, 1.2) for k in range(200)]; s.add(slabs(200, pos=np.array(rows_), rot=s.cam.R @ euler(flip, 0, 0), size=(21 / 1.2, 13.5 / 1.2, 1.6), radius=2, bevel=.4, rough=.4, unlit=.6, cut=-1, front=front, back=colour), mesh='low')

NEW = 41; na = np.arange(NEW); nr = np.random.default_rng(41).random((NEW, 6)); NLAND = 25.34 + .34 * na / NEW + .03 * nr[:, 0]; NYOU = np.isin(na, [10, 23, 32])
def arrivals(s, b):
    c = PC
    # 前に見た 559 件の山は奥へ下がり、新しい 41 件だけが前に並ぶ
    n = 559; i = np.arange(n); pile = i % 6; lay = i // 6; away = float(seg(b, 25.3, 25.7)); px = c[0] - 420 + 170 * pile; py = c[1] + 400 + 260 * away; r = np.random.default_rng(5).random((n, 3)); s.add(slabs(n, pos=np.stack([px + 6 * (r[:, 0] - .5), np.full(n, py) + 5 * (r[:, 1] - .5), 2 + lay * 3.2 * 1.], 1), rot=euler(0, 0, 3 * (r[:, 2] - .5)), size=(150, 89, 3), radius=7, bevel=.7, front='#b9c6d3', back='#b9c6d3'), mesh='low')
    if b < 25.0: return
    cols = 7; gx = c[0] + 60 + (na % cols - 3) * 164; gy = c[1] + 190 - (na // cols) * 102; u = clamp((b - NLAND + .34) / .34); f = 1 - u; fl = clamp((b - (25.76 + .10 * nr[:, 1] + .02 * (na % cols))) / .16); up = seg(b, 25.96, 26.12, back) * NYOU
    y3 = np.cumsum(NYOU) - 1; tx = np.where(NYOU, c[0] + 60 + (y3 - 1) * 330, gx); ty = np.where(NYOU, c[1] - 262, gy - 900); m = soft(clamp((b - 26.02 - .05 * nr[:, 2]) / .30)); X = mix(gx, tx, m); Y = mix(gy, ty, m); Z = 3 + 900 * (1 - u ** 1.8) + np.sin(fl * np.pi) * 60 + up * 60 * (1 - m) + np.where(NYOU, 300 * np.sin(m * np.pi) + 40 * m, -0.); sc = np.where(NYOU, mix(1., 2.0, m), 1.); ok = (u > 0) & (NYOU | (m < 1))
    if ok.any(): s.add(slabs(NEW, pos=np.stack([X + f * 300 * (nr[:, 3] - .5), Y + f * 300 * (nr[:, 4] - .5), Z], 1), rot=euler(f * 150 * (nr[:, 3] - .5) + 180 * soft(fl), f * 150 * (nr[:, 4] - .5), f * 90 * (nr[:, 5] - .5)), size=np.stack([150 * sc, 89 * sc, np.full(NEW, 3.)], 1), radius=7 * sc, bevel=.7, front='#ffffff', back=np.where(NYOU[:, None], linear(YELLOW), linear(BLUE)), lf=LAYER['front'] + na, lb=np.where(NYOU, LAYER['yellow'] + 13 + y3 * 2, LAYER['blue'] + na % COUNT['blue']))[ok])
    if b > 26.0: # 実際の画面
        k = float(seg(b, 26.02, 26.36, out)); P = Panel(post.pos[:2] + [60, 150 + 900 * (1 - k)], (1280, 720), 1.24, z=40 + 260 * (1 - k), crop=(4, 58, 928, 340)); s.add(P.body(rot=euler(-30 * (1 - k), 0, 0)), 'new-after'); h = float(seg(b, 26.44, 26.6, back)); X = (168.5, 107.2, 144, 60)
        if b > 26.44: s.add(P.patch(*X)); s.add(P.piece(*X, lift=20 * h, scale=1 + .1 * h, radius=16, thick=8, tint='#ffe08a'), 'new-after'); s.add(P.frame(*X, 7, 3.4, 20 * h + 2, YELLOW, h))

ROWS = [(33, 177.1, 826, 39.7), (33, 216.8, 826, 59.8), (33, 276.6, 826, 39.7), (33, 316.3, 826, 59.8), (33, 376.1, 826, 39.7), (33, 415.8, 826, 39.7), (33, 455.5, 826, 59.8), (33, 515.3, 826, 39.7), (33, 555, 826, 39.7), (33, 594.7, 826, 39.7), (33, 634.4, 826, 39.7)]
STOP = 27.97; ROWT = {i: 27.1 + (.055 * n if i > 3 else .055 * 7 + .43 if i == 3 else 1.02 + .05 * (2 - i)) for n, i in enumerate(range(10, -1, -1))}
def watch(s, b):
    s.add(gate.body(-10 * float(settle(b, STOP, 2.8, 8))), 'guard-log'); s.add(gate.piece(20, 170, 852, 540, lift=.2, radius=0, thick=1, css=(1, 1), uv=(.02, .25, .001, .001)), 'guard-log')
    for i in range(10, -1, -1): # 古い記録から順に 1 行ずつ滑り込み、前の行を下へ押し出す
        t = ROWT[i]; k = float(seg(b, t, t + .17, out)); x, y, w, h = ROWS[i]
        if b < t: continue
        shift = sum(ROWS[j][3] * (1 - float(seg(b, ROWT[j], ROWT[j] + .12))) for j in range(i)); up = float(seg(b, STOP - .02, STOP + .14, back)) if i == 3 else 0.
        if y - shift < 170: shift = y - 176
        s.add(gate.piece(x, y + .6, w, h - 1.2, lift=2 + 34 * up + 90 * (1 - k), off=(300 * (1 - k), -shift), scale=1 + .03 * up, radius=6, thick=5, tint='#ffe3e0' if up > 0 else None), 'guard-log')
        if i == 3 and up > 0:
            s.add(gate.frame(x, y - shift, w, h, 6, 3.6, 36 * up, RED, up)); k = float(seg(b, STOP + .03, STOP + .13, inn))
            if b > STOP + .02: s.add(slabs(1, pos=gate.at(655, y - shift + 28, 52 + 700 * (1 - k)), rot=euler(0, 0, 7), size=(240, 88, 14), radius=20, bevel=3, rough=.25, front='#ffffff', back=RED, lf=-2), 'cards/stop')

FIT = [('cards/fit1', -652, 440, 29.25, -1.6), ('cards/fit2', -178, 440, 29.5, 1.2), ('cards/fit3', 448, 740, 30.0, -.6)]
def fit(s, b, at=F):
    for name, x, w, t, r in FIT: # 横から滑り込む。見出しの上は通らない
        u = clamp((b - t + .34) / .34); f = float((1 - u) ** 2.2); o = float(seg(b, 31.02 + (x + 700) * .00012, 31.4 + (x + 700) * .00012, inn)); d = float(settle(b, t, 3, 9))
        if u > 0: s.add(slabs(1, pos=at + [x + 1900 * f, -78 - 60 * f - 1500 * o, 14 + 190 * float(np.sin(np.pi * min(1, f * 1.0))) + 260 * o + 8 * abs(d)], rot=euler(f * 16 - 50 * o, -f * 38 + d * 2, r * .4 - f * 16), size=(w, 460, 18), radius=30, bevel=3.2, rough=.26, spec=.8, unlit=.3, front='#ffffff', back='#e6eaee', lf=-2), name)

def ending(s, b):
    s.cam = cam(b, [(29.14, (0, 0, 0), .93, 20, -3, 5, (0, 40)), (31.0, (0, 0, 0), .985, 11, 1, 5, (0, 40)), (31.5, (0, 0, 0), .8, 9, 3, 5, (0, 30)), (32.05, (0, -30, 0), 1., 9, 0, 3, (0, -40)), (34.4, (0, -30, 0), 1.05, 5, 1.5, 3, (0, -40))]); field(s, max(b, 9.), gather(b))
    if b < 31.7: fit(s, b, np.zeros(3))
    if b > 31.92: title(s, b, 32.0, True)
    say(s, 'e1', 960, 846, 32.62, 99, b, align='c', step=.008, rise=24); say(s, 'e2', 960, 912, 32.78, 99, b, align='c', step=.004, rise=20); say(s, 'e3', 960, 1000, 32.95, 99, b, align='c', step=.0012, rise=12)

# ========== 文字 ==========
def words(s, b, n):
    """画面に固定した文字。件数は n (コマの時刻) で決めて、1 コマの中で数字が混ざらないようにする。"""
    if b < 2.94: # 件数は、着地した枚数
        txt = f'{max(1, int((LAND <= n).sum())):,}'; G = {c['c']: c['w'] for c in TYPE['digits']['chars']}; wn = sum(G[ch] * (.62 if ch == ',' else 1) for ch in txt); w1, w2 = TYPE['h1a']['w'], TYPE['h1b']['w']; x = 960 - (w1 + wn + w2 + 44) / 2; o = 1 - float(seg(b, 2.84, 2.94, line)); i = float(seg(b, .02, .2, out)); k = 1 + .14 * float(bump(b, 2.5, .16))
        say(s, 'h1a', x, 86, -.12, 2.94, b); digits(s, txt, x + w1 + 14 - wn * (k - 1) / 2, 92 - 34 * (1 - o) - 75 * (k - 1), k, a=o * i, id='digitsb' if n > 2.5 else 'digits'); say(s, 'h1b', x + w1 + wn + 40, 86, -.05, 2.94, b)
    say(s, 'h2', 960, 88, 3.03, 4.0, b, align='c')
    if 4.0 < b < 6: w1, w2 = TYPE['h3a']['w'], TYPE['h3b']['w']; x = 960 - (w1 + w2 + 26) / 2; say(s, 'h3a', x, 88, 4.05, 5.94, b); say(s, 'h3b', x + w1 + 26, 88, 4.40, 5.94, b)
    if 6 < b < 7.12:
        W = [TYPE[k]['w'] for k in ('h4a', 'h4b')]; x = 960 - (W[0] + W[1] + 188 + TYPE['h4c']['w'] + 60) / 2; say(s, 'h4a', x, 88, 6.03, 7.06, b); say(s, 'h4b', x + W[0] + 20, 88, 6.12, 7.06, b); x += W[0] + W[1] + 40; pop(s, 'mark63', x, 99, 6.28, 7.06, b); say(s, 'h4n', x + 94, 108, 6.32, 7.06, b, align='c'); say(s, 'h4c', x + 208, 88, 6.24, 7.06, b)
        for id, big, x, y, colour, t in [('sure', '937', 200, 905, 'digitsb', 6.5), ('you', '63', 1060, 905, 'digits', 6.62)]:
            if b > t: k = float(expo(clamp((b - t) / .26))) ; o = 1 - float(seg(b, 6.95, 7.06, line)); w = digits(s, big, x, y + 40 * (1 - k), .74, a=k * o, id=colour); s.ink.whole('ken', x + w + 34, y + 66 + 40 * (1 - k), 1, k * o); say(s, id, x + w + 76, y + 40, t + .05, 7.06, b)
    column(s, b, 'b1', 's1', 's1p', 9.94, 11.95); column(s, b, 'b2', 's2', 's2p', 12.02, 13.90); column(s, b, 'b3', 's3', 's3p', 14.02, 16.06); column(s, b, 'b4', 's4', 's4p', 16.14, 17.92)
    if 14.92 < b < 16.06: o = 1 - float(seg(b, 15.96, 16.06, line)); k = float(seg(b, 14.92, 15.06, out)); w = digits(s, f'{int(round(progress(n))):,}', 100, 770 + 30 * (1 - k), 1.12 * (1 + .1 * float(bump(b, 15.70, .13))), a=k * o, id='digitsb'); s.ink.whole('ken', 100 + w + 44, 770 + 112 + 30 * (1 - k), 1.3, k * o)
    column(s, b, 'k1', 'c1', 'c1p', 18.0, 20.36); column(s, b, 'k1', 'c2', 'c2p', 20.42, 21.94); column(s, b, 'k3', 'c3', 'c3p', 22.0, 24.92, 236); column(s, b, 'k4', 'c4', 'c4p', 25.0, 26.92); column(s, b, 'k5', 'c5', 'c5p', 27.0, 28.92)
    if 18.6 < b < 20.36: # 30 件 × 12 項目
        o = 1 - float(seg(b, 20.25, 20.36, line)); k = float(seg(b, 18.6, 18.8, out)); y = 800 + 30 * (1 - k); a = k * o; w = digits(s, '30', 100, y, .8, a=a, id='digitsb'); T = TYPE['m5']; say(s, 'm5', 100 + w + 12, y + 52, 18.6, 20.36, b, scale=1.2); x = 100 + w + 12 + T['w'] * 1.2 + 18; w = digits(s, '12', x, y, .8, a=a, id='digitsb'); say(s, 'm6', x + w + 12, y + 52, 18.6, 20.36, b, scale=1.2)
    if 22.7 < b < 24.92:
        same, wrong, _ = SAME[int(round(SL(n)))]; o = 1 - float(seg(b, 24.82, 24.92, line)); k = float(seg(b, 22.7, 22.9, out)); y = 640; a = k * o; w = max(digits(s, str(v), 104, y + 88 * j, .56, a=a, id='digitsb') for j, v in enumerate((same + wrong, same))); [say(s, m, 104 + w + 12, y + 31 + 88 * j, 22.7 + .08 * j, 24.92, b) for j, m in enumerate(('m1', 'm2'))]
    if 26.1 < b < 26.94:
        y = 790; o = 1 - float(seg(b, 26.82, 26.92, line)); k = float(seg(b, 26.1, 26.26, out)); w = digits(s, '41', 104, y, .72, a=k * o, id='digitsb'); say(s, 'm3', 104 + w + 10, y + 46, 26.12, 26.92, b)
        if b > 26.4: x = 104 + w + 10 + TYPE['m3']['w'] + 74; pop(s, 'mark3', x - 52, y - 8, 26.4, 26.92, b); digits(s, '3', x, y + 2, .72, 'c', a=o * float(seg(b, 26.4, 26.5, line))); say(s, 'm4', x + 64, y + 46, 26.46, 26.92, b)
    say(s, 'f1', 960, 104, 29.02, 31.1, b, align='c')
    if 10.1 < b < 28.9: o = min(float(seg(b, 10.1, 10.3, line)), 1 - float(seg(b, 28.75, 28.9, line))); [s.ink.glyph(c, 104 + c['x'] + c['w'] / 2, 1022 + c['y'] + c['h'] / 2, 1, 1, 0, o) for c in TYPE['note']['chars']]

SCENES = [(9.70, 14.2, ask_home), (13.8, 16.4, ask_table), (15.98, 18.2, ask_done), (17.84, 22.2, contracts), (21.82, 25.2, learn), (24.8, 27.2, arrivals), (26.8, 29.2, watch), (28.8, 31.0, fit)]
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
    for b, v in [(9.88, .9), (12.12, .35), (13.98, .9), (15.5, .4), (16.19, .9), (17.08, .35), (18.02, .9), (19.0, .4), (19.96, .6), (22.02, .9), (25.0, .9), (27.0, .9), (29.0, .9), (31.25, .8)]: cue(b, 'whoosh', v, .25)
    for b in (9.98, 12.06, 14.06, 16.18, 18.04, 20.46, 22.04, 25.04, 27.04): cue(b, 'pop', .5, -.45)
    cue(10.5, 'whoosh', .35, .5); cue(DROPPED, 'thud', .9, .2)
    for t, n in KEYS: cue(t, 'key', .7 + .3 * J[n, 0], .1)
    cue(SENT, 'click', 1.); cue(14.2, 'slide', .7, .3); cue(GO, 'click', 1., .3); cue(14.78, 'slide', .5, .3)
    for c, t in zip(CHIPS, DROP): cue(t, 'card', .5 if c['row'] < 6 else .16, .15 + .2 * (c['col'] - 5))
    for n in range(6): cue(14.98 + .045 * n + .02, 'note', .5, .3, n)
    cue(15.75, 'done', .9); cue(16.52, 'pop', .6, .2); cue(HIT - .02, 'click', 1., .2)
    for n in range(5): cue(17.12 + .07 * n, 'note', .55, .2 + .1 * (n % 3), n + 2)
    for c, t in zip(CELLS, CELLT): cue(t, 'card', .20, .1 + .06 * (c['col'] - 5))
    cue(19.62, 'done', .5); cue(20.29, 'click', 1.); cue(20.42, 'slide', .8, .4); cue(FIND, 'click', 1., .3); cue(21.10, 'marker', 1., .3, d=.30); cue(21.40, 'marker', .8, .1, d=.10)
    cue(22.5, 'click', .8)
    for n in range(1, 15): cue(22.62 + float(np.interp(n - .5, [14 * sine(x) for x in np.linspace(0, 1, 60)], np.linspace(0, 1, 60))), 'note', .5, -.3 + .05 * n, n)
    cue(23.64, 'done', .8)
    for t in NLAND: cue(t, 'card', .4, .3 * nr[0, 0])
    for k in range(NEW): cue(25.84 + .10 * nr[k, 1] + .02 * (k % 7), 'flip', .35, .1 * (k % 7))
    cue(26.06, 'slide', .8, .2); cue(26.42, 'pop', 1.); cue(26.46, 'note', .7, 0, 7)
    for i, t in ROWT.items(): cue(t + .1, 'slide' if i == 3 else 'card', .7, .3)
    cue(STOP + .13, 'stamp', 1., .2)
    for (_, x, w, t, r_), v in zip(FIT, (.7, .7, 1.)): cue(t - .16, 'slide', .6, .4); cue(t, 'thud', v, x / 900)
    cue(30.02, 'shine', .5); cue(31.05, 'riser', 1., d=.93); cue(31.99, 'boom', 1.); cue(32.02, 'shine', 1.)
score()

NOW = [0.]
def scene(t, now=None):
    """その瞬間の中身。now は、いま描いているコマの時刻。"""
    b = (t - START) / BAR; NOW[0] = (t if now is None else now) / BAR - START / BAR; s = Scene()
    if b < 6.0: hook(s, b)
    elif b < 31.0: s.cam = cam(b, TOUR); s.veil = (float(1 - seg(b, 7.02, 7.25)), float(seg(b, 9.78, 10.0) * (1 - seg(b, 28.88, 29.06))), 0)
    else: ending(s, b)
    if b < 10.05:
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
    fast = [(.5, 3.0), (4.5, 5.6), (6.0, 7.4), (7.8, 8.4), (9.7, 10.1), (13.8, 14.16), (15.2, 15.85), (16.0, 16.36), (17.84, 18.2), (19.7, 20.18), (20.4, 20.8), (21.84, 22.2), (24.84, 25.18), (26.84, 27.2), (28.82, 29.17), (31.0, 32.0)]
    return 128 if any(a <= b <= z for a, z in fast) else 64
