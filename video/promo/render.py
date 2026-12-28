"""紹介動画を書き出す。video/.venv の Python で動かす。

    .venv\\Scripts\\python promo\\render.py                 1920x1080 60fps の MP4
    .venv\\Scripts\\python promo\\render.py --uhd           3840x2160
    .venv\\Scripts\\python promo\\render.py --frames 5,12.3 指定した秒の PNG だけ
    .venv\\Scripts\\python promo\\render.py --sheet 0-10    その間を 0.5 秒ごとに並べた 1 枚
"""
import argparse, json, subprocess, sys, time
from pathlib import Path
from timing import END

HERE = Path(__file__).resolve().parent; FPS = 60
ap = argparse.ArgumentParser(); ap.add_argument('--uhd', action='store_true'); ap.add_argument('--frames'); ap.add_argument('--sheet'); ap.add_argument('--step', type=float, default=.5); ap.add_argument('--samples', type=float, default=1., help='重ねる回数の倍率')
ap.add_argument('--out', default=str(HERE.parent / 'output/promo')); ap.add_argument('--workers', type=int, default=4); ap.add_argument('--range', help='秒-秒: その間だけの無音の動画'); ap.add_argument('--part', help='k/n (内部用)'); ap.add_argument('--crf', type=int, default=15)
a = ap.parse_args(); out = Path(a.out); out.mkdir(parents=True, exist_ok=True); W, H = (3840, 2160) if a.uhd else (1920, 1080)


def encode(path, first, last):
    import film, engine
    f = engine.Film(W, H); ff = subprocess.Popen(['ffmpeg', '-v', 'error', '-y', '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-s', f'{W}x{H}', '-r', str(FPS), '-i', '-', '-an', '-vf', 'vflip,scale=in_range=pc:out_range=tv:out_color_matrix=bt709,format=yuv420p', '-c:v', 'libx264', '-preset', 'medium', '-crf', str(a.crf), '-tune', 'film', '-colorspace', 'bt709', '-color_primaries', 'bt709', '-color_trc', 'bt709', '-threads', '5', str(path)], stdin=subprocess.PIPE)
    for i in range(first, last): ff.stdin.write(f.frame(film.scene, i / FPS, max(4, round(film.weight(i / FPS) * a.samples))))
    ff.stdin.close()
    if ff.wait(): raise RuntimeError('ffmpeg')


if a.frames or a.sheet:
    import film, engine
    from PIL import Image
    f = engine.Film(W, H); lo, hi = map(float, a.sheet.split('-')) if a.sheet else (0, 0)
    ts = [float(t) for t in a.frames.split(',')] if a.frames else [lo + k * a.step for k in range(int(round((hi - lo) / a.step)))]; ims = []
    for t in ts:
        im = engine.image(f.frame(film.scene, t, round(film.weight(t) * a.samples)), W, H)
        if a.frames: im.save(out / f'f{t:06.2f}.png')
        else: ims.append(im.resize((640, 360), Image.LANCZOS))
    if ims:
        s = Image.new('RGB', (4 * 644, -(-len(ims) // 4) * 364), '#000'); [s.paste(im, (k % 4 * 644, k // 4 * 364)) for k, im in enumerate(ims)]; s.save(out / f'sheet-{lo:g}.jpg', quality=90)
    sys.exit()
lo, hi = map(float, a.range.split('-')) if a.range else (0, END); first, last = round(lo * FPS), round(hi * FPS); parts = out / ('parts-uhd' if a.uhd else 'parts'); parts.mkdir(exist_ok=True)
if a.part:
    k, n = map(int, a.part.split('/')); step = 60; mine = [x for j, x in enumerate(range(first, last, step)) if j * n // len(range(first, last, step)) == k]; encode(parts / f'part{k:02d}.mp4', mine[0], min(last, mine[-1] + step)); sys.exit()
t0 = time.time(); same = sys.argv[1:]
jobs = [subprocess.Popen([sys.executable, __file__, *same, '--part', f'{k}/{a.workers}']) for k in range(a.workers)]
if not a.range:
    import film; (out / 'cues.json').write_text(json.dumps(film.CUES), 'utf8'); subprocess.run([sys.executable, str(HERE / 'sound.py'), str(out)], check=True)
if any(j.wait() for j in jobs): sys.exit('描画に失敗しました')
(parts / 'list.txt').write_text(''.join(f"file 'part{k:02d}.mp4'\n" for k in range(a.workers))); name = 'Decision-Studio-Promo' + ('-4K' if a.uhd else '') + ('-part' if a.range else '') + '.mp4'
sound = [] if a.range else ['-i', str(out / 'mix.wav'), '-map', '0:v', '-map', '1:a', '-c:a', 'aac', '-b:a', '320k']
subprocess.run(['ffmpeg', '-v', 'error', '-y', '-f', 'concat', '-safe', '0', '-i', str(parts / 'list.txt'), *sound, '-c:v', 'copy', '-movflags', '+faststart', str(out / name)], check=True); print(out / name, f'{time.time() - t0:.0f}s')
