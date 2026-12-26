"""撮影用の答え。AI は呼ばず、見本データの文面と正解表に合う答えを組み立てる。"""
import csv, importlib.util, io, contextlib, random, re, json
from pathlib import Path

R = Path(__file__).resolve().parents[2]
TYPOS = [('ました', 'まいした'), ('ください', 'くだい'), ('でした', 'でしいた'), ('思い', '重い'), ('対応', '対おう'), ('います', 'いまs'), ('店員', '定員'), ('ません', 'まえせん')]
LOOK = 63  # 「あなたが見る」件数。動画の数字と合わせる。


def _tables():
    """見本を作ったスクリプトの文の表だけを読む (実行はしない)。"""
    text = (R / 'samples/customer-voice/New-SampleCustomerVoices.py').read_text('utf8')
    scope = {}
    for name in ['BAD', 'GOOD']:
        exec(re.search(rf'^{name} = \{{.*?^\}}', text, re.S | re.M).group(0), scope)
    leave = re.search(r'^LEAVE = """(.*?)"""', text, re.S | re.M).group(1).split('\n')
    twist = re.search(r'^TWIST = """(.*?)"""', text, re.S | re.M).group(1).split('\n')
    return scope['BAD'], scope['GOOD'], leave, twist


def _patterns(table):
    out = []
    for topic, text in table.items():
        for line in text.strip().split('\n'):
            for v in line.split('|')[1:]:
                parts = [re.escape(p) for p in re.split(r'\{\w+\}', v)]
                out.append((re.compile('.{1,14}?'.join(parts)), topic, max(map(len, parts))))
    return out


def voices():
    rows = list(csv.DictReader(open(R / 'samples/customer-voice/inbox/customer-voices.csv', encoding='utf-8-sig')))
    bad, good, leave, twist = _tables()
    B, G = _patterns(bad), _patterns(good)
    rng = random.Random(63)
    items = []
    for row in rows:
        text = row['本文']
        for right, typo in TYPOS: text = text.replace(typo, right)  # 見本にわざと入れてある打ち間違い
        find = lambda P: sorted((m.start(), t) for p, t, _ in P if (m := p.search(text)))
        b, g = find(B), find(G)
        gone = [x for x in leave if x in text]
        first = sorted(b + g)
        items.append(dict(text=text, topic=first[0][1] if first else 'その他・分からない',
                          bad=len(b), good=len(g), leave=bool(gone), twist=any(x in text for x in twist), found=bool(first)))
    # 迷った件: どちらとも取れる声、良し悪しが混じる声、話題がはっきりしない声の順に選ぶ。
    def doubt(i):
        x = items[i]
        return (x['twist'] * 5 + (not x['found']) * 2.4 + (x['bad'] > 0 and x['good'] > 0) * 2 + x['leave'] * .5 + rng.random())
    order = sorted(range(len(items)), key=doubt, reverse=True)
    look = set(order[:LOOK])
    out = []
    for i, x in enumerate(items):
        unsure = i in look
        which = rng.choice(['q1', 'q2']) if unsure else ''
        if unsure and not x['found']: which = 'q2'
        p = rng.uniform(.93, .99) if x['leave'] else rng.uniform(.01, .06)
        if which == 'q1': p = rng.uniform(.38, .66)
        c = rng.uniform(.41, .56) if which == 'q2' else rng.uniform(.88, .99)
        topic = x['topic'] if x['topic'] != 'その他' else 'その他・分からない'
        level = 'なし' if not x['bad'] else '弱い' if re.search('少し|迷いましたが|要望に近い|些細', x['text']) and not x['leave'] else '強い' if x['leave'] or x['bad'] > 1 or re.search('髪の毛|口紅|クルミ|2 回引き落|お腹を壊|二度と|水浸し', x['text']) else 'ふつう' if rng.random() < .6 else '弱い'
        out.append(dict(q1=dict(kind='boolean', probability=p, confidence=max(p, 1 - p), unsure=which == 'q1'),
                        q2=dict(kind='choice', value=topic, confidence=c, unsure=which == 'q2'),
                        q3=dict(kind='score', value=level, confidence=.93, unsure=False)))
    return rows, out


VOICE_QUESTIONS = [
    dict(kind='boolean', name='q1', instructions='解約しそう?', whenTrue='解約や、もう利用しないことをほのめかしている', whenFalse='そうした様子はない'),
    dict(kind='choice', name='q2', instructions='何についての声?', options=[dict(value=v, description=v) for v in ['商品', '接客', '価格', '店舗や設備', 'アプリや予約', 'その他・分からない']]),
    dict(kind='score', name='q3', instructions='不満の強さは?', levels=[dict(label=v, description=v) for v in ['なし', '弱い', 'ふつう', '強い']]),
]


def contracts():
    rows = list(csv.DictReader(open(R / 'samples/contracts/reference/answers.csv', encoding='utf-8-sig')))
    items = list(rows[0])[1:]
    rng = random.Random(12)
    out = []
    for r in rows:
        a = {}
        for n, name in enumerate(items, 1):
            p = rng.uniform(.94, .99) if r[name] == '○' else rng.uniform(.01, .05)
            a[f'q{n}'] = dict(kind='boolean', probability=p, confidence=max(p, 1 - p), unsure=False)
        out.append(a)
    for i, q in [(4, 'q7'), (11, 'q3'), (17, 'q12'), (8, 'q6')]:
        out[i][q] = dict(kind='boolean', probability=.57, confidence=.57, unsure=True)
    return [r['ファイル名'] for r in rows], out


TEAMS = ['配送', '請求と支払い', '定期便', '商品', 'アカウント']
WORDS = dict(配送='届|配送|追跡|発送|置き配|荷物', 請求と支払い='請求|支払|領収|引き落|返金|決済|カード', 定期便='定期', 商品='商品|破損|割れ|味|賞味|在庫|包装|溶け|大口', アカウント='ログイン|パスワード|会員|メールアドレス|退会|住所')


def _doubts():
    rows = [r['本文'] for r in csv.DictReader(open(R / 'samples/inquiries/inbox/inquiries.csv', encoding='utf-8-sig'))]
    return {rows[i] for i in [*range(7, 559, 31), 566, 581, 593]}


DOUBTS = _doubts()


def inquiry(text, questions):
    hits = {t: len(re.findall(w, text)) for t, w in WORDS.items()}
    if '定期' in text: hits['定期便'] += 2
    best = max(hits, key=hits.get)
    unsure = any(d in text for d in DOUBTS)
    p = {t: .02 for t in TEAMS}; p[best] = .92
    if unsure: p = {t: .08 for t in TEAMS}; p[best] = .44; p[sorted(TEAMS, key=lambda t: (t == best, -hits[t]))[0]] = .32
    return [dict(type='choice', name=q['name'], choice=best, probabilities=[dict(value=t, probability=v) for t, v in p.items()]) for q in questions]


def decisions(rows, test):
    """過去の判断との答え合わせ。確かなものほど一致する、ありがちな形にする。"""
    kinds, rng, out = ['すぐ対応', '通常対応', '返信不要'], random.Random(5), {}
    for n, i in enumerate(sorted(test, key=lambda _: rng.random())):
        x = n / len(test)
        c = .99 - .13 * x if x < .8 else .84 - .34 * (x - .8) / .2
        wrong = rng.random() < (.012 if x < .5 else .035 if x < .8 else .34)
        truth = rows[i]['対応']
        label = rng.choice([k for k in kinds if k != truth]) if wrong else truth
        out[i] = dict(label=label, confidence=round(c, 4), margin=round(max(.05, 2 * c - 1), 4), tied=False)
    return out


if __name__ == '__main__':
    from collections import Counter
    rows, a = voices()
    print(sum(x['q1']['unsure'] or x['q2']['unsure'] for x in a), Counter(x['q2']['value'] for x in a), Counter(x['q1']['probability'] > .5 for x in a), Counter(x['q3']['value'] for x in a))
    for r, x in list(zip(rows, a))[:24]:
        print('??' if x['q1']['unsure'] or x['q2']['unsure'] else '  ', x['q1']['probability'] > .5, x['q2']['value'], x['q3']['value'], r['本文'][:90])
    print('--- unsure'); [print(x['q2']['value'], 'q1' if x['q1']['unsure'] else 'q2', r['本文'][:110]) for r, x in zip(rows, a) if x['q1']['unsure'] or x['q2']['unsure']][:0]
    for r, x in [(r, x) for r, x in zip(rows, a) if x['q1']['unsure'] or x['q2']['unsure']][:16]: print('q1' if x['q1']['unsure'] else 'q2', x['q2']['value'], r['本文'][:110])
    print(sum(v['probability'] < .5 for d in contracts()[1] for v in d.values()))
