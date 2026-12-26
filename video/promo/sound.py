"""BGM (video/Launch Theme.mp3、108 BPM) を小節単位でつなぎ、film.py の合図に効果音を合わせて mix.wav を作る。

    .venv\\Scripts\\python promo\\sound.py [出力先]

render.py が cues.json を書いてから呼ぶ。効果音はすべてここで合成する。音程は曲 (ニ長調) に合わせ、紙の音を中心にする。
"""
import json, subprocess, sys, wave
from pathlib import Path
import numpy as np

HERE = Path(__file__).resolve().parent; OUT = Path(sys.argv[1]) if len(sys.argv) > 1 else HERE.parent / 'output/promo'
SR, BAR, START, END = 48000, 60 / 108 * 4, .167, 149.
rng = np.random.default_rng(7); N = round(END * SR); at = lambda s: round(s * SR)
raw = subprocess.run(['ffmpeg', '-v', 'error', '-i', str(HERE.parent / 'Launch Theme.mp3'), '-f', 'f32le', '-ac', '2', '-ar', str(SR), '-'], capture_output=True, check=True).stdout
song = np.frombuffer(raw, np.float32).reshape(-1, 2)

# ---------- 曲 ----------
# 原曲の 0〜60 小節のあと、最後の盛り上がりの 81〜84 小節、最後の和音の 89 小節へ飛ぶ。和音が 65 小節目 = 締めのロゴに重なる。つなぎはキックの直前で短く重ねる。
cut = lambda b: at(START + b * BAR - .012); fade = at(.03); ramp = np.linspace(0, np.pi / 2, fade)[:, None]; music = song[:cut(61) + fade].astype('f8')
for a, z in ((cut(81), cut(85) + fade), (cut(89), len(song))): part = song[a:z].astype('f8'); music[-fade:] = music[-fade:] * np.cos(ramp) + part[:fade] * np.sin(ramp); music = np.concatenate([music, part[fade:]])
music = np.pad(music, ((0, max(0, N - len(music))), (0, 0)))[:N] * .62

# ---------- 音の部品 ----------
def env(n, attack, decay): t = np.arange(n) / SR; return np.minimum(t / attack, 1) * np.exp(-t / decay)
def tone(f, dur, decay, attack=.002, parts=((1, 1),)): n = at(dur); t = np.arange(n) / SR; return sum(v * np.sin(2 * np.pi * f * k * t) * np.exp(-t * (k - 1) * 4) for k, v in parts) * env(n, attack, decay)
def noise(dur, lo, hi, soft=.35):
    """lo〜hi の帯の雑音。端はなだらかに落とす。"""
    n = at(dur); q = np.fft.rfftfreq(n, 1 / SR); g = 1 / (1 + (lo / np.maximum(q, 1)) ** (2 / soft)) / (1 + (q / hi) ** (2 / soft)); x = np.fft.irfft(np.fft.rfft(rng.standard_normal(n)) * g, n); return x / np.abs(x).max()
def sweep(dur, lo, hi, shape):
    """雑音の帯が時間とともに動く音。lo, hi: 帯の中心 (始め, 終わり)。"""
    n = at(dur); w, hop = 2048, 512; x = np.zeros(n + w); win = np.hanning(w); q = np.fft.rfftfreq(w, 1 / SR)
    for i in range(0, n, hop):
        k = i / n; f = lo * (hi / lo) ** shape(k); x[i:i + w] += np.fft.irfft(np.fft.rfft(rng.standard_normal(w) * win) * np.exp(-(np.log2(np.maximum(q, 20) / f) / .9) ** 2), w)
    return x[:n] / np.abs(x[:n]).max()
SCALE = [0, 2, 4, 7, 9]; note = lambda i, base=587.33: base * 2 ** (i // 5 + SCALE[i % 5] / 12)  # レ・ミ・ファ♯・ラ・シ
def grain(lo, hi, decay): x = noise(.09, lo, hi); n = len(x); y = x * env(n, .0015, decay); k = at(.011); y[k:] += .55 * x[:n - k] * env(n - k, .001, decay * .8); return y
CARD = [grain(500 + 90 * k, 4200 + 350 * k, .010 + .0012 * (k % 4)) + tone(170 + 14 * k, .09, .014) * .6 for k in range(12)]; FLIP = [grain(1300 + 160 * k, 7600 + 300 * k, .013 + .001 * (k % 5)) for k in range(12)]; KEY = [grain(1100, 5200 + 300 * k, .006) + tone(300 + 22 * k, .09, .009) * .5 for k in range(6)]

def sfx(c, i):
    """(乾いた音, 残響に送る割合)。"""
    k, v, d = c['kind'], c['v'], c['d']
    if k == 'card': return CARD[i % 12] * .15 * v, .10
    if k == 'flip': return FLIP[i % 12] * .13 * v, .12
    if k == 'key': return KEY[i % 6] * .17 * v, .05
    if k == 'click': return (grain(1800, 9000, .004) * .22 + tone(1174.7, .09, .008) * .10) * v, .10
    if k == 'note': f = note(c['n']); return tone(f, .7, .13, .0015, ((1, 1), (2, .30), (3.01, .12), (5.4, .05))) * .062 * v, .45
    if k == 'pop': n = at(.2); t = np.arange(n) / SR; return (np.sin(2 * np.pi * (330 * t + 1500 * t * t)) * env(n, .003, .04) * .16 + np.pad(grain(2000, 9000, .004), (0, n - at(.09))) * .05) * v, .25
    if k == 'thud': x = tone(92, .5, .09, .002, ((1, 1), (1.5, .35), (2.3, .15))) * .42; y = grain(300, 2600, .022); x[:len(y)] += y * .22; return x * v, .22
    if k == 'slide': x = sweep(.34, 900, 3600, lambda q: q); return x * np.sin(np.pi * np.linspace(0, 1, len(x)) ** .7) ** 2 * .085 * v, .2
    if k == 'marker': x = sweep(max(d, .15) + .05, 2600, 3800, lambda q: q); n = len(x); t = np.linspace(0, 1, n); return x * np.minimum(t * 14, 1) * np.minimum((1 - t) * 10, 1) * (.75 + .25 * np.sin(np.arange(n) / SR * 2 * np.pi * 31)) * .06 * v, .12
    if k == 'whoosh': x = sweep(.72, 260, 2600, lambda q: np.sin(np.pi * q)); return x * np.sin(np.pi * np.linspace(0, 1, len(x)) ** .85) ** 3 * .20 * v, .30
    if k == 'riser': x = sweep(d, 300, 7500, lambda q: q ** 1.4); t = np.linspace(0, 1, len(x)); return x * t ** 2.6 * np.minimum((1 - t) * 40, 1) * .15 * v, .35
    if k == 'boom': n = at(1.6); t = np.arange(n) / SR; x = np.sin(2 * np.pi * (36.7 * t - 3.6 * np.exp(-t * 14))) * env(n, .003, .42) * .50; y = noise(.5, 60, 900) * env(at(.5), .002, .07); x[:len(y)] += y * .22; return x * v, .25
    if k == 'stamp': x = tone(73.4, .9, .16, .002, ((1, 1), (2, .5), (3, .2))) * .46; y = grain(200, 3800, .03); x[:len(y)] += y * .34; z = tone(220, .9, .2, .002, ((1, 1), (1.189, .8), (2, .2))); return (x + z * .075) * v, .35
    if k in ('done', 'shine'):
        seq, gap = ([5, 8, 10], .075) if k == 'done' else ([5, 7, 8, 10, 12, 15], .042); x = np.zeros(at(2.0))
        for n, j in enumerate(seq): y = tone(note(j), 1.4, .28 if k == 'done' else .42, .002, ((1, 1), (2, .22), (3.01, .08))) * (1 - .08 * n); s = at(n * gap); x[s:s + len(y)] += y
        return x * (.075 if k == 'done' else .05) * v, .6
    raise KeyError(k)

# ---------- 並べる ----------
dry, send, duck = np.zeros((N, 2)), np.zeros((N, 2)), np.ones(N); LEAD = dict(whoosh=.36, slide=.17)  # 山が合図の時刻に来るように早める
for i, c in enumerate(json.loads((OUT / 'cues.json').read_text('utf8'))):
    x, wet = sfx(c, i); s = max(0, at(c['t'] - LEAD.get(c['kind'], 0.))); x = x[:N - s]; pan = np.full(len(x), c['pan'])
    if c['kind'] == 'whoosh': pan = np.clip(np.linspace(1, -1, len(x)) * .7, -1, 1)  # カメラが右へ動くと、音は左へ抜ける
    y = x[:, None] * np.stack([np.sqrt((1 - pan) / 2), np.sqrt((1 + pan) / 2)], 1) * 1.41; dry[s:s + len(x)] += y; send[s:s + len(x)] += y * wet
    if c['kind'] in ('boom', 'stamp'): t = np.arange(min(at(.7), N - s)) / SR; duck[s:s + len(t)] = np.minimum(duck[s:s + len(t)], 1 - .30 * c['v'] * np.exp(-t / .16))
n = at(1.9); t = np.arange(n) / SR; ir = np.stack([noise(1.9, 250, 6500) for _ in range(2)], 1) * (np.exp(-t / .34) * np.minimum(t / .012, 1))[:, None]; ir /= np.sqrt((ir ** 2).sum(0)); size = 1 << int(np.ceil(np.log2(N + n)))
wet = np.stack([np.fft.irfft(np.fft.rfft(send[:, k], size) * np.fft.rfft(ir[:, k], size), size)[:N] for k in range(2)], 1)
mix = music * duck[:, None] + dry + wet * .8; mix[-at(1.2):] *= np.linspace(1, 0, at(1.2))[:, None] ** 1.5

raw = OUT / 'mix-raw.wav'
with wave.open(str(raw), 'wb') as w: w.setnchannels(2); w.setsampwidth(2); w.setframerate(SR); w.writeframes((np.clip(mix * .6, -1, 1) * 32767).astype('<i2').tobytes())
# 全体を一定の倍率で -16 LUFS にそろえ、頭だけを抑える。
r = subprocess.run(['ffmpeg', '-hide_banner', '-i', str(raw), '-af', 'ebur128', '-f', 'null', '-'], capture_output=True, text=True).stderr
lufs = float(r.rsplit('I:', 1)[1].split()[0]); gain = -16 - lufs
subprocess.run(['ffmpeg', '-v', 'error', '-y', '-i', str(raw), '-af', f'volume={gain}dB,alimiter=limit=0.84:level=false', '-ar', str(SR), str(OUT / 'mix.wav')], check=True)
db = lambda x: round(20 * np.log10(np.sqrt((x ** 2).mean()) + 1e-9), 1)
print('raw LUFS', lufs, 'gain', round(gain, 2), 'music', db(music), 'effects', db(dry + wet * .8), 'peak', round(float(np.abs(mix).max()), 2))
