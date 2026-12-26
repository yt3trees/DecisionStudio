"""BGM (video/Reveal Mode.mp3) を小節単位でつなぎ、film.js の合図に効果音を合わせて mix.wav を作る。

    python video/promo/sound.py [出力先]

render.py が cues.json を書いてから呼ぶ。
"""
import json, subprocess, sys, wave
from pathlib import Path
import numpy as np

HERE = Path(__file__).resolve().parent; OUT = Path(sys.argv[1]) if len(sys.argv) > 1 else HERE.parent / 'output/promo'
SR, BAR, START, END = 48000, .5535 * 4, .095, 76.0
rng = np.random.default_rng(7)
raw = subprocess.run(['ffmpeg', '-v', 'error', '-i', str(HERE.parent / 'Reveal Mode.mp3'), '-f', 'f32le', '-ac', '2', '-ar', str(SR), '-'], capture_output=True, check=True).stdout
song = np.frombuffer(raw, np.float32).reshape(-1, 2)
N = round(END * SR); mix = np.zeros((N, 2)); at = lambda s: round(s * SR)

# 原曲の 0〜15 小節のあと、4 小節目に戻って最後まで。つなぎはキックの直前で短く重ねる。
cut, fade = START + 16 * BAR - .012, at(.02)
a, b = song[:at(cut) + fade].copy(), song[at(cut - 12 * BAR):].copy()
ramp = np.linspace(0, np.pi / 2, fade)[:, None]; a[-fade:] *= np.cos(ramp); b[:fade] *= np.sin(ramp)
mix[:len(a)] += a; p = at(cut); b = b[:N - p]; mix[p:p + len(b)] += b
mix *= .62

def env(n, attack, decay): t = np.arange(n) / SR; return np.minimum(t / attack, 1) * np.exp(-t / decay)
def tone(f, dur, decay, attack=.002, parts=((1, 1),)):
    n = at(dur); t = np.arange(n) / SR; return sum(v * np.sin(2 * np.pi * f * k * t) for k, v in parts) * env(n, attack, decay)
def noise(dur, lo, hi):
    n = at(dur); f = np.fft.rfft(rng.standard_normal(n)); q = np.fft.rfftfreq(n, 1 / SR); f[(q < lo) | (q > hi)] = 0; x = np.fft.irfft(f, n); return x / np.abs(x).max()
PENTA = [0, 2, 4, 7, 9, 12, 14, 16, 19, 21, 24]
note = lambda i, base=523.25: base * 2 ** (PENTA[i % len(PENTA)] / 12)

def sfx(kind, v):
    if kind == 'flip': x = noise(.07, 900, 6500); return x * env(len(x), .004, .016) * .13 * (.5 + v / 2)
    if kind == 'tick': return tone(note(int(v * 10.99), 659.25), .16, .035, parts=((1, 1), (2, .25))) * .055
    if kind == 'key': x = noise(.05, 1500, 7000); return x * env(len(x), .001, .009) * .13 * v
    if kind == 'click': x = noise(.05, 1800, 9000); return x * env(len(x), .0008, .006) * .26 + tone(1250, .05, .008) * .1
    if kind == 'pop': n = at(.16); t = np.arange(n) / SR; return np.sin(2 * np.pi * (420 * t + 1100 * t * t)) * env(n, .003, .045) * .16 * v
    if kind == 'drop': return tone(150, .3, .07, parts=((1, 1), (2, .4))) * .3
    if kind == 'whoosh': x = noise(.62, 350, 4200); t = np.linspace(0, 1, len(x)); return x * np.sin(np.pi * t ** .8) ** 3 * .16 * v
    if kind == 'land': n = at(.9); t = np.arange(n) / SR; return np.sin(2 * np.pi * (52 * t - 6 * np.exp(-t * 16))) * env(n, .003, .24) * .3 * v
    if kind == 'stop': return (tone(311.1, .5, .13, parts=((1, 1), (3, .2))) + np.pad(tone(233.1, .4, .14, parts=((1, 1), (3, .2))), (at(.1), 0))[:at(.5)]) * .13
    if kind in ('done', 'shine'):
        seq, gap = ((783.99, 1046.5, 1318.5), .07) if kind == 'done' else ((1318.5, 1568, 2093, 2637), .045)
        x = np.zeros(at(1.3))
        for i, f in enumerate(seq): y = tone(f, .9, .24 if kind == 'done' else .3, parts=((1, 1), (2, .18), (3, .06))); s = at(i * gap); x[s:s + len(y)] += y
        return x * (.1 if kind == 'done' else .05) * v
    raise KeyError(kind)

for i, c in enumerate(json.loads((OUT / 'cues.json').read_text('utf8'))):
    x = sfx(c['kind'], c['v']); s = at(c['t']); 
    if c['kind'] == 'whoosh': s -= at(.12)
    s = max(0, s); x = x[:N - s]; pan = {'tick': .35, 'flip': .5, 'key': .1}.get(c['kind'], 0) * np.sin(i * 2.4)
    mix[s:s + len(x), 0] += x * np.sqrt((1 - pan) / 2) * 1.41; mix[s:s + len(x), 1] += x * np.sqrt((1 + pan) / 2) * 1.41
mix[-at(1.2):] *= np.linspace(1, 0, at(1.2))[:, None]
raw = OUT / 'mix-raw.wav'
with wave.open(str(raw), 'wb') as w: w.setnchannels(2); w.setsampwidth(2); w.setframerate(SR); w.writeframes((np.clip(mix * .8, -1, 1) * 32767).astype('<i2').tobytes())
# 全体を一定の倍率で -16 LUFS にそろえ、頭だけを抑える。
r = subprocess.run(['ffmpeg', '-hide_banner', '-i', str(raw), '-af', 'ebur128', '-f', 'null', '-'], capture_output=True, text=True).stderr
lufs = float(r.rsplit('I:', 1)[1].split()[0]); gain = -16 - lufs
subprocess.run(['ffmpeg', '-v', 'error', '-y', '-i', str(raw), '-af', f'volume={gain}dB,alimiter=limit=0.84:level=false', '-ar', str(SR), str(OUT / 'mix.wav')], check=True)
print('raw LUFS', lufs, 'gain', round(gain, 2), 'peak before', round(float(np.abs(mix).max() * .8), 3))
