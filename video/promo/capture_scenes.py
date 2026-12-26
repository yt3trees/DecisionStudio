Q = answers.VOICE_QUESTIONS
TOP = "(() => { const w = document.querySelector('.workspace'); w.style.scrollBehavior = 'auto'; w.scrollTop += document.querySelector('#askRun').getBoundingClientRect().top - 62; })()"
NAME = 'お客様の声.csv'
import csv, io


def fill(rows, ans, total, first, steps, prefix, *boxes):
    """答えを first 件まで 1 件ずつ、その後は steps の件数まで進めながら撮る。"""
    done = 0
    ev("t => promo.push([{ type: 'start', data: { total: t } }])", total)
    for n, upto in enumerate([*range(1, first + 1), *steps]):
        ev("x => promo.push(x)", [dict(type='row', data=dict(row=i, answers=ans[i])) for i in range(done, upto)])
        done = upto
        p.wait_for_timeout(330); ev(TOP)
        shot(f'{prefix}{n:02d}', *(boxes if n == 0 else ()), wait=60)
    ev("n => { promo.push([{ type: 'done', data: { counts: { answered: n, failed: 0 }, stopped: false, elapsedMs: 118000 } }]); promo.end(); }", total)


def rects(selector):
    return ev("""s => [...document.querySelectorAll(s)].map(e => { const r = e.getBoundingClientRect(), c = e.closest('td'), t = e.closest('tr');
      return { x: r.x, y: r.y, w: r.width, h: r.height, text: e.innerText.trim(), cls: e.className, row: [...t.parentNode.children].indexOf(t), col: [...t.children].indexOf(c) }; })""", selector)


if want('ask'):
    rows, ans = answers.voices()
    buf = io.StringIO(); w = csv.writer(buf); w.writerow(['番号', '店舗', '本文'])
    for r in rows: w.writerow([r['番号'], r['店舗'], r['本文']])
    give = "([n, t]) => { const f = new File([t], n); const d = new DataTransfer(); d.items.add(f); document.querySelector('#homeDrop').dispatchEvent(new DragEvent('drop', { bubbles: true, cancelable: true, dataTransfer: d })); }"
    p.route('**/api/ask/draft', lambda r: r.fulfill(json=dict(question=next(q for q in Q if q['instructions'] == r.request.post_data_json['text']), drafted=True, needsMath=False)))
    go('#/home', 900); shot('home', ('drop', '#homeDrop'))
    ev(give, [NAME, '﻿' + buf.getvalue()])
    p.locator('#homeFiles li').wait_for(); shot('home-file', ('drop', '#homeDrop'), ('q', '#homeQuestions'))
    whole = '\n'.join(q['instructions'] for q in Q)
    for n in range(1, len(whole) + 1):  # 1 文字ずつ
        p.locator('#homeQuestions').fill(whole[:n])
        if not whole[:n].endswith('\n'): shot(f'home-t{n:02d}', wait=40)
    for i in range(1, 4):
        p.locator('#homeQuestions').fill('\n'.join(q['instructions'] for q in Q[:i])); shot(f'home-q{i}', ('q', '#homeQuestions'), ('go', '[data-home=ask]'))
    p.locator('[data-home=ask]').click()
    p.set_viewport_size(dict(width=1040, height=640))
    p.locator('#askGrid thead th.ask-q .ask-menu').nth(2).wait_for(); ev("document.activeElement?.blur()"); ev(TOP)
    shot('ask-ready', ('run', '[data-act=run]'), ('grid', '#askGrid'), *[(f'c{i}', f'#askGrid thead th.ask-q >> nth={i-1}') for i in (1, 2, 3)])
    p.locator('[data-act=run]').click(); p.locator('#confirmModalOkBtn').wait_for(); shot('ask-confirm', ('box', '#confirmModal .modal-content, #confirmModal > *'))
    p.locator('#confirmModalOkBtn').click(); p.wait_for_function('!!promo.push'); p.wait_for_timeout(300)
    steps = [16, 30, 50, 80, 120, 170, 230, 290, 350, 410, 470, 530, 590, 650, 710, 770, 820, 870, 910, 945, 970, 988, 1000]
    ev(TOP)
    fill(rows, ans, 1000, 8, steps, 'ask-run', ('grid', '#askGrid'), ('bar', '#askRun'))
    p.locator('.ask-done').wait_for(); ev(TOP); shot('ask-done', ('band', '.ask-band'), ('look', '.ask-band .ask-tile'), ('sum', '#askSummary'), ('grid', '#askGrid'))
    p.locator('.ask-band .ask-tile').click(); p.wait_for_timeout(200); ev(TOP); shot('ask-look', ('band', '.ask-band'), ('grid', '#askGrid')); BOX['ask-look.chips'] = rects('#askGrid .ask-chip.is-warn')
    p.locator('#askGrid tbody tr').nth(2).click(); shot('ask-look-open', ('detail', '#askDetail'))

if want('contract'):
    names, ans = answers.contracts()
    go('#/home', 900); p.locator('#homeWorkSampleList [data-id=contract]').click()
    p.locator('#askGrid .ask-matrix thead th.ask-q').nth(11).wait_for(); ev("document.activeElement?.blur()")
    ev("handOver.writingAi = async () => ({ engine: 'claude', model: '' })")
    texts = ev("""async () => (await (await fetch('/api/ask/' + location.hash.split('/').pop())).json()).rows.map(r => r.content)""")
    ev(TOP)
    shot('con-ready', ('grid', '#askGrid'), ('run', '[data-act=run]'))
    p.locator('[data-act=run]').click(); p.locator('#confirmModalOkBtn').click(); p.wait_for_function('!!promo.push'); p.wait_for_timeout(300)
    fill(names, ans, 30, 12, [16, 20, 25, 30], 'con-run', ('grid', '#askGrid'))
    p.locator('.ask-done').wait_for(); ev(TOP); shot('con-done', ('grid', '#askGrid'), ('sum', '#askSummary'), *[(f'r{r}', f'#askGrid tbody tr >> nth={r}') for r in range(0, 12)])
    row = 2; text = texts[row]
    at = next(m for m in re.finditer(r'ただし、賠償額は[^。\n]*。', text))
    print('passage:', at.group(0))
    p.route(re.compile('/api/ask/[^/]+/find$'), lambda r: r.fulfill(json=dict(row=row, question='q6', passages=[dict(start=at.start(), length=len(at.group(0)), text=at.group(0))], note='賠償額の上限が、委託料 1 か月分と低く定められています。')))
    p.locator('#askGrid tbody tr').nth(row).locator('.ask-cell').nth(5).click(); shot('con-cell', ('detail', '#askDetail'), ('find', '#askDetail [data-act=find]'), ('cell', '.ask-cell.is-open'))
    p.locator('#askDetail [data-act=find]').click(); p.locator('#askDetail mark').first.wait_for()
    ev("document.querySelector('#askDetail mark').scrollIntoView({ block: 'center' })"); BOX['con-found.lines'] = ev("[...document.querySelector('#askDetail mark').getClientRects()].map(r => [r.x, r.y, r.width, r.height])"); shot('con-found', ('detail', '#askDetail'), ('mark', '#askDetail mark'), ('cell', '.ask-cell.is-open'))

if want('learn'):
    go('#/learn', 900); p.locator('[data-learn=sample]').click(); p.locator('[data-learn=byHand]').click()
    hints = p.locator('[data-edit=hint]'); hints.nth(2).wait_for()
    tips = {'すぐ対応': '業務が止まっている。今日中の期限がある', '通常対応': '使い方の質問や、急がない依頼', '返信不要': 'お礼や受け取りの報告、自動の連絡'}
    for i in range(3):
        label = next((k for k in tips if k in (hints.nth(i).evaluate("e => e.closest('li,div,section').innerText + (e.getAttribute('aria-label') || '')") or '')), list(tips)[i])
        hints.nth(i).fill(tips[label])
    shot('learn-rules'); p.locator('[data-learn=next]').click(); p.wait_for_timeout(500)
    id = ev("location.hash.split('/').pop()"); f = D / 'history/learn' / id / 'work.json'
    work = json.loads(f.read_text('utf8')); rows = json.loads((f.parent / 'rows.json').read_text('utf8'))['rows']
    work['answers'] = {str(k): v for k, v in answers.decisions(rows, work['test']).items()}
    f.write_text(json.dumps(work, ensure_ascii=False), 'utf8')
    p.reload(); p.locator('#learnSlider').wait_for(); p.wait_for_timeout(600)
    ev("document.querySelector('#learnSlider').closest('section').scrollIntoView({ block: 'start' }); document.activeElement?.blur()")
    top = int(p.locator('#learnSlider').get_attribute('max')); rec = ev("(() => { document.querySelector('#learnRecommended').click(); return +document.querySelector('#learnSlider').value; })()")
    print('slider', top, 'recommended', rec)
    path = [round(rec * k / 14) for k in range(15)]
    for n, v in enumerate(path):
        ev("v => { const s = document.querySelector('#learnSlider'); s.value = v; s.dispatchEvent(new Event('input', { bubbles: true })); }", v)
        shot(f'learn-s{n:02d}', *([('slider', '#learnSlider'), ('card', '#learnSlider >> xpath=ancestor::section[1]')] if n in (0, 14) else []), wait=120)
        BOX[f'learn-s{n:02d}.count'] = ev("(() => { const m = document.querySelector('#learnSlider').closest('section').innerText.match(/任せて同じ\\s*(\\d+)[^\\d]+(\\d+)[^\\d]+(\\d+)/); return m ? m.slice(1).map(Number) : null; })()")
        BOX[f'learn-s{n:02d}.at'] = [v / top]

if want('new'):
    src = list(csv.DictReader(open(D / 'samples/inquiries/inbox/inquiries.csv', encoding='utf-8-sig')))
    box = D / 'inbox/問い合わせ'; box.mkdir(parents=True, exist_ok=True)
    def write(n):
        with open(box / '問い合わせ.csv', 'w', encoding='utf-8-sig', newline='') as h:
            w = csv.DictWriter(h, ['受付番号', '件名', '本文']); w.writeheader(); [w.writerow({k: r[k] for k in w.fieldnames}) for r in src[:n]]
    write(559)
    colors = ['info', 'purple', 'success', 'info', 'purple']
    (D / 'profiles/promo.decision.json').write_text(json.dumps(dict(id='promo', name='問い合わせの仕分け', model='openai:gpt-6-luna', contextKind='text', threshold=.75, warnBand=.15,
        questions=[dict(kind='choice', name='team', instructions='どの担当に回しますか?', options=[dict(value=t, description=t + 'の担当') for t in answers.TEAMS])],
        routes=[dict(id='look', label='あなたが確認', color='warn', agentAction='ask_human', description='AI が迷った: 行き先を選ぶ', condition=dict(question='team', field='confidence', operator='lt', value=.8))]
             + [dict(id=f't{i}', label=t + 'へ', color=c, agentAction='proceed', description=t + 'の話: 担当に回す', condition=dict(question='team', operator='eq', stringValue=t)) for i, (t, c) in enumerate(zip(answers.TEAMS, colors))]
             + [dict(id='other', label='その他', color='info', agentAction='proceed', condition=dict(isDefault=True))]), ensure_ascii=False), 'utf8')
    (D / 'pipelines/promo.pipeline.json').write_text(json.dumps(dict(id='promo', name='問い合わせの仕分け', description='毎朝届く問い合わせを読み、担当ごとに分けます。', profileKey='promo', concurrency=8,
        input=dict(sourceType='folder', folderPath=str(box), searchPattern='*.csv', expandStructuredFiles=True, maxRecords=5000, maxCharsPerRecord=32000, newOnly=dict(enabled=True, keyField='受付番号')),
        preprocess=dict(enabled=False), contextKind='text', contextTemplate='{{件名}}\n{{本文}}', postActions=[], tableConfig=dict(pinnedColumns=['in:件名'], hiddenColumns=[], columnOrder=[]),
        schedule=dict(enabled=False, intervalMinutes=1440, mode='live')), ensure_ascii=False), 'utf8')
    go('#/use/promo', 900); p.locator('[data-use=run]').first.click(); p.locator('#confirmModalOkBtn').click(); p.locator('.use-results h2').wait_for(timeout=40000); p.wait_for_timeout(500)
    write(600)
    now = datetime.now(); past = [36, 9, 7, 58, 44, 39, 41]; seen = [4, 0, 1, 6, 3, 2, 3]
    p.route(re.compile('/api/pipelines/new-only/'), lambda r: r.fulfill(json=dict(enabled=True, remembered=559, lastRunAt=(now - timedelta(days=1)).strftime('%Y-%m-%dT08:00:00+09:00'), rulesChanged=False, maxRecords=5000,
        days=[dict(date=(now - timedelta(days=6 - i)).strftime('%Y-%m-%d'), arrived=past[i], seen=seen[i]) for i in range(7)])))
    go('#/use/promo', 1200); shot('new-before', ('run', '[data-use=run]'))
    p.locator('[data-use=run]').first.click(); p.locator('#confirmModalOkBtn').click(); p.locator('.use-results h2').wait_for(timeout=40000); p.wait_for_timeout(700)
    print(p.locator('.use-results h2').inner_text(), '|', p.locator('.use-tiles').inner_text().replace('\n', ' '))
    shot('new-top'); ev("document.querySelector('.use-results').scrollIntoView({ block: 'start' })"); shot('new-after', ('head', '.use-results h2'), ('tiles', '.use-tiles'))
    if p.locator('.use-days').count(): ev("document.querySelector('.use-days').scrollIntoView({ block: 'center' })"); shot('new-days', ('days', '.use-days'))

if want('guard'):
    log = D / 'history/guard'; shutil.rmtree(log, ignore_errors=True); log.mkdir(parents=True)
    now = datetime.now().astimezone(); out = []
    def add(m, command, decision, basis, reason, rule=None):
        out.append(dict(time=(now - timedelta(minutes=m)).isoformat(), folder='C:\\work\\shop-app', tool='Bash', command=command, decision=decision, basis=basis, reason=reason, ms=12, **({'ruleId': rule} if rule else {})))
    easy = ['git status', 'npm test -- cart', 'git diff --stat', 'ls src/cart', 'npm run lint', 'git log -5', 'rg "total" src', 'npm test -- checkout', 'cat package.json', 'npm run build']
    for n in range(206): add(0.02 * (250 - n), easy[n % 10], 'pass', 'fast' if n % 2 else 'ai', '読むだけの操作です' if n % 2 else '問題ないと判断しました')
    for n, x in enumerate([('npm test -- cart', 'pass', 'ai', '問題ないと判断しました'), ('npm run db:migrate -- --target staging', 'ask', 'ai', '見張り番: 人の確認が必要と判断しました。'), ('git diff --stat', 'pass', 'fast', '読むだけの操作です'),
              ('npm run lint', 'pass', 'ai', '問題ないと判断しました'), ('git push --force origin main', 'deny', 'fixed', '見張り番が止めました: main / master の共有の履歴を書き換える操作です。', 'git-force-main'), ('git status', 'pass', 'fast', '読むだけの操作です'),
              ('npm install left-pad', 'ask', 'ai', '見張り番: 人の確認が必要と判断しました。'), ('npm test', 'pass', 'ai', '問題ないと判断しました')]): add(.01 * (8 - n), *x)
    (log / now.strftime('%Y-%m-%d.jsonl')).write_text(''.join(json.dumps(x, ensure_ascii=False) + '\n' for x in out), 'utf8')
    folder = D / 'shop-app'; folder.mkdir(exist_ok=True)
    go('#/guard', 900); p.locator('#gdFolder').fill(str(folder)); p.locator('#gdCheck').click(); p.locator('[data-act=apply]').click(); p.wait_for_timeout(800)
    ev("document.activeElement?.blur()"); shot('guard-top')
    ev("document.querySelector('#gdLog').scrollIntoView({ block: 'start' }); document.querySelector('.workspace').scrollTop -= 110"); shot('guard-log', ('log', '#gdLog'), ('deny', '.gd-op:has-text("--force")'), ('ask', '.gd-op:has-text("left-pad")'), ('tiles', '[data-filter=pass]'))


def tall(prefix, rows, ans, total, steps, width, chips):
    """縦に長い画面。答えの札だけを抜いた画面も撮り、動画で札を 1 枚ずつ置けるようにする。"""
    height = 3600
    p.set_viewport_size(dict(width=width, height=height)); p.wait_for_timeout(400)
    p.locator('[data-act=run]').click(); p.locator('#confirmModalOkBtn').click(); p.wait_for_function('!!promo.push'); p.wait_for_timeout(300)
    ev("t => promo.push([{ type: 'start', data: { total: t } }])", total)
    done = 0
    for n, upto in enumerate(steps):
        ev("x => promo.push(x)", [dict(type='row', data=dict(row=i, answers=ans[i])) for i in range(done, upto)]); done = upto
        p.wait_for_timeout(330)
        top = p.locator('#askGrid').bounding_box()['y']
        shot(f'{prefix}-b{n:02d}', wait=60, clip=dict(x=0, y=0, width=width, height=round(top) - 2)); BOX[f'{prefix}-b{n:02d}.done'] = [upto]
    box = p.locator('#askGrid').bounding_box(); clip = dict(x=0, y=0, width=width, height=min(height, round(box['y'] + box['height'] + 24)))
    shot(prefix, ('grid', '#askGrid'), clip=clip); BOX[f'{prefix}.chips'] = rects(chips)
    p.add_style_tag(content=f'{chips} {{ visibility: hidden !important; }}'); shot(f'{prefix}-bare', clip=clip)


if want('asktall'):
    rows, ans = answers.voices(); buf = io.StringIO(); w = csv.writer(buf); w.writerow(['番号', '店舗', '本文'])
    for r in rows: w.writerow([r['番号'], r['店舗'], r['本文']])
    p.route('**/api/ask/draft', lambda r: r.fulfill(json=dict(question=next(q for q in Q if q['instructions'] == r.request.post_data_json['text']), drafted=True, needsMath=False)))
    go('#/home', 900)
    ev("([n, t]) => { const f = new File([t], n); const d = new DataTransfer(); d.items.add(f); document.querySelector('#homeDrop').dispatchEvent(new DragEvent('drop', { bubbles: true, cancelable: true, dataTransfer: d })); }", [NAME, '\ufeff' + buf.getvalue()])
    p.locator('#homeFiles li').wait_for(); p.locator('#homeQuestions').fill('\n'.join(q['instructions'] for q in Q)); p.locator('[data-home=ask]').click()
    p.locator('#askGrid thead th.ask-q .ask-menu').nth(2).wait_for(); ev("document.activeElement?.blur()")
    tall('askt', rows, ans, 1000, [40, 52, 70, 95, 130, 170, 220, 280, 350, 430, 510, 590, 670, 750, 820, 880, 930, 965, 985, 1000], 1040, '#askGrid :is(.ask-chip, .ask-flag)')

if want('contall'):
    names, ans = answers.contracts()
    go('#/home', 900); p.locator('#homeWorkSampleList [data-id=contract]').click()
    p.locator('#askGrid .ask-matrix thead th.ask-q').nth(11).wait_for(); ev("document.activeElement?.blur()")
    tall('cont', names, ans, 30, range(1, 31), 1280, '#askGrid .ask-cell')
