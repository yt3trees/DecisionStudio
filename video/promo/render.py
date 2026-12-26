"""紹介動画を書き出す。

    python video/promo/render.py                 1920x1080 60fps の MP4
    python video/promo/render.py --uhd           3840x2160
    python video/promo/render.py --frames 5,12.3 指定した秒の PNG だけ
"""
import argparse, json, subprocess, sys, tempfile
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path
from playwright.sync_api import sync_playwright

HERE = Path(__file__).resolve().parent
FPS = 60


def page(pw, scale):
    b = pw.chromium.launch(args=['--allow-file-access-from-files', '--force-color-profile=srgb'])
    p = b.new_page(viewport=dict(width=1920, height=1080), device_scale_factor=scale)
    p.on('pageerror', lambda e: print('pageerror', e, file=sys.stderr))
    p.goto((HERE / 'index.html').as_uri()); p.evaluate('FILM.ready.then(() => 1)')
    return b, p


def part(job):
    n, first, last, scale, folder, preset = job
    out = Path(folder) / f'part{n:02d}.mp4'
    with sync_playwright() as pw:
        b, p = page(pw, scale)
        ff = subprocess.Popen(['ffmpeg', '-v', 'error', '-y', '-f', 'image2pipe', '-c:v', 'mjpeg', '-framerate', str(FPS), '-i', '-', '-an', '-c:v', 'libx264', '-preset', preset, '-crf', '16',
                               '-vf', 'scale=in_range=pc:out_range=tv:out_color_matrix=bt709,format=yuv420p', '-colorspace', 'bt709', '-color_primaries', 'bt709', '-color_trc', 'bt709', '-threads', '3', str(out)], stdin=subprocess.PIPE)
        for i in range(first, last):
            p.evaluate('t => renderFrame(t)', i / FPS)
            ff.stdin.write(p.screenshot(type='jpeg', quality=96))
        ff.stdin.close()
        if ff.wait(): raise RuntimeError('ffmpeg')
        b.close()
    return str(out)


if __name__ == '__main__':
    ap = argparse.ArgumentParser(); ap.add_argument('--uhd', action='store_true'); ap.add_argument('--frames'); ap.add_argument('--out', default=str(HERE.parent / 'output/promo'))
    ap.add_argument('--workers', type=int, default=6); ap.add_argument('--range', help='秒-秒: その間だけの無音の動画'); ap.add_argument('--part', help='k/n: n 分割の k 番目だけを描く'); ap.add_argument('--join', action='store_true')
    a = ap.parse_args(); out = Path(a.out); out.mkdir(parents=True, exist_ok=True); scale = 2 if a.uhd else 1
    if a.frames:
        with sync_playwright() as pw:
            b, p = page(pw, scale)
            for t in a.frames.split(','):
                p.evaluate('t => renderFrame(t)', float(t)); p.screenshot(path=out / f'f{float(t):06.2f}.png')
            b.close()
        sys.exit()
    with sync_playwright() as pw:
        b, p = page(pw, 1); end = p.evaluate('FILM.end'); (out / 'cues.json').write_text(json.dumps(p.evaluate('CUES')), 'utf8'); b.close()
    if not a.range: subprocess.run([sys.executable, str(HERE / 'sound.py'), str(out)], check=True)
    lo, hi = (float(x) for x in a.range.split('-')) if a.range else (0, end)
    first, last = round(lo * FPS), round(hi * FPS)
    n = a.workers * 3; cut = [first + (last - first) * i // n for i in range(n + 1)]
    folder = out / ('parts-uhd' if a.uhd else 'parts'); folder.mkdir(exist_ok=True)
    jobs = [(i, cut[i], cut[i + 1], scale, str(folder), 'medium') for i in range(n)]
    if a.part: k, m = map(int, a.part.split('/')); jobs = jobs[(k - 1) * n // m:k * n // m]
    if not a.join:
        with ProcessPoolExecutor(a.workers) as pool: list(pool.map(part, jobs))
    if a.part: sys.exit()
    (folder / 'list.txt').write_text(''.join(f"file 'part{i:02d}.mp4'\n" for i in range(n)))
    name = 'Decision-Studio-Promo' + ('-4K' if a.uhd else '') + '.mp4'
    sound = [] if a.range else ['-i', str(out / 'mix.wav'), '-map', '0:v', '-map', '1:a', '-c:a', 'aac', '-b:a', '256k']
    subprocess.run(['ffmpeg', '-v', 'error', '-y', '-f', 'concat', '-safe', '0', '-i', str(folder / 'list.txt'), *sound, '-c:v', 'copy', '-movflags', '+faststart', str(out / name)], check=True)
    print(out / name)
