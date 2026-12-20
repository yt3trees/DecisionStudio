"""Expense pipelines, cut to Reveal Mode. Beats below are on the extended clock."""
from bisect import bisect_right
from math import ceil, exp, pi, sin
import wave

import numpy as np

import cinema
import flow
import optics
import prism
import prism_resolve as resolve
import refined as r
import soundtrack
from film import BEAT, ICE, MILK, SUB, arc, bar, disc, label, shine, wire
from prism import GOLD, RED, LOGO_IN, TITLE_IN, GLINT_FRAME
from refined import MINT, tween
from studio import I, T, cl, ease, g, glow, mix, scale, shade, shot, slab, sm, white

HOLD_FRAMES = flow.HOLD_FRAMES
FPS = 60
VIOLET, PANEL = '#c4a3ff', '#0d1931'
TAGLINE = '計算はスクリプトで。意味の判断だけ、AIへ。'
CLAIMS = (
    ('重複した経費申請', '¥4,500', 'duplicate: true', RED),
    ('領収書ありの交通費', '¥1,800', 'amount < 3000', MINT),
    ('日曜夜の高額会食費', '¥48,000', '要AI判断', GOLD),
)
OVERVIEW = 40
SORT = OVERVIEW + flow.HOLD / BEAT
POST, CHAT, CLI = 54, 69.6, 78.75
APPLY = 71.85
LAND = (72.7, 73.35, 74, 74.65)
COMMENT = ('日曜夜の利用・参加者名簿の記載なし。', '同席者の内訳を確認してください。')
COMMAND = 'decision-cli pipeline-run expenses'


def frame(beat):
    return ceil(flow.seconds(beat)*FPS)


def keystrokes(start, end, text):
    return tuple(frame(mix(start, end, (i+1)/len(text))) for i in range(len(text)))


TYPING = keystrokes(57.4, 61.55, ''.join(COMMENT))
PROMPT = keystrokes(79, 80.75, COMMAND)


def panel(q, w, h, color, alpha=1, fill=PANEL):
    glow(q @ T(0, 10, -28) @ scale(w/h, 1), h*1.75, color, .105*alpha)
    slab(q, w, h, 24, 11, 3, color, 3, a=alpha)
    slab(q @ T(z=1), w-4, h-4, 22, 0, 0, fill, 3, a=alpha)


def chip(q, msg, w, color, a=1, size=31, font='bold'):
    slab(q, w, 62, 17, 0, 0, color, 3, a=.16*a)
    label(q, msg, 0, 0, size, color, font, alpha=a, z=2)


def heading(msg, a=1):
    label(I, msg, 0, -424+24*(1-a), 63, MILK, 'black', alpha=a, track=-2)


# The camera, assembly and light paths use CSS pixels of the 4x capture.
COLUMNS = (
    ((129, 260, 192),),
    ((405, 260, 242),),
    tuple((745, y, 256) for y in (100, 260, 420)),
    tuple((1064, y, 236) for y in (100, 260, 420)),
)
LANES = (RED, VIOLET, MINT)
CANVAS = 'pipeline-canvas'
RESULTS = 'pipeline-results'


def crop(name, x, y, w, h):
    # studio.shot expects coordinates at half texture resolution.
    return shot(name, (2*x, 2*y, 2*(x+w), 2*(y+h)))


def trace(world, x, end, y, u, color, a=1):
    wire(world, ((x, y, 3), (end, y, 3)), 1.35, color, a=a)
    if 0 < u < 1:
        spot = world @ T(mix(x, end, u), y, 7)
        glow(spot, 105, color, sin(pi*u))
        disc(spot, 5, MILK)
        shine(spot, color, .34*sin(pi*u))


def fork(world, lane, u, a=1):
    if lane == 1:
        trace(world, 526, 617, 260, u, VIOLET, a)
        return
    # The screenshot uses the same cubic as Flow. Map its endpoints onto
    # our two bends without changing the shared node coordinates or palette.
    i = 2 if lane == 0 else 1
    x, y, _ = flow.cable(i, 0)
    end, bottom, _ = flow.cable(i, 1)
    path = world @ T(526, 260) @ scale(91/(end-x), (lane-1)*160/(bottom-y)) @ T(-x, -y)
    flow.signal(path, i, u, .62*a, flare=.34)
    color = LANES[lane]
    wire(path, flow.PATHS[i], 1.5, color, a=.88*a)
    if 0 < u < 1:
        glow(path @ T(*flow.cable(i, u)), 84, color, sin(pi*u))


def checks(b):
    a = tween(b, 22, 23)*(1-tween(b, 26, 27))
    if not a:
        return
    q = T(390+1240*(1-a), 64, 27*a, ry=-15*(1-a), s=.83+.17*a)
    panel(q, 940, 560, ICE)
    label(q, 'checks', -407, -202, 57, ICE, 'm', 'l', a)
    label(q, 'PowerShell', 407, -198, 32, SUB, 'm', 'r', a)
    for i, (key, values) in enumerate((
            ('duplicateClaim', ('true', 'false', 'false')),
            ('missingFields', ('0', '0', '0')),
            ('amount < 3000', ('false', 'true', 'false')))):
        y = -28+i*92
        bar(q, 0, y-46, 820, 1.5, '#425676', 3, a)
        label(q, key, -407, y, 36, MILK, 'm', 'l', a)
        for j, (_, price, _, color) in enumerate(CLAIMS):
            x = 23+157*j
            if not i:
                label(q, price, x, -115, 30, color, 'e', alpha=a)
            k = ease((b-23-.21*(3*i+j))/.4)
            label(q, values[j], x, y+16*(1-k), 36, color if values[j]=='true' else SUB,
                  'm', alpha=k*a)


def gate(world, b):
    a = tween(b, 32.6, 33.46)*(1-tween(b, 37.75, 39))
    if not a:
        return
    # Use the open space below steps 1–2. The spur starts on the AI node
    # and crosses above the green cable between the two rows.
    spur = ((745,313,4), (745,326,4), (733,338,4), (495,338,4), (483,350,4), (483,362,4))
    wire(world, spur, 4.5, '#100e25', a=a)
    wire(world @ T(z=6), spur, 1.55, VIOLET, a=a)
    glow(world @ T(745, 313, 12), 92, VIOLET, .78*a)
    disc(world @ T(745, 313, 13, s=a), 4, MILK)
    q = world @ T(301+87*(1-a), 423, 14, rx=23*(1-a), s=.84+.16*a)
    panel(q, 546, 132, VIOLET, a, '#1c1634')
    for x, title, text, c in ((-193, 'リスク確率', '68%', VIOLET), (-27, '要確認の基準', '60%', ICE)):
        label(q, title, x, -30, 18, SUB, alpha=a)
        label(q, text, x, 18, 46, c, 'e', alpha=a)
    label(q, '≥', -110, 16, 33, MILK, 'bold', alpha=a)
    hit = tween(b, 34.65, 35.16)
    label(q, '→', 58, 0, 32, VIOLET, alpha=a)
    label(q, 'REVIEW', 169, -16, 40, GOLD, 'e', alpha=hit*a)
    label(q, '要確認', 169, 27, 23, GOLD, alpha=hit*a)
    shine(q @ T(58, 0, 9), GOLD, .45*sin(pi*hit))


def graph(b):
    enter = tween(b, 19.5, 20.72)
    shift = tween(b, 21, 22.68)
    branch = tween(b, 26, 27.65)
    pull = tween(b, 38, OVERVIEW)
    focus = tween(b, 21, 21.9)*(1-tween(b, 26.65, 27.57))
    cx = mix(mix(243, 585, shift), 610, branch)
    zoom = mix(mix(2.75, 1.55, branch), 1.405, pull)
    # Move the intact graph back under the focused step and the checks.
    # Compensate for perspective so the wiring stays registered.
    q = T(0, 53+15*(1-branch)+675*(1-enter), -230*(1-enter),
          rx=8*(1-enter), ry=-6*(1-shift), s=zoom)
    world = q @ T(-mix(cx, 608, pull), -260)
    back = T(z=-1800*focus, s=1+.75*focus)
    board = back @ world @ T(608, 260)
    visible = tween(b, 19.65, 20.21)
    slab(board, 1216, 520, 17, 0, 0, white, 3, shot(CANVAS), visible)
    slab(board @ T(z=-2), 1220, 524, 19, 8, 1, '#526889', 3, a=visible)
    if focus:
        shade(T(225, 60, -100*focus), 4500, 2600, .62*focus)
        shade(T(340, -518, -80*focus), 3540, 820, .99*focus)
        for x, y, w in COLUMNS[0]+COLUMNS[1]:
            step = world @ T(x, y, 2)
            if x == 405:
                glow(step @ scale(2.2, 1), 204, ICE, .24*focus)
            slab(step, w, 106, 12, 0, 0, white, 3, crop(CANVAS, x-w/2, y-53, w, 106), focus)
    if b < 23:
        trace(world, 225, 284, 260, tween(b, 20.75, 21.85), ICE)
    checks(b)
    if b > 27:
        for lane, start in ((0, 27.5), (2, 28.75), (1, 31.55)):
            y = 100+160*lane
            color = LANES[lane]
            phase = b-start if b < OVERVIEW else b-40-(0, 4.4, 2.2)[lane]
            if 0 < phase < 2.1:
                fork(world, lane, sm(phase/.88))
                glow(world @ T(745, y, 4) @ scale(2.2, 1), 218, color,
                     .29*exp(-7*(phase-.91)**2))
                if lane != 1 or b >= OVERVIEW:
                    trace(world, 873, 946, y, tween(phase, 1.04, 1.79), color)
            if lane != 1:
                a = tween(b, start+1.48, start+1.91)*(1-pull)
                if a:
                    badge = world @ T(1064, y, 6)
                    slab(badge, 231, 101, 10, 0, 0, '#101e33', 3, a=a)
                    label(badge, 'AI 呼び出し', 0, -20, 19, color, alpha=a)
                    label(badge, '0回', 0, 17, 33, MILK, 'black', alpha=a)
        gate(world, b)
    return 18*focus, .6+132*focus, .17*sin(pi*branch)


def graph_type(b):
    for lo, hi, title in ((20.7, 26.2, '重複・必須項目・金額を、スクリプトで検算。'),
                          (27.08, 31.6, '条件で決まる申請は、AIを呼ばずに処理。'),
                          (31.6, 38.4, '判断が必要な会食費だけ、AIへ。'),
                          (38.4, 48.1, '入力から後続処理まで、ひとつのパイプラインに。')):
        if lo <= b < hi:
            heading(title, tween(b, lo, lo+.48)*(1-tween(b, hi-.35, hi)))


# Lane, column, row and integer landing frame are shared with the audio mix.
# Each section has its own population, while all five counters lock together.
GROUPS = (
    ('自動承認', 38, 0, -283, -119, 13),
    ('機械差し戻し', 18, 2, 498, -119, 9),
    ('承認', 24, 0, -429, 283, 8),
    ('要確認', 14, 1, 85, 283, 7),
    ('保留', 6, 2, 599, 283, 3),
)
DYES = (MINT, GOLD, RED)
LOCK = frame(52.25)


def flights():
    for lane, (_, total, _, x, y, cols) in enumerate(GROUPS):
        rows = ceil(total/cols)
        for i in range(total):
            row, col = divmod(i, cols)
            count = min(cols, total-row*cols)
            dx = (col-(count-1)/2)*50
            dy = ((rows-1)/2-row)*54
            land = round(mix(frame(49.25), LOCK, i/(total-1)))
            yield lane, x+dx, y+dy, land


FLIGHTS = tuple(flights())


def sorting(f, envelope):
    for lane, x, y, land in FLIGHTS:
        u = cl((f-land+38)/38)
        if not u:
            continue
        k = sm(u)
        h = sin(pi*u)
        dye = GROUPS[lane][2]
        side = (x+120)/920
        # Fan out in depth from a blue stream, behind the settled rows.
        q = T(mix(-695, x, k)+170*side*h, mix(-32 if lane<2 else 385, y, k)+h*(55 if lane<2 else -23),
              -730*(1-k)-110*h, ry=-44*h, rx=22*h, rz=27*side*h,
              s=(.192+.14*h)*ease(u*4))
        tint = tween(u, .23, .68)
        if tint < 1:
            envelope(q, 3)
        if tint:
            envelope(q, dye, tint)
        if u < 1:
            glow(q @ T(z=-6), 520, DYES[dye], .38*h)
    return 0, 3, .04


def sorting_type(f):
    heading('定型はコストゼロで即処理。迷う案件だけAI判定。')
    counts = [0]*5
    for lane, _, _, land in FLIGHTS:
        counts[lane] += int(f >= land)
    hit = sin(pi*tween(f, LOCK, LOCK+23))
    for top, title, total, c in ((-158, 'AI スキップ', sum(counts[:2]), ICE),
                                 (244, 'AI 判定', sum(counts[2:]), VIOLET)):
        label(I, title, -755, top-57, 39, c, 'black')
        label(I, str(total), -770, top+37, 101, MILK, 'e')
        label(I, '件', -675, top+57, 36, c)
    for lane, (name, _, dye, x, y, _) in enumerate(GROUPS):
        c = DYES[dye]
        m = T(x, y-137, s=1+.055*hit)
        label(m, name, -12, 0, 39, c, 'black', 'r')
        label(m, f'{counts[lane]}件', 12, -2, 48, MILK, 'bold', 'l')
        glow(m, 320, c, .21*hit)
    bar(I, 0, 47, 1720, 2, '#4c6383')
    progress = 15*sum(counts)
    bar(I, -110, -342, 1500, 2, '#4c6383')
    bar(I, -860+progress/2, -342, progress, 4, ICE)
    glow(T(-860+progress, -342), 85, ICE, .61)
    label(I, f'{sum(counts)} / 100', 859, -342, 35, ICE, 'm', 'r')



def results(b, f):
    zoom = tween(b, 55.75, 57.2)
    switch = tween(b, 63.48, 64.68)
    if switch < 1:
        enter = ease((b-54)/1.02)
        table = 1-tween(zoom, 0, .48)
        if table:
            q = T(0, 58+188*(1-enter), -270*(1-enter)-160*zoom,
                  rx=12*(1-enter), s=1.4)
            # Draw front to back during the dissolve. The depth buffer keeps
            # the baked comment out of the cell until the typing panel opens.
            bar(q, 465, -28, 281, 54, '#363636', 2, table)
            slab(q, 1216, 450, 11, 0, 0, white, 3, shot(RESULTS), table)
            slab(q @ T(z=-3), 1222, 456, 13, 9, 1, '#547092', 3, a=table)
        if zoom:
            detail = T(-1950*switch, 0, -240*switch, ry=-8*switch)
            lift = tween(zoom, .19, 1)
            row = detail @ T(-170*(1-lift), 18-212*lift, 34*lift+4, s=1.4+.475*lift)
            slab(row @ T(z=-1), 903, 62, 7, 0, 0, GOLD, 3, a=lift)
            slab(row, 899, 58, 6, 0, 0, white, 3, crop(RESULTS, 37, 168, 899, 58), tween(zoom, 0, .2))
            zoom = tween(zoom, .42, 1)
            box = detail @ T(0, 133+205*(1-zoom), 62, rx=18*(1-zoom))
            panel(box, 1640, 440, VIOLET, zoom)
            label(box, 'STEP 4    /    actionType: "llm"', -740, -152, 35, VIOLET, 'm', 'l', zoom)
            label(box, 'Claude Code  /  GitHub Copilot', 740, -152, 33, SUB, 'e', 'r', zoom)
            bar(box, 0, -98, 1480, 2, '#384864', 4, zoom)
            label(box, 'reviewComment', -740, -43, 39, ICE, 'm', 'l', zoom)
            count = bisect_right(TYPING, f)
            for j, line in enumerate(COMMENT):
                chars = min(len(line), count)
                if chars:
                    label(box, line[:chars], -745, 43+81*j, 61, MILK, 'bold', 'l', zoom)
                if chars < len(line):
                    bar(box, -739+61*chars, 43+81*j, 4, 60, ICE, 7, zoom)
                    break
                count -= chars
    if switch:
        q = T(1870*(1-switch), 48, -100*(1-switch), ry=8*(1-switch))
        panel(q, 1500, 652, ICE)
        label(q, 'STEP 4    /    PowerShell', -657, -236, 38, ICE, 'm', 'l')
        chip(q @ T(442, -236, 4), 'HOLD  /  差し戻し', 400, RED)
        bar(q, 0, -164, 1320, 2, '#3c4b65', 3)
        done = b >= 66.6
        c = MINT if done else GOLD
        label(q, '承認完了' if done else '実行前承認', -660, -54, 69, c, 'black', 'l')
        label(q, 'approved' if done else 'pending_approval', -655, 47, 39, SUB, 'm', 'l')
        button = q @ T(458, -16, 6, s=1-.08*sin(pi*tween(b, 66.22, 66.65)))
        slab(button, 350, 102, 19, 6, 2, c, 3)
        label(button, '実行済み' if done else '承認して実行', 0, 0, 39, PANEL, 'black')
        r.ping(button @ T(z=8), 142, MINT, (b-66.6)/.77)
        bar(q, 0, 124, 1320, 2, '#3c4b65', 3)
        for j, name in enumerate(('summary.xlsx','CSV')):
            a = ease((b-67-.38*j)/.47)
            x = -611+j*795
            if a:
                r.tick(q @ T(x, 220, 6, s=a), 1, MINT)
            label(q, name, x+58, 220, 47, MILK, 'm', 'l', a)
            label(q, '出力完了', x+406-235*j, 220, 36, MINT, 'bold', 'l', a)
    return 0, .55, .21*sin(pi*switch)


def chat(b):
    show = ease((b-CHAT)/.58)
    leave = tween(b, APPLY+.13, LAND[0])
    if leave < 1:
        press = sin(pi*tween(b, APPLY-.17, APPLY+.17))
        q = T(0, 53+100*(1-show)+980*leave, -162*(1-show)-20*press,
              rx=12*(1-show)-9*leave, s=2.67)
        glow(q @ scale(1.85, 1), 595, ICE, .18)
        slab(q @ T(z=-1), 548, 301, 12, 6, 1, '#729add', 3)
        slab(q, 545, 298, 11, 0, 0, white, 3, shot('chat-pipeline'))
        # Centre of the real review button in the 545 × 298 CSS pixel crop.
        button = q @ T(0, 255.4-149, 2)
        slab(button, 491, 32, 10, 0, 0, '#3689ff', 3, a=.33*press)
        r.ping(button @ T(z=1), 52, ICE, (b-APPLY)/.51)
    if leave:
        build_flow(b, leave)
    return 0, .45, .18*sin(pi*leave)


def build_flow(b, enter):
    q = T(0, 48, -470*(1-enter), rx=10*(1-enter), s=1.4)
    world = q @ T(-608, -260)
    slab(q @ T(z=-2), 1220, 524, 19, 9, 2, '#4c6285', 3)
    slab(q, 1216, 520, 17, 0, 0, '#0b1221', 3)
    blend = tween(b, LAND[-1], LAND[-1]+.32)
    if blend < 1:
        for i, col in enumerate(COLUMNS):
            a = ease((b-LAND[i]+.62)/.62)
            if not a:
                continue
            for x,y,w in col:
                m = world @ T(x, y-80*(1-a), 4+116*(1-a), ry=26*(1-a), s=.72+.28*a)
                glow(m @ scale(2, 1), 221, ICE, .35*sin(pi*a))
                slab(m, w, 106, 11, 0, 0, white, 3, crop(CANVAS,x-w/2,y-53,w,106), a)
        u = tween(b, LAND[0], LAND[1])
        trace(world, 225, 284, 260, u, ICE, u)
        for i, color in enumerate(LANES):
            u = tween(b, LAND[1], LAND[2])
            fork(world, i, u, u)
            u = tween(b, LAND[2], LAND[3])
            trace(world, 873, 946, 100+160*i, u, color, u)
    if blend:
        slab(q @ T(z=5), 1216, 520, 17, 0, 0, white, 3, shot(CANVAS), blend)


def terminal_alpha(b):
    return ease((b-CLI)/.82)*(1-tween(b, 84, 84.94))


def terminal_type(b):
    a = terminal_alpha(b)
    label(I, 'CLI や MCP から、', -856, -411, 71, MILK, 'black', 'l', a, track=-2)
    label(I, 'そのまま一括実行。', -856, -318, 74, ICE, 'black', 'l', a, track=-2)
    label(I, '定期実行・バッチ連携の例', -853, 409, 37, SUB, 'medium', 'l', a)


def terminal(b, f):
    a = terminal_alpha(b)
    if not a:
        return
    enter = ease((b-CLI)/.82)
    q = T(-372, 57+77*(1-enter), -120*(1-enter), ry=9*(1-enter))
    panel(q, 1030, 546, '#7796c8', a, '#091224')
    for i, c in enumerate((RED, GOLD, MINT)):
        disc(q @ T(-444+39*i, -205, 4, s=a), 10, c)
    label(q, 'Decision Studio    /    CLI + MCP', 432, -205, 31, ICE, 'e', 'r', a)
    bar(q, 0, -145, 1026, 2, '#374967', 4, a)
    text = COMMAND[:bisect_right(PROMPT, f)]
    label(q, '> '+text, -454, -75, 40, MILK, 'm', 'l', a)
    label(q, '  --mode mock -o output/summary.xlsx', -454, -12, 39, SUB, 'm', 'l', a*tween(b,80.7,81))
    done = a*tween(b, 81.16, 81.58)
    label(q, '100 records: 56 AI-skipped, 44 AI-judged', -454, 102, 38, MINT, 'm', 'l', done)
    label(q, '-> output/summary.xlsx', -454, 171, 38, ICE, 'm', 'l', done)


def missing(root, name, frames):
    for n in frames:
        path = root/name/f'{name}-{n:04d}.png'
        if not path.is_file() or not path.stat().st_size:
            yield n


class Pipeline(prism.Prism):
    def __init__(self, preview=False):
        # Prism's preview path is lazy. The full film needs neither its red
        # envelope nor its incident animation, even on an empty plate cache.
        super().__init__(preview=True)
        # Never refresh another film's existing passes based on their mtime.
        self.single = self.blue.preview = False
        self.lazy = preview
        if not preview:
            letters = list(missing(cinema.PLATES, 'letter', range(150)))
            if len(letters) == 150:
                cinema.prepare(shots={'letter':150})
            else:
                for n in letters:
                    cinema.prepare(('letter', n))
            for name, frames in prism.SHOTS.items():
                if name != 'letter':
                    needed = list(missing(self.plates, name, frames))
                    if needed:
                        prism.prepare(name, needed)

    def plate(self, name, n):
        if self.lazy and (name, n) not in self.prepared:
            if list(missing(self.plates, name, [n])):
                prism.prepare(name, [n])
            self.prepared.add((name, n))
        return super().plate(name, n)

    def blue_letter(self, n, pose, width, alpha=1):
        if self.lazy and list(missing(cinema.PLATES, 'letter', [n])):
            cinema.prepare(('letter', n))
        self.blue.put('letter', n, pose, width, alpha)

    def opening(self, t, b):
        f = t*FPS
        r.stage(t, intensity=1.19)
        out = tween(f, 490, 540)
        if f < 540:
            self.mail_streams(prism.orbit_clock(b), tween(b, 7, 10), .52*(1-ease(b/3)), self.orbit_mail)
            g.depth_func = '1'
            if b < 3:
                k = tween(b, .32, 2.95)
                m = T(0, -230*k, 670*(1-k), s=1-.86*k)
                glow(m @ T(z=-10), 1170, ICE, .31*(1-k))
                self.blue_letter(min(149, self.frame), m, 1050, 1-k)
            for i, (name, amount, tag, c) in enumerate(CLAIMS):
                a = ease((b-1.5-1.54*i)/1.09)
                if not a:
                    continue
                z = 1-a
                q = T(-1740*out+250*z, (i-1)*216+38+110*z, 68-436*z,
                      rx=23*z, ry=-31*z, s=.78+.22*a)
                panel(q, 1250, 173, c, a)
                self.envelope(q @ T(-515, 0, 6, s=.68), (2, 0, 1)[i], a)
                label(q, name, -404, 0, 40, MILK, 'black', 'l', a)
                label(q, amount, 179, -1, 46, MILK, 'e', 'r', a)
                chip(q @ T(406, 0, 4), tag, 358, c, a, 34, 'm' if i<2 else 'bold')
            g.depth_func = '<='
        if self.frame >= LOGO_IN:
            settle = 1-(1-cl((f-LOGO_IN)/76))**2.8
            q = T(1400-1950*settle, -20+44*(1-settle)-1080*tween(b, 19.5, 20.6),
                  s=1.08+.65*(1-settle))
            self.mark(q, min(159, self.frame-LOGO_IN), .74*exp(-((f-TITLE_IN-9)/10)**2))
        if b >= 19.5:
            return graph(b)
        return 0, .52, .13*sin(pi*out)

    def ending(self, t, b):
        r.stage(t, intensity=1.28, kick_gain=0)
        a = terminal_alpha(b)
        if a:
            # Keep even the nearest edge behind the glass plate.
            for i, radius in enumerate((336, 393, 447)):
                turn = 16*(b-CLI)+51*i
                orbit = T(608, 40, -369, rx=27+6*i, ry=-18+3*(b-CLI), rz=turn)
                arc(orbit, radius, 1.45, ICE, a=.32*a)
                dot = orbit @ T(0, -radius, 1)
                glow(dot, 99, ICE, .58*a)
                glow(dot, 24, MILK, .9*a)
        terminal(b, self.frame)
        centre = tween(b, 84.42, 85.97)
        rest = tween(b, 86.06, 87.61)
        q = T(543*(1-centre), 36*(1-centre)-146*rest, 12, s=1.08+.16*centre-.60*rest)
        if self.frame < resolve.FIRST:
            n = max(277, 510+self.frame-resolve.FIRST)
            self.mark(q, n, 0)
        else:
            glow(q @ T(z=-125), 1020, '#386cff', .33)
            glow(q @ T(82, -45, -36), 610, '#71caff', .18)
            self.put('resolve', min(self.frame, resolve.LAST), q, 754)
        if self.frame >= GLINT_FRAME:
            phase = (self.frame-GLINT_FRAME)/(FPS*BEAT)
            x = 330*(tween(phase, -.61, .61)-.5)
            shine(q @ T(x, -106, 79), ICE, .82*exp(-14*phase**2))
        return 0, .45, 0

    def compose(self, t):
        self.frame = round(t*FPS)
        b = (t-flow.seconds(0))/BEAT
        # Match the splice in soundtrack.extend_overview. Keep sky drift
        # continuous through it, and freeze the composition before fade-out.
        offset = flow.HOLD if t >= flow.seconds(32)-.048 else 0
        self.background[0]['driftOffset'] = offset-max(0,t-prism.STILL/FPS)

        def camera(s):
            beat = (s+offset-flow.seconds(0))/BEAT
            if b < 21:
                return self.opening(s, beat)
            if b < SORT:
                r.stage(s, intensity=.89)
                return graph(beat)
            if b < POST:
                optics.start(s, silk=.35)
                return sorting((s+offset)*FPS, self.envelope)
            if b < CLI:
                r.stage(s, intensity=.94)
                return results(beat, self.frame) if b < CHAT else chat(beat)
            return self.ending(s, beat)

        def overlay():
            if b < 15:
                heading('どの申請に、AIの判断が必要？', tween(b, 1.1, 2.2)*(1-tween(b, 14.1, 15)))
            elif b < 20.7:
                a = ease((self.frame-TITLE_IN)/32)
                q = T(-254, -1080*tween(b, 19.5, 20.6)+52*(1-a))
                label(q, 'Decision Studio', 0, -69, 140, MILK, 'e', 'l', a, track=-6)
                label(q, TAGLINE, 6, 95, 52, ICE, 'bold', 'l', a, track=-1)
            elif b < SORT:
                graph_type(b)
            elif b < POST:
                sorting_type(self.frame)
            elif b < CHAT:
                heading('判定後のコメント作成も、集計出力も自動化。')
            elif b < CLI:
                heading('前処理から後続アクションまで、AIと対話して構築。')
            elif b < 85:
                terminal_type(b)
            elif self.frame >= prism.END_TITLE:
                a = ease((self.frame-prism.END_TITLE)/23)
                label(I, 'Decision Studio', 0, 105+105*(1-a), 145, MILK, 'e', alpha=a, track=-6)
                label(I, TAGLINE, 0, 265, 55, ICE, alpha=ease((self.frame-GLINT_FRAME)/24))

        flash = max(0, 1-min(abs(b-z) for z in (SORT, POST, CHAT))/.31)**3
        fast = any(lo < b < hi for lo,hi in ((0,3), (14.6,17.5), (19.5,22.6), (26,28),
                   (38,40), (SORT,52.25), (55.7,57.2), (63.5,64.7), (APPLY,LAND[-1]), (84,87.7)))
        return optics.render(t-offset, camera, 7 if fast else 3, .11*flash, overlay, grade=1)


def mix_audio(path):
    music, fx, air, note, click, impact, paper, rng, length, add = soundtrack.tracks(flow)
    at = flow.seconds

    def contact(b, pan, hz):
        t = at(b)
        x = length(.32)
        body = np.sin(2*pi*(105*x+1.5*(1-np.exp(-80*x))))*np.exp(-23*x)
        add(t, .085*body*(1-np.exp(-1800*x)), pan)
        click(t, pan, .044)
        note(t, hz, .058, .68, pan)

    for i in range(3):
        paper(at(1.95+1.54*i), -.47+i*.47)
        contact(2.59+1.54*i, -.47+i*.47, (293.66,440,587.33)[i])
    for f in (TITLE_IN, GLINT_FRAME):
        note(f/FPS, 587.33, .072, 1.22)
        note((f+7)/FPS, 880, .045, 1.04)
    for b in (8.6, 16, 20, 35, OVERVIEW, SORT, POST, CHAT, CLI):
        impact(at(b), .104)
    for b,pan in ((1.2,.87),(9.3,-.72),(16,-.92),(20.3,.9),(21.8,.8),(26.8,.99),
                  (32.9,.62),(39,-1),(SORT,.82),(POST,-.72),(56.4,.97),(64,-.86),
                  (CHAT,.85),(APPLY+.48,-1),(CLI,.8),(85.2,-.82)):
        air(at(b), .81, .025, pan, 2120)
    for j in range(9):
        click(at(23+.21*j), .16+.17*(j%3), .05)
    for i,b in enumerate((21.85,28.38,29.63,32.43,35,40.88,43.08,45.28)):
        contact(b, .45 if i else -.39, (293.66,440,587.33,880,1174.66,440,587.33,880)[i])
    # soundtrack.add truncates sample positions. Bias inside the sample, so
    # float round-off never puts a click on the preceding frame.
    def tick(f, pan, gain):
        click((f*800+.25)/soundtrack.RATE, pan, gain)

    for lane, _, _, land in FLIGHTS:
        tick(land, (-.58,.69,-.84,.03,.89)[lane], rng.uniform(.017,.036))
    for i,hz in enumerate((293.66,440,587.33)):
        note(LOCK/FPS, hz, .054, .82, (i-1)*.74)
        note(GLINT_FRAME/FPS, hz, .082/(1+.45*i), 1.78, .25*(i-1))
    for i,f in enumerate(TYPING):
        tick(f, -.52+.058*(i%len(COMMENT[0])), .052)
    for i,f in enumerate(PROMPT):
        tick(f, -.75+.019*i, .047)
    for b,pan,hz in ((57.2,.3,440),(66.6,.51,587.33),(67,-.5,880),
                     (67.38,.4,1174.66),(70.9,-.42,440),(APPLY,0,587.33),(81.4,-.4,880)):
        contact(b,pan,hz)
    for j,b in enumerate(LAND):
        contact(b, -.75+.5*j, (293.66,440,587.33,880)[j])

    signal = music*.79+fx*1.14
    if not np.isfinite(signal).all() or signal.shape != ((2840+HOLD_FRAMES)*800, 2):
        raise ValueError('Unexpected signal or duration in Pipeline mix')
    signal *= min(1.12, .86/abs(signal).max())
    with wave.open(str(path), 'wb') as out:
        out.setparams((2,2,soundtrack.RATE,0,'NONE','not compressed'))
        out.writeframes((signal*32767).astype('<i2').tobytes())
