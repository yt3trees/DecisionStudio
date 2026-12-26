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
    p.goto('about:blank'); go('#/home', 900); drop(PATHS); p.locator('#homeFiles li').first.wait_for(); p.locator('[data-home=ask]').click(); p.locator('#askChecklist').wait_for(); p.wait_for_timeout(500)
def listed():
    opened(); ev("document.querySelector('#askChecklist').open = true"); p.locator('#askList').fill(specs.CHECKLIST); p.locator('[data-act=addList]').click(); p.locator('#askGrid thead th.ask-q').nth(11).wait_for(); blur(); p.wait_for_timeout(500)

if want('home'):
    go('#/home', 900); shot('home', ('drop', '#homeDrop')); drop(PATHS); p.locator('#homeFiles li').first.wait_for(); blur(); shot('home-file', ('drop', '#homeDrop'), ('files', '#homeFiles'), ('go', '[data-home=ask]'))
if want('list'):
    opened(); blur(); shot('list-0', ('box', '#askChecklist')); ev("document.querySelector('#askChecklist').open = true; document.querySelector('#askList').style.height = '262px'"); blur(); shot('list-1', ('box', '#askChecklist'), ('text', '#askList'), ('add', '[data-act=addList]'))
    p.locator('#askList').fill(specs.CHECKLIST); blur(); shot('list-2', ('text', '#askList'), ('add', '[data-act=addList]')); p.locator('[data-act=addList]').click(); p.locator('#askGrid thead th.ask-q').nth(11).wait_for(); blur(); shot('list-3', ('grid', '#askGrid'), ('run', '[data-act=run]'))
if want('send'):
    listed(); p.locator('[data-act=run]').click(); p.locator('#confirmModalOkBtn').wait_for(); BOX['send.rows'] = ev("[...document.querySelectorAll('.send-facts dd, .send-columns li')].map(e => { const r = e.getBoundingClientRect(); return [r.x, r.y, r.width, r.height]; })"); shot('send', ('box', '#confirmModal .modal-content, #confirmModal > *'), ('facts', '.send-facts'), ('ok', '#confirmModalOkBtn'))

def stream(first, last):
    ev("t => promo.push([{ type: 'start', data: { total: t } }])", last - first)
    for i in range(first, last): ev("x => promo.push(x)", [dict(type='row', data=dict(row=i, answers=ANS[i]))]); yield i
    ev("n => { promo.push([{ type: 'done', data: { counts: { answered: n, failed: 0 }, stopped: false, elapsedMs: 21000 } }]); promo.end(); }", last - first); p.locator('[data-act=stop]').wait_for(state='detached')
def answered():
    """20 件ためして、残り 10 件。"""
    p.locator('[data-act=run]').click(); p.locator('#confirmModalOkBtn').click(); p.wait_for_function('!!promo.push'); p.wait_for_timeout(300); yield from stream(0, 20)
    p.wait_for_timeout(400); yield 'mid'; ev('promo.push = null'); p.locator('[data-act=run]').click(); p.wait_for_function('!!promo.push'); p.wait_for_timeout(300); yield from stream(20, 30); p.wait_for_timeout(500)

if want('sheet'):
    # 縦に長い表。答えの札だけを抜いた画面も撮り、動画で札を 1 枚ずつ置けるようにする。
    listed(); ev("document.querySelector('.ask-main, #askBody')"); p.set_viewport_size(dict(width=1280, height=2900)); p.wait_for_timeout(500)
    head = lambda n: shot(n, wait=60, clip=dict(x=0, y=0, width=1280, height=round(p.locator('#askGrid').bounding_box()['y']) - 2))
    head('sheet-b00')
    for i in answered():
        if i == 'mid': head('sheet-mid'); BOX['sheet-mid.run'] = list(p.locator('[data-act=run]').bounding_box().values())
        else: p.wait_for_timeout(330); head(f'sheet-b{i + 1:02d}')
    head('sheet-end'); box = p.locator('#askGrid').bounding_box(); clip = dict(x=0, y=0, width=1280, height=round(box['y'] + box['height'] + 24)); BOX['sheet.size'] = [1280, clip['height']]
    shot('sheet', ('grid', '#askGrid'), ('sum', '#askSummary'), ('look', '.ask-band .ask-tile.is-warn'), clip=clip); BOX['sheet.cells'] = rects(MARK); p.add_style_tag(content=f'{MARK} {{ visibility: hidden !important; }}'); shot('sheet-bare', clip=clip)
if want('find'):
    import re as re_
    listed(); [None for _ in answered()]; ev("handOver.writingAi = async () => ({ engine: 'claude', model: '' })"); ev("document.querySelector('#askSummary').scrollIntoView({ block: 'start' })")
    texts = ev("""async () => (await (await fetch('/api/ask/' + location.hash.split('/').pop())).json()).rows.map(r => r.content)"""); r, c = specs.HERO, specs.HERO_VIEW; said = BOOKS[r]['parts'][specs.VIEWS[c][0]]; at = texts[r].index(said)
    p.route(re_.compile('/api/ask/[^/]+/find$'), lambda q: q.fulfill(json=dict(row=r, question=f'q{c + 1}', passages=[dict(start=at, length=len(said), text=said)], note='再実行することは書かれていますが、どこから始めるかが決まっていません。')))
    p.locator('#askGrid tbody tr').nth(r).locator('.ask-cell').nth(c).click(); shot('cell', ('detail', '#askDetail'), ('find', '#askDetail [data-act=find]')); p.locator('#askDetail [data-act=find]').click(); p.locator('#askDetail mark').first.wait_for()
    ev("document.querySelector('#askDetail mark').scrollIntoView({ block: 'center' })"); BOX['found.lines'] = ev("[...document.querySelector('#askDetail mark').getClientRects()].map(r => [r.x, r.y, r.width, r.height])"); shot('found', ('detail', '#askDetail'))
    p.locator('#askDetail [data-act=close]').click(); p.locator('.ask-band .ask-tile.is-warn').click(); p.wait_for_timeout(300); ev("document.querySelector('#askSummary').scrollIntoView({ block: 'start' })"); shot('look', ('band', '.ask-band'), ('tile', '.ask-band .ask-tile.is-warn'), ('grid', '#askGrid')); BOX['look.cells'] = rects(MARK)
    r, c = specs.ASK, specs.ASK_VIEW; said2 = BOOKS[r]['parts'][specs.VIEWS[c][0]]; at2 = texts[r].index(said2); p.unroute(re_.compile('/api/ask/[^/]+/find$'))
    p.route('**/find', lambda q: q.fulfill(json=dict(row=r, question=f'q{c + 1}', passages=[dict(start=at2, length=len(said2), text=said2)], note='原則は書かれていますが、例外にする条件がはっきりしません。')))
    p.locator(f'#askGrid tr[data-row="{r}"] .ask-cell').nth(c).click(); p.wait_for_timeout(300); shot('doubt', ('detail', '#askDetail')); p.locator('#askDetail [data-act=find]').click(); p.locator('#askDetail mark').first.wait_for(); ev("document.querySelector('#askDetail [data-act=cellRight]').closest('div').scrollIntoView({ block: 'start' })"); shot('doubt-found', ('detail', '#askDetail'), ('right', '[data-act=cellRight]'), ('wrong', '[data-act=cellWrong]'))
    p.locator('#askDetail [data-act=close]').click(); p.locator('[data-act=clear]').click(); ev("document.querySelector('#askSummary').scrollIntoView({ block: 'start' })"); blur(); shot('save', ('excel', '[data-act=excel]'))
if want('excel'):
    # 保存されるファイルの中身を見るため、この PC の中の判定 API に本当に答えさせてから書き出す。
    go('#/home', 500); print(ev("""async () => (await fetch('/api/settings/decision-provider', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ provider: 'openai' }) })).status""")); listed(); ev("promo.real = true")
    p.locator('[data-act=run]').click(); p.locator('#confirmModalOkBtn').click(); p.get_by_text('残り 10 件').first.wait_for(timeout=30000); p.locator('[data-act=run]').click(); p.locator('.ask-done').wait_for(timeout=30000)
    with p.expect_download() as d: p.locator('[data-act=excel]').click()
    d.value.save_as(D / 'result.xlsx'); import openpyxl; ws = openpyxl.load_workbook(D / 'result.xlsx').active; rows = [['' if x is None else str(x) for x in r] for r in ws.iter_rows(values_only=True)]; print(ws.title, len(rows)); [print(r) for r in rows[:6]]
    cols = 'ABCDEFGHIJKLMN'; wide = [210] + [82] * 12 + [92]
    html = '<tr><th></th>' + ''.join(f'<th style="width:{w}px">{c}</th>' for c, w in zip(cols, wide)) + '</tr>' + ''.join(f'<tr><th style="width:34px">{n}</th>' + ''.join(f'<td style="text-align:{"left" if k == 0 else "center"};font-weight:{700 if n == 1 else 400};background:{"#e6eef6" if n == 1 else "#fff"}">{v}</td>' for k, v in enumerate(r)) + '</tr>' for n, r in enumerate(rows, 1))
    p.set_viewport_size(dict(width=1350, height=1000)); p.goto('about:blank'); p.set_content(f"<style>body{{margin:0;font:13px 'Yu Gothic UI',sans-serif;background:#fff;color:#14222d}}h1{{font:700 15px 'Yu Gothic UI';margin:0;padding:13px 18px;background:#1d7a4c;color:#fff}}table{{border-collapse:collapse;table-layout:fixed}}td{{border:1px solid #d5dbe0;height:28px;padding:0 6px;white-space:nowrap;overflow:hidden}}th{{background:#f1f3f5;border:1px solid #d5dbe0;color:#5b6b77;font-weight:400;height:24px}}</style><h1>設計書レビュー結果.xlsx</h1><table>{html}</table>"); p.screenshot(path=OUT / 'excel.png'); print('shot excel')
if want('again'):
    B, box = specs.second(), D / 'inbox/設計書'; shutil.rmtree(box, ignore_errors=True); shutil.rmtree(D / 'history', ignore_errors=True); specs.write(box); q = lambda n: f'q{n + 1}'
    (D / 'profiles/review.decision.json').write_text(json.dumps(dict(id='review', name='設計書レビュー', model='openai:gpt-6-luna', contextKind='text', threshold=.75, warnBand=.15, questions=[dict(kind='boolean', name=q(n), instructions=x, whenTrue=f'「{a}」が書かれている', whenFalse=f'「{a}」の書き方が足りない') for n, (a, x) in enumerate(specs.VIEWS)],
        routes=[dict(id='lack', label='足りない項目あり', color='danger', agentAction='ask_human', description='足りない項目がある: 設計書を直す', condition=dict(any=[dict(question=q(n), operator='lt', value=.3) for n in range(12)])), dict(id='doubt', label='AI が迷った', color='warn', agentAction='ask_human', description='AI が迷った: 内容を見て決める', condition=dict(any=[dict(question=q(n), field='confidence', operator='lt', value=.8) for n in range(12)])), dict(id='ok', label='すべて書かれている', color='success', agentAction='proceed', description='すべて書かれている: このまま進める', condition=dict(isDefault=True))]), ensure_ascii=False), 'utf8')
    (D / 'pipelines/review.pipeline.json').write_text(json.dumps(dict(id='review', name='設計書レビュー', description='フォルダの設計書を読み、12 の観点で確かめます。', profileKey='review', concurrency=8, input=dict(sourceType='folder', folderPath=str(box), searchPattern='*.xlsx', expandStructuredFiles=False, maxRecords=500, maxCharsPerRecord=32000, newOnly=dict(enabled=True)), preprocess=dict(enabled=False), contextKind='text', contextTemplate='{{content}}', postActions=[], tableConfig=dict(pinnedColumns=['in:fileName'], hiddenColumns=[], columnOrder=[])), ensure_ascii=False), 'utf8')
    def once():
        p.locator('[data-use=run]').first.click(); p.wait_for_timeout(400)
        if p.locator('#confirmModalOkBtn').is_visible(): p.locator('#confirmModalOkBtn').click()  # 送る前の確認は 1 回目だけ出る
        p.locator('.use-results h2').wait_for(timeout=60000); p.wait_for_timeout(700); print(p.locator('.use-results h2').inner_text(), '|', p.locator('.use-tiles').inner_text().replace('\n', ' '))
    go('#/use/review', 900); once(); specs.write(box, B); p.goto('about:blank'); go('#/use/review', 1500); shot('again-before', ('run', '[data-use=run]')); once(); shot('again-top'); ev("document.querySelector('.use-results').scrollIntoView({ block: 'start' })"); shot('again', ('head', '.use-results h2'), ('tiles', '.use-tiles'))

if want('custom'):
    # 判定のしかたと流れを細かく作れることを見せる例。設計書とは別の業務にする
    box = D / 'inbox/障害票'; shutil.rmtree(box, ignore_errors=True); box.mkdir(parents=True)
    for n, x in enumerate(['朝 8 時から在庫照会の画面が開かない。倉庫の出荷作業が止まっている。', '帳票の右端の罫線が、印刷すると少し欠けることがある。', 'たまに遅い気がする。']): (box / f'T-{n + 201}.txt').write_text(x, 'utf8')
    (D / 'profiles/incident.decision.json').write_text(json.dumps(dict(id='incident', name='障害票の振り分け', description='障害票を読み、連絡先と急ぎ具合を決める', contextKind='text', threshold=.8, warnBand=.2, primaryQuestion='業務停止', questions=[
        dict(kind='boolean', name='業務停止', instructions='業務が止まっていますか？', whenTrue='業務が止まっている', whenFalse='業務は続けられる'),
        dict(kind='choice', name='担当', instructions='担当はどこですか？', options=[dict(value=v, description=d) for v, d in (('販売', '受注、出荷、売上'), ('在庫', '入庫、出庫、棚卸'), ('会計', '請求、入金、締め'), ('共通', '権限、帳票、画面'))]),
        dict(kind='score', name='急ぎ', instructions='どのくらい急ぎますか？', levels=[dict(label='低い', description='次の改修でよい'), dict(label='ふつう', description='今週中に直す'), dict(label='高い', description='今日中に直す')])],
        routes=[dict(id='call', label='すぐに連絡', color='danger', agentAction='ask_human', description='業務が止まっている: 担当へすぐに連絡する', condition=dict(any=[dict(question='業務停止', operator='gte', useProfileThreshold=True), dict(question='急ぎ', operator='gte', value=2.5)])),
                dict(id='human', label='人が確かめる', color='warn', agentAction='ask_human', description='AI が迷った: 内容を見て決める', condition=dict(any=[dict(question='業務停止', field='confidence', operator='lt', value=.8), dict(question='担当', field='confidence', operator='lt', value=.7)])),
                dict(id='queue', label='担当の受付箱へ', color='success', agentAction='proceed', description='急がない: 担当の受付箱に入れる', condition=dict(isDefault=True))]), ensure_ascii=False), 'utf8')
    (D / 'profiles/incident.tests.json').write_text(json.dumps(dict(profileId='incident', cases=[dict(id='TC-01', name='出荷が止まっている', contextKind='text', contextText='朝 8 時から在庫照会の画面が開かない。倉庫の出荷作業が止まっている。', expectedRoute='call', mockAnswers=[dict(kind='boolean', name='業務停止', probability=.96), dict(kind='choice', name='担当', value='在庫', confidence=.93, probabilities={'販売': .04, '在庫': .93, '会計': .01, '共通': .02}), dict(kind='score', name='急ぎ', level='高い', score=2.9, confidence=.92)])]), ensure_ascii=False), 'utf8')
    import openpyxl; wb = openpyxl.Workbook(); wb.active.title = '台帳'; wb.active.append(['票番号', '担当', '急ぎ', '行き先']); wb.save(D / 'inbox/台帳.xlsx')
    (D / 'pipelines/incident.pipeline.json').write_text(json.dumps(dict(id='incident', name='障害票の振り分け', description='届いた障害票を担当と急ぎ具合で分けます。', profileKey='incident', concurrency=4, input=dict(sourceType='folder', folderPath=str(box), searchPattern='*.txt', maxRecords=500, maxCharsPerRecord=32000), stepNotes=dict(preprocess='過去の同じ障害の件数は、プログラムで数える'),
        preprocess=dict(enabled=True, engine='python', script='import json, os\n# 過去の同じ障害を数える\n', timeoutSec=60), contextKind='text', contextTemplate='{{content}}',
        postActions=[dict(id='notify', trigger='route', routeId='call', actionType='connector', executionMode='batch', enabled=True, requireConfirmation=True, description='担当の Teams に知らせる', connector=dict(id='teams', settings=dict(webhookUrl='TEAMS_URL', title='至急の障害票', message='{{_count}} 件'))),
                     dict(id='log', trigger='complete', actionType='connector', executionMode='batch', enabled=True, requireConfirmation=True, description='Excel の台帳に書き込む', connector=dict(id='excel', settings=dict(path=str(D / 'inbox/台帳.xlsx'), sheet='台帳', columns='担当 = {{_answer.担当}}\n急ぎ = {{_answer.急ぎ}}\n行き先 = {{_routeLabel}}', keyColumn='票番号', keyField='name')))]), ensure_ascii=False), 'utf8')
    go('#/profile/incident', 1500); p.get_by_text('テストを実行').first.click(); p.wait_for_timeout(1500); shot('rule')
    ev("localStorage.setItem('ds.pipeFace', JSON.stringify({ incident: 'edit' }))"); go('#/pipeline/incident', 1800); p.get_by_text('フロー', exact=True).last.click(); p.wait_for_timeout(500); p.get_by_text('横', exact=True).last.click(); p.wait_for_timeout(500)
    shot('flow')
    go('#/home', 900); p.locator('#homeConsultBtn').click(); p.wait_for_timeout(600); ev("document.querySelector('#homeConsult').scrollIntoView({ block: 'center' })"); blur(); shot('consult', ('text', '#homeAsk'), ('go', '[data-home=start], #homeConsult .btn-primary')); p.locator('#homeAsk').fill('障害票を、担当と急ぎで分けたい。\n業務が止まるものは、すぐ Teams に知らせて。'); blur(); shot('consult-text')
