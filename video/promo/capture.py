"""紹介動画に使う実画面を撮る。本物のアプリを、見本データだけの作業フォルダで動かす。

    python video/promo/capture.py --app <Decision.Web.exe> --data <作業フォルダ> [--only home,list,...]

AI は呼ばない。答えは specs.py が設計書の中身に合わせて作り、画面にはアプリ自身の描画を使う。
"""
import argparse, csv, json, os, re, shutil, subprocess, threading, time, urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from datetime import datetime, timedelta
from pathlib import Path
from playwright.sync_api import sync_playwright
import specs

HERE = Path(__file__).resolve().parent
ap = argparse.ArgumentParser()
ap.add_argument('--app', required=True); ap.add_argument('--data', required=True); ap.add_argument('--only', default='')
ap.add_argument('--port', type=int, default=52190)
ap.add_argument('--theme', choices=['light', 'dark'], default='light')
ap.add_argument('--out', default=str(HERE / 'shots'))
a = ap.parse_args()
D, OUT, URL = Path(a.data).resolve(), Path(a.out), f'http://127.0.0.1:{a.port}'
OUT.mkdir(exist_ok=True, parents=True)
only = set(filter(None, a.only.split(',')))
want = lambda n: not only or n in only
BOX = {}

args = dict(ProfilesDir=D / 'profiles', PipelinesDir=D / 'pipelines', SettingsFile=D / 'settings.json', HistoryFile=D / 'history/history.jsonl',
            PipelineRunsDir=D / 'history/pipeline-runs', ChatDir=D / 'history/chat', GuardHome=D / 'home', GuardCli=D / 'Decision.Cli.exe')
class Judge(BaseHTTPRequestHandler):
    """判定 API の代わり。この PC の中だけで、本文の言葉から決まった答えを返す。"""
    protocol_version = 'HTTP/1.1'
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        data = json.dumps(dict(answers=specs.judge(json.dumps(body['input'], ensure_ascii=False), body['questions'])), ensure_ascii=False).encode()
        self.send_response(200); self.send_header('Content-Type', 'application/json'); self.send_header('Content-Length', str(len(data))); self.end_headers(); self.wfile.write(data)
    def log_message(self, *_): pass
ThreadingHTTPServer.request_queue_size = 256
judge = ThreadingHTTPServer(('127.0.0.1', 0), Judge); threading.Thread(target=judge.serve_forever, daemon=True).start()
env = {**os.environ, 'OPENAI_API_KEY': 'local', 'OPENAI_BASE_URL': f'http://127.0.0.1:{judge.server_port}/v1'}

proc = subprocess.Popen([str(Path(a.app).resolve()), '--urls', URL, *[f'--{k}={v}' for k, v in args.items()]], cwd=Path(a.app).resolve().parents[3] if (Path(a.app).resolve().parents[3] / 'wwwroot').exists() else HERE.parents[1] / 'src/Decision.Web',
                        stdout=open(D / 'web.log', 'w'), stderr=subprocess.STDOUT, env=env)
for _ in range(80):
    try: urllib.request.urlopen(URL, timeout=1); break
    except Exception: time.sleep(.25)

# 答えは画面の中から 1 行ずつ流す。止めた瞬間を撮れるように、送る量はこちらで決める。
STREAM = """(() => {
  const real = window.fetch; window.promo = {};
  window.fetch = (url, o) => {
    if (promo.real || !/\\/api\\/ask\\/[^/]+\\/run-stream$/.test(String(url))) return real(url, o);
    const enc = new TextEncoder();
    return Promise.resolve(new Response(new ReadableStream({ start(c) {
      promo.push = lines => c.enqueue(enc.encode(lines.map(x => JSON.stringify(x)).join('\\n') + '\\n'));
      promo.end = () => c.close();
    } }), { headers: { 'Content-Type': 'application/x-ndjson' } }));
  };
})()"""

try:
    with sync_playwright() as pw:
        b = pw.chromium.launch()
        ctx = b.new_context(viewport=dict(width=1280, height=720), device_scale_factor=3, locale='ja-JP', color_scheme=a.theme)
        ctx.add_init_script("if (location.protocol === 'http:') { localStorage.setItem('decision.tourSeen','done');localStorage.setItem('decision.sidebarCollapsed','1'); }" + STREAM)
        p = ctx.new_page(); p.set_default_timeout(8000)
        p.on('pageerror', lambda e: print('pageerror', str(e)[:200]))
        # 外へは出さない。文章を書く AI の一覧は「ない」と答える。
        p.route('**/*', lambda r: r.continue_() if r.request.url.startswith((URL, 'blob:', 'data:')) else r.abort())
        p.route(re.compile('/api/chat/(backends|models)'), lambda r: r.fulfill(json=[]))
        ev = p.evaluate

        def shot(name, *boxes, wait=350, clip=None):
            """画面を撮り、動画で寄る場所の位置も残す。"""
            p.mouse.move(2, p.viewport_size['height'] - 2)  # 行の色が変わらないよう、カーソルを外す
            p.wait_for_timeout(wait)
            ev("""root => { document.querySelectorAll('.toast,#toast').forEach(e => e.style.visibility = 'hidden');
              const w = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
              while (w.nextNode()) if (w.currentNode.data.includes(root)) w.currentNode.data = w.currentNode.data.replaceAll(root, 'C:\\\\work'); }""", str(D))
            p.screenshot(path=OUT / f'{name}.png', animations='disabled', **(dict(clip=clip) if clip else {}))
            for key, sel in boxes:
                r = p.locator(sel).first.bounding_box()
                BOX[f'{name}.{key}'] = [round(r[k], 1) for k in ('x', 'y', 'width', 'height')] if r else None
            print('shot', name)

        def go(h, wait=700):
            p.goto(URL + '/' + h); p.wait_for_function("typeof state !== 'undefined' && !document.querySelector('.loading-overlay:not(.hidden)')"); p.wait_for_timeout(wait)

        try: exec((HERE / 'capture_scenes.py').read_text('utf8'))
        except Exception: p.screenshot(path=D / 'failed.png'); raise
        b.close()
finally:
    proc.terminate(); proc.wait()
    if 'pipe-ask.ask' in BOX:
        flow_boxes = {k: BOX.pop(k) for k in list(BOX) if k.startswith('pipe-')}
        (OUT / 'pipe-boxes.json').write_text(json.dumps(flow_boxes, ensure_ascii=False, indent=0), 'utf8')
    f = OUT / f'boxes-{a.port}.json'
    old = json.loads(f.read_text('utf8')) if f.exists() else {}
    f.write_text(json.dumps({**old, **BOX}, ensure_ascii=False, indent=0), 'utf8')
