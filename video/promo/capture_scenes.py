"""撮る場面。capture.py の中で実行する (p: ページ、ev: 画面の中で JS を実行、shot: 撮る、BOX: 位置の記録)。

例は「Excel の設計書 30 冊 × 観点 12 項目」。設計書と答えは specs.py が作る。
"""
BOOKS, ANS = specs.books(), specs.answers()
FILES = D / 'specs'
if not FILES.exists(): specs.write(FILES)
PATHS = [str(FILES / b['file']) for b in BOOKS]
MARK = '#askGrid .ask-cell'


def rects(selector):
    return ev("""s => [...document.querySelectorAll(s)].map(e => { const r = e.getBoundingClientRect(), c = e.closest('td'), t = e.closest('tr');
      return { x: r.x, y: r.y, w: r.width, h: r.height, text: e.innerText.trim(), cls: e.className, row: [...t.parentNode.children].indexOf(t), col: [...t.children].indexOf(c) }; })""", selector)
def drop(paths):
    """ホームのドロップ欄に、実際のファイルを置く。"""
    with p.expect_file_chooser() as c: p.locator('#homeDrop').get_by_text('ファイルを選ぶ').first.click()
    c.value.set_files(paths)
def blur(): ev("document.activeElement?.blur()")
def opened():
    """設計書 30 冊を開いた「まとめて質問」。"""
    p.goto('about:blank'); go('#/home', 900); drop(PATHS); p.locator('#homeFileBox').first.wait_for(); p.locator('[data-home=ask]').click(); p.locator('#askChecklist').wait_for(); p.wait_for_timeout(500)
def paste_questions():
    p.locator('#askList textarea').first.evaluate("""(el, text) => {
        const data = new DataTransfer();
        data.setData('text/plain', text);
        el.dispatchEvent(new ClipboardEvent('paste', {clipboardData:data, bubbles:true, cancelable:true}));
    }""", specs.CHECKLIST)
    p.locator('#askList [data-part=question]').nth(11).wait_for()
    blur()
def listed():
    opened(); ev("document.querySelector('#askChecklist').open = true"); paste_questions(); p.locator('[data-act=addList]').click(); p.locator('#askGrid thead th.ask-q').nth(11).wait_for(); blur(); p.wait_for_timeout(500)

if want('home'):
    go('#/home', 900); shot('home', ('drop', '#homeDrop')); drop(PATHS); p.locator('#homeFileBox').first.wait_for(); blur(); shot('home-file', ('drop', '#homeDrop'), ('files', '#homeFileBox'), ('go', '[data-home=ask]'))
if want('list'):
    opened(); blur(); shot('list-0', ('box', '#askChecklist')); ev("document.querySelector('#askChecklist').open = true"); blur(); shot('list-1', ('box', '#askChecklist'), ('text', '#askList textarea[data-part=question]'), ('add', '[data-act=addList]'))
    paste_questions(); shot('list-questions', ('first', '#askList textarea[data-part=question]'))
    p.locator('[data-act=addList]').scroll_into_view_if_needed()
    shot('list-2', ('text', '#askList textarea[data-part=question]'), ('add', '[data-act=addList]')); p.locator('[data-act=addList]').click(); p.locator('#askGrid thead th.ask-q').nth(11).wait_for(); blur(); shot('list-3', ('grid', '#askGrid'), ('run', '[data-act=run]'), ('head', '#askGrid th.ask-q'))
if want('send'):
    listed()
    shot('send', ('box', '.ask-send'), ('facts', '#askSendFacts'), ('ok', '[data-act=run]'))
    BOX['send.rows'] = ev("[...document.querySelectorAll('#askSendFacts dd')].map(e => { const r = e.getBoundingClientRect(); return [r.x, r.y, r.width, r.height]; })")

def stream(first, last):
    ev("t => promo.push([{ type: 'start', data: { total: t } }])", last - first)
    for i in range(first, last): ev("x => promo.push(x)", [dict(type='row', data=dict(row=i, answers=ANS[i]))]); yield i
    ev("n => { promo.push([{ type: 'done', data: { counts: { answered: n, failed: 0 }, stopped: false, elapsedMs: 21000 } }]); promo.end(); }", last - first); p.locator('[data-act=stop]').wait_for(state='detached')
def answered():
    """20 件ためして、残り 10 件。"""
    p.locator('[data-act=run]').click(); p.wait_for_function('!!promo.push'); p.wait_for_timeout(300); yield from stream(0, 20)
    p.wait_for_timeout(400); yield 'mid'; ev('promo.push = null'); p.locator('[data-act=run]').click(); p.wait_for_function('!!promo.push'); p.wait_for_timeout(300); yield from stream(20, 30); p.wait_for_timeout(500)

if want('sheet'):
    # 縦に長い表。答えの札だけを抜いた画面も撮り、動画で札を 1 枚ずつ置けるようにする。
    listed(); p.set_viewport_size(dict(width=1280, height=2900)); p.wait_for_timeout(500)
    head = lambda n: shot(n, wait=60, clip=dict(x=0, y=0, width=1280, height=round(p.locator('#askGrid').bounding_box()['y']) - 2))
    head('sheet-b00')
    for i in answered():
        if i == 'mid': head('sheet-mid'); BOX['sheet-mid.run'] = list(p.locator('[data-act=run]').bounding_box().values())
        else: p.wait_for_timeout(330); head(f'sheet-b{i + 1:02d}')
    head('sheet-end'); box = p.locator('#askGrid').bounding_box(); clip = dict(x=0, y=0, width=1280, height=round(box['y'] + box['height'] + 24)); BOX['sheet.size'] = [1280, clip['height']]
    shot('sheet', ('grid', '#askGrid'), ('sum', '#askSummary'), ('look', '.ask-band .ask-tile.is-warn'), clip=clip); BOX['sheet.cells'] = rects(MARK); p.add_style_tag(content=f'{MARK} {{ visibility: hidden !important; }}'); shot('sheet-bare', clip=clip)
p.set_viewport_size(dict(width=1280, height=720))
if want('find'):
    import re as re_
    listed(); [None for _ in answered()]; ev("handOver.writingAi = async () => ({ engine: 'claude', model: '' })"); ev("document.querySelector('#askSummary').scrollIntoView({ block: 'start' })")
    texts = ev("""async () => (await (await fetch('/api/ask/' + location.hash.split('/').pop())).json()).rows.map(r => r.content)"""); r, c = specs.HERO, specs.HERO_VIEW; said = BOOKS[r]['parts'][specs.VIEWS[c][0]]; at = texts[r].index(said)
    p.route(re_.compile('/api/ask/[^/]+/find$'), lambda q: q.fulfill(json=dict(row=r, question=f'q{c + 1}', passages=[dict(start=at, length=len(said), text=said)], note='再実行することは書かれていますが、どこから始めるかが決まっていません。')))
    p.locator('#askGrid tbody tr').nth(r).locator('.ask-cell').nth(c).click(); shot('cell', ('detail', '#askDetail'), ('find', '#askDetail [data-act=find]')); p.locator('#askDetail [data-act=find]').click(); p.locator('.ask-passages button').first.wait_for()
    ev("document.querySelector('.ask-passages button').scrollIntoView({ block: 'center' })"); BOX['found.lines'] = ev("[...document.querySelector('.ask-passages button').getClientRects()].map(r => [r.x, r.y, r.width, r.height])"); shot('found', ('detail', '#askDetail'))
    p.locator('#askDetail [data-act=close]').click(); p.locator('.ask-band .ask-tile.is-warn').click(); p.wait_for_timeout(300); ev("document.querySelector('#askSummary').scrollIntoView({ block: 'start' })"); shot('look', ('band', '.ask-band'),  ('tile', '.ask-band .ask-tile.is-warn'), ('grid', '#askGrid')); BOX['look.cells'] = rects(MARK)
    r, c = specs.ASK, specs.ASK_VIEW; said2 = BOOKS[r]['parts'][specs.VIEWS[c][0]]; at2 = texts[r].index(said2); p.unroute(re_.compile('/api/ask/[^/]+/find$'))
    p.route('**/find', lambda q: q.fulfill(json=dict(row=r, question=f'q{c + 1}', passages=[dict(start=at2, length=len(said2), text=said2)], note='原則は書かれていますが、例外にする条件がはっきりしません。')))
    p.locator(f'#askGrid tr[data-row="{r}"] .ask-cell').nth(c).click(); p.wait_for_timeout(300); shot('doubt', ('detail', '#askDetail')); p.locator('#askDetail [data-act=find]').click(); p.locator('.ask-passages button').first.wait_for(); shot('doubt-found', ('detail', '#askDetail'), ('passage', '.ask-passages button'))
    p.locator('#askDetail [data-act=close]').click(); p.locator('[data-act=clear]').click(); ev("document.querySelector('#askSummary').scrollIntoView({ block: 'start' })"); blur(); shot('save', ('excel', '[data-act=excel]'))
if want('excel'):
    # 保存されるファイルの中身を見るため、この PC の中の判定 API に本当に答えさせてから書き出す。
    go('#/home', 500); print(ev("""async () => (await fetch('/api/settings/decision-provider', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ provider: 'openai' }) })).status""")); listed(); ev("promo.real = true")
    p.locator('[data-act=run]').click(); p.locator('[data-act=run]').filter(has_text='10').first.wait_for(timeout=30000); p.locator('[data-act=run]').click(); p.locator('.ask-done').wait_for(timeout=30000)
    with p.expect_download() as d: p.locator('[data-act=excel]').click()
    d.value.save_as(D / 'result.xlsx'); import openpyxl; ws = openpyxl.load_workbook(D / 'result.xlsx').active; rows = [['' if x is None else str(x) for x in r] for r in ws.iter_rows(values_only=True)]; print(ws.title, len(rows)); [print(r) for r in rows[:6]]
    # 実画面と書き出し結果の行・列がずれていないか検証する。
    if len(rows) != len(BOOKS) + 1 or rows[0][1:13] != [name for name, _ in specs.VIEWS]:
        raise ValueError('Excel の行数または質問の並びが見本と異なります')
    for book, row in zip(BOOKS, rows[1:]):
        expected = [book['file'], *(book['answers'][name].replace('?', '？') for name, _ in specs.VIEWS)]
        if row[:13] != expected:
            raise ValueError(f"設計書と Excel の回答が一致しません: {book['file']}")
    cols = 'ABCDEFGHIJKLMN'; wide = [210] + [82] * 12 + [92]
    html = '<tr><th></th>' + ''.join(f'<th style="width:{w}px">{c}</th>' for c, w in zip(cols, wide)) + '</tr>' + ''.join(f'<tr><th style="width:34px">{n}</th>' + ''.join(f'<td style="text-align:{"left" if k == 0 else "center"};font-weight:{700 if n == 1 else 400};background:{"#e6eef6" if n == 1 else "#fff"}">{v}</td>' for k, v in enumerate(r)) + '</tr>' for n, r in enumerate(rows, 1))
    p.set_viewport_size(dict(width=1350, height=1000)); p.goto('about:blank'); p.set_content(f"<style>body{{margin:0;font:13px 'Yu Gothic UI',sans-serif;background:#fff;color:#14222d}}h1{{font:700 15px 'Yu Gothic UI';margin:0;padding:13px 18px;background:#1d7a4c;color:#fff}}table{{border-collapse:collapse;table-layout:fixed}}td{{border:1px solid #d5dbe0;height:28px;padding:0 6px;white-space:nowrap;overflow:hidden}}th{{background:#f1f3f5;border:1px solid #d5dbe0;color:#5b6b77;font-weight:400;height:24px}}</style><h1>設計書レビュー結果.xlsx</h1><table>{html}</table>"); p.screenshot(path=OUT / 'excel.png'); print('shot excel')
if want('again'):
    p.set_viewport_size(dict(width=1280, height=720))
    B, box = specs.second(), D / 'inbox/設計書'; shutil.rmtree(box, ignore_errors=True); shutil.rmtree(D / 'history', ignore_errors=True); specs.write(box); q = lambda n: f'q{n + 1}'
    (D / 'profiles/review.decision.json').write_text(json.dumps(dict(id='review', name='設計書レビュー', model='openai:gpt-6-luna', contextKind='text', threshold=.75, warnBand=.15, questions=[dict(kind='boolean', name=q(n), instructions=x, whenTrue=f'「{a}」が書かれている', whenFalse=f'「{a}」の書き方が足りない') for n, (a, x) in enumerate(specs.VIEWS)],
        routes=[dict(id='lack', label='足りない項目あり', color='danger', agentAction='ask_human', description='足りない項目がある: 設計書を直す', condition=dict(any=[dict(question=q(n), operator='lt', value=.3) for n in range(12)])), dict(id='doubt', label='AI が迷った', color='warn', agentAction='ask_human', description='AI が迷った: 内容を見て決める', condition=dict(any=[dict(question=q(n), field='confidence', operator='lt', value=.8) for n in range(12)])), dict(id='ok', label='すべて書かれている', color='success', agentAction='proceed', description='すべて書かれている: このまま進める', condition=dict(isDefault=True))]), ensure_ascii=False), 'utf8')
    (D / 'pipelines/review.pipeline.json').write_text(json.dumps(dict(id='review', name='設計書レビュー', description='フォルダの設計書を読み、12 の観点で確かめます。', profileKey='review', concurrency=8, input=dict(sourceType='folder', folderPath=str(box), searchPattern='*.xlsx', expandStructuredFiles=False, maxRecords=500, maxCharsPerRecord=32000, newOnly=dict(enabled=True)), preprocess=dict(enabled=False), contextKind='text', contextTemplate='{{content}}', postActions=[], tableConfig=dict(pinnedColumns=['in:fileName'], hiddenColumns=[], columnOrder=[])), ensure_ascii=False), 'utf8')
    def once():
        p.locator('[data-use=run]').first.click(); p.wait_for_timeout(400)
        if p.locator('#confirmModalOkBtn').is_visible(): p.locator('#confirmModalOkBtn').click()  # 送る前の確認は 1 回目だけ出る
        p.locator('.use-results h2').wait_for(timeout=60000); p.wait_for_timeout(700); print(p.locator('.use-results h2').inner_text(), '|', p.locator('.use-tiles').inner_text().replace('\n', ' '))
    go('#/use/review', 900); once(); specs.write(box, B); p.goto('about:blank'); go('#/use/review', 1500); shot('again-before', ('run', '[data-use=run]')); once(); shot('again-top'); ev("document.querySelector('.use-results').scrollIntoView({ block: 'start' })"); shot('again', ('head', '.use-results h2'), ('tiles', '.use-tiles'))

if want('pipeline'):
    # 「again」と同じ設計書、判定ルール。実行履歴のない編集用コピーで撮影する。
    model = json.loads((D / 'pipelines/review.pipeline.json').read_text('utf8'))
    model.update(id='review-flow', postActions=[])
    model['input']['folderPath'] = 'inbox/設計書'
    dest = D / 'pipelines/review-flow.pipeline.json'
    def editor():
        dest.write_text(json.dumps(model, ensure_ascii=False), 'utf8')
        p.goto('about:blank')
        go('#/pipeline/review-flow', 1300)
        p.locator('[data-pipe-side=edit]').click()
        p.locator('.pipe-view-switch [data-view=canvas]').click()
        p.wait_for_timeout(450); p.locator('[data-flow-dir=lr]').click()
        p.wait_for_timeout(600)
    p.set_viewport_size(dict(width=1520, height=850))
    editor()
    shot('pipe-start', ('input','#pipeCanvas .pc-step'),('judge','#pipeCanvas .is-accent, #pipeCanvas .is-selected'),('plus','.pc-chip-add'),('lane','.pc-chip'))
    p.locator('#pipeCanvas .pc-step').first.click()
    shot('pipe-input')
    p.locator('#pipeCanvas .pc-chip-main').first.click()
    shot('pipe-route')
    p.locator('#pipeCanvas .pc-chip-add').first.click()
    shot('pipe-add')
    model['postActions'] = [
        dict(id='notify', trigger='route', routeId='lack', actionType='connector', executionMode='batch', enabled=True, requireConfirmation=True, description='記載漏れを担当者に知らせる', connector=dict(id='teams', settings=dict(webhookUrl='TEAMS_URL', title='設計書の確認依頼', message='記載漏れの候補が {{_count}} 件あります。'))),
        dict(id='log', trigger='complete', actionType='connector', executionMode='batch', enabled=True, requireConfirmation=True, description='判定結果を台帳に記録する', connector=dict(id='excel', settings=dict(path=str(D / 'inbox/台帳.xlsx'), sheet='台帳', columns='ファイル名 = {{fileName}}\n判定結果 = {{_routeLabel}}', keyColumn='ファイル名', keyField='fileName')))]
    editor()
    shot('pipe-done', ('teams','[data-node="action:0"]'), ('excel','[data-node="action:1"]'))
    go('#/home', 900)
    p.locator('#homeConsultBtn').click()
    p.locator('#homeAsk').fill('設計書を12項目でチェックして、記載漏れがあれば Teams で知らせたい。')
    ev("document.querySelector('#homeConsult').scrollIntoView({ block: 'center' })")
    blur()
    shot('pipe-ask', ('ask','#homeAsk'))
