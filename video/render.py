"""Decision Studio, Reveal Mode edition. Scene arguments are time in seconds and local beat."""
import argparse, subprocess, tempfile, time
from tools_video import ffmpeg
WORKFLOW = False
STORY = False
import studio as st
from studio import *

def disk(m, r, d, b, c, typ=0):
    slab(m, r * 2, r * 2, r, d, b, c, typ)

def wire(m, path, r=2, c=silver, material=1):
    draw(cord(tuple(path), r), m, c, material)

def edge(m, w, h, r, d=18, b=4, c='#252525'):
    shade(m @ T(0, 13, -d - 55), w * 1.46, h * 1.73, 0.68)
    slab(m @ T(0, 0, -3), w + 4, h + 4, r + 2, d, b, '#aaaaaa', 1)
    slab(m, w, h, r, 8, 3, c)

def line(m, x, y, w, h, c, a=1, z=1):
    slab(m @ T(x, y, z) @ scale(w, h), 1, 1, 0.03, 0, 0, c, 3, a=a)

def emblem(m, k=1, open=0, light=1):
    m = m @ T(s=k)
    glow(m @ T(0, 58, -92), 840, '#000000', 0.95)
    slab(m @ T(0, 0, -35 - open * 110), 396, 396, 96, 34, 11, '#484848', 1)
    slab(m @ T(0, 0, -24 - open * 60), 395, 395, 95, 11, 3, '#c0c0c0', 1)
    slab(m, 400, 400, 96, 27, 9, '#292929')
    slab(m @ T(0, 0, 1), 372, 372, 84, 3, 1, '#171717')
    slab(m @ T(0, 0, 3), 369, 369, 83, 4, 1, '#242424')
    top = m @ T(0, 0, 19 + open * 105)
    for a in [-1, 1]:
        for b in [-1, 1]:
            wire(top, [(85 * a, 29 * b, 0), (31 * a, 79 * b, 0)], 13, '#f5f5f5', 1)
            wire(top, [(85 * a, 29 * b, 7), (31 * a, 79 * b, 7)], 8, white, 2)
    for (x, y) in [(-114, 0), (0, -106), (0, 106), (114, 0)]:
        h = top @ T(x, y, 0)
        draw(ring(35, 16), h, '#fbfbfb', 1)
        draw(ring(35, 11), h @ T(0, 0, 9), '#fafafa', 2)
        glow(h @ T(0, 0, 22), 178, '#ffffff', 0.082 * light)

def opener(t, b):
    u = cl(b / 8)
    pop = ease((b + 0.05) / 6.6)
    shift = sm((b - 1.8) / 3.1)
    m = T(-480 * shift, 0, 0, 40 * (1 - pop) - 11 * sin(pi * u), -47 * (1 - pop) + 18 - 17 * u, -26 * (1 - pop), 2.6 - 1.55 * pop - 0.27 * shift - 0.08 * u)
    emblem(m, 1, (1 - pop) * 0.84)
    a = sm((b - 3.46) / 1.12)
    text(I, 'Decision Studio', -230 + 100 * (1 - a), -48, 118, white, 'e', 'l', a, space=-4)
    a = sm((b - 4.12) / 1.38)
    if not STORY:
        text(I, '日々の業務に、AIの判定を。' if WORKFLOW else 'AIの判断基準を、設計する。', -216, 78 + 26 * (1 - a), 46, silver, 'j', 'l', a, space=2)

def monitor(m, name, w, crop=None, r=24):
    img = shot(name, crop)
    h = img.height * w / img.width
    shade(m @ T(0, 34, -47), w * 1.34, h * 1.54, 0.95)
    slab(m @ T(0, 0, -5), w + 30, h + 30, r + 13, 35, 7, '#c6c6c6', 1)
    slab(m @ T(0, 0, -1), w + 24, h + 24, r + 11, 12, 5, '#161616')
    slab(m, w + 4, h + 4, r + 2, 3, 1, '#040404')
    slab(m @ T(0, 0, 1), w, h, r, 0, 0, white, 3, img)

def banner(k, sub, title, b):
    a = ease(b * 1.45)
    text(I, k + '    /    ' + sub, 0, -417 + 24 * (1 - a), 23, gray, 'm', 'c', a, space=3)
    text(I, title, 0, -328 + 40 * (1 - a), 61, white, 'j', 'c', a, space=1)

def screen(t, b):
    u = b / 8
    reveal = ease((b + 0.2) / 2.7)
    z = sm((u - 0.4) / 0.32)
    m = T(70 * (1 - reveal) + 63 * z, 9 + 93 * z, 0, 6 - 8 * u, -22 + 19 * reveal + 4 * u, -5 + 5 * reveal, 1.25 - 0.37 * reveal + 0.054 * u + 0.12 * z)
    monitor(m, 'ja', 1830)
    if z > 0:
        r = m @ T(-69 * (1 - 0.31 * z), -128 * (1 - 0.41 * z), 6 + 598 * z)
        shade(r @ T(0, 30, -11), 1650, 1020, 0.95 * z)
        slab(r @ T(z=-3), 1086, 507, 18, 19, 4, '#a9a9a9', 1)
        slab(r, 1080, 501, 14, 0, 0, white, 3, shot('ja', (280, 125, 1272, 585)))

def letter(m):
    edge(m, 487, 342, 57, 42, 9)
    for x in [-1, 1]:
        wire(m, [(-180 * x, 107, 8), (-50 * x, -3, 8)], 9, '#969696', 1)
    wire(m, [(-183, -110, 10), (0, 35, 10), (183, -110, 10)], 10, '#f4f4f4', 2)
    for x in [-1, 1]:
        disk(m @ T(176 * x, -104, 16), 10, 10, 3, white, 2)

def incoming(t, b):
    a = ease(b / 2.5)
    u = b / 8
    m = T(-487 + 55 * u, -22 + 16 * sin(5 * u), 0, 9 + 6 * cos(u * 4), -33 + 21 * u, 9 - 14 * u, 0.96)
    for i in (2, 1):
        q = sm((b - 0.22 * i) / 2.3)
        slab(m @ T(-10 * i * q, -62 * i * q, -107 * i * q, rz=-9 * i * q), 465, 306, 42, 21, 5, '#444444' if i == 1 else '#303030')
    letter(m @ T(0, 180 * (1 - a), 40 * a, rx=-40 * (1 - a)))
    badge = m @ T(201, -143, 52, s=ease((b - 0.5) / 1.15) + 0.04 * pulse(b))
    disk(badge, 57, 14, 5, white, 2)
    text(badge, '1', 0, -3, 60, '#141414', 'e', z=2)
    x = -42
    text(I, '01    /    INPUT', x, -238, 24, gray, 'm', 'l', sm(b * 2), space=3)
    for (i, s) in enumerate(['今日中に管理者権限を', '変更したいです。', '手順を教えてください。']):
        k = ease((b - 0.35 - 0.44 * i) / 1.3)
        text(I, s, x, -133 + 84 * i + 32 * (1 - k), 58, white, 'j', 'l', k)
    a = ease((b - 3.25) / 1.5)
    line(I, x + 337 * a, 147, 676 * a, 2, '#777777', a)
    text(I, 'すぐに担当者に引き継ぐ？', x, 218 + 32 * (1 - a), 44, amber, 'j', 'l', a)

def flow(m, x0, y0, x1, y1, b, c, delay=0):
    path = []
    for k in np.linspace(0, 1, 60):
        path.append((mix(x0, x1, k), mix(y0, y1, sm(k)), 0))
    wire(m, path, 3, '#9a9a9a')
    k = cl((b - delay) / 1.75)
    if k > 0:
        if k >= 1:
            wire(m @ T(z=3), path, 1.6, c, 2)
        f = (b - delay) / 2.5 % 1
        xy = T(mix(x0, x1, f), mix(y0, y1, sm(f)), 7)
        disk(m @ xy, 7, 6, 2, c, 2)
        glow(m @ xy @ T(z=2), 120, c, 0.45)

def questions(t, b):
    banner('02', 'AI DECISION' if WORKFLOW else 'QUESTIONS', '問い合わせの内容から、担当と緊急度をAIが判定' if WORKFLOW else 'AIが3つの設問に並行して回答', b)
    u = b / 8
    m = T(0, 86, 0, -6 + 8 * u, -11 + 16 * u, -2 + 3 * u, 0.96)
    q = m @ T(-552, 0, 20, ry=-6, rz=-6 + 4 * u, s=0.78)
    for (i, c) in enumerate([white, purple, mint]):
        flow(m @ T(z=-45), -495, 0, 175, (i - 1) * 204, b, c, 0.38 * i)
    letter(q)
    for (i, (s, y, c, a)) in enumerate([('引き継ぎの必要性', '67%', white, 'BOOLEAN'), ('担当チーム', 'アカウント', purple, 'CHOICE'), ('緊急度', 'Urgent', mint, 'SCORE')]):
        k = ease((b - i * 0.69) / 1.8)
        r = m @ T(321 + 800 * (1 - k), 204 * (i - 1), 15, ry=-19 * (1 - k))
        edge(r, 848, 163, 34)
        text(r, ['担当者に引き継ぐ？','どこに回す？','どれくらい急ぐ？'][i] if WORKFLOW else a, -367, -37, 22, c, 'j' if WORKFLOW else 'm', 'l', z=3, space=3)
        text(r, s, -369, 20, 41, white, 'j', 'l', z=3)
        text(r, '高' if WORKFLOW and i==2 else y, 366, 0, 62 if i != 1 else 44, c, 'j' if WORKFLOW and i==2 else 'e' if i != 1 else 'j', 'r', sm((b - 1.1 - 0.64 * i) * 1.7), z=5)
    text(I, '問い合わせ振り分け    /    Mock の判定例' if WORKFLOW else '問い合わせ振り分け    /    Mock の回答例', 0, 475, 24, gray, 'j', 'c', sm(b), space=1)

def gate(t, b):
    u = b / 8
    m = T(-443, 35, 0, 16 - 14 * u, -30 + 26 * u, 0, 0.93 + 0.06 * u)
    glow(m @ T(0, 54, -110), 1380, '#000000', 0.95)
    disk(m @ T(z=-33), 335, 67, 14, '#898989', 1)
    disk(m, 334, 40, 10, '#353535')
    draw(ring(317, 3), m @ T(z=1), '#bcbcbc', 1)
    disk(m @ T(z=10), 293, 12, 4, '#101010')
    h = sm((b + 0.08) / 2.65)
    val = round(67 * h)
    for i in range(101):
        a = -133 + 2.66 * i
        c = amber if i >= 60 and i < 75 else red if i >= 75 else mint
        r = m @ T(rz=a)
        line(r, 0, -258, 4 if i % 5 else 6, 25 if i % 5 else 43, c if i <= val else '#535353', z=15)
        if i == val:
            glow(r @ T(0, -255, 21), 185, c, 0.4)
    disk(m @ T(z=32), 217, 21, 7, '#323232')
    text(m, '引き継ぎの必要性', 0, -75, 30, silver, 'j', z=36)
    text(m, str(val) + '%', 0, 13, 118, white, 'e', z=36, space=-3)
    text(m, 'MOCK', 0, 132, 21, gray, 'm', z=36, space=4)
    text(I, '03    /    GATE', 75, -329, 24, gray, 'm', 'l', sm(b * 2), space=3)
    text(I, 'この依頼は「要確認」' if WORKFLOW else 'しきい値で振り分ける', 72, -234, 58, white, 'j', 'l', sm(b * 2))
    for (i, (s, label, c)) in enumerate([('75% 以上', '即時通知', red), ('60%以上 75%未満', '要確認', amber), ('60% 未満', '自動返信', mint)]):
        k = ease((b - 0.15 - 0.32 * i) / 1.65)
        on = sm((b - 2.12) * 2) if i == 1 else 0
        r = T(415 + 400 * (1 - k), -66 + i * 151, 58 * on, ry=4 - 4 * u)
        edge(r, 697, 121, 27, c='#382e19' if on > 0.4 else '#252525')
        line(r, -308, 0, 6, 45, c, z=6)
        text(r, s, -265, 0, 30, amber if on > 0.4 else gray, 'j', 'l', z=4)
        text(r, label, 297, -2, 42, amber if on > 0.4 else white, 'j', 'r', z=4)
        if on:
            glow(r @ T(-301, 0, 8), 143, amber, 0.24 * on)

def slider(t, b):
    u = b / 8
    k = sm((b - 2.25) / 1.76)
    banner('04', 'AI CHAT' if WORKFLOW else 'WHAT IF', '「急ぎの依頼を、もっと早く担当者へ」' if WORKFLOW else '即時通知のしきい値を下げると？', b)
    m = T(0, 52, 0, 22 - 17 * u, 9 - 17 * u, 3 - 6 * u, 0.95 + 0.04 * u)
    edge(m, 1420, 399, 76, 54, 11, c='#303030')
    if WORKFLOW:
        text(m, 'AIの提案例   /   即時通知の対象を広げる', -608,-110,37,white,'j','l',z=9)
    else:
        text(m, 'THRESHOLD', -608, -110, 28, gray, 'm', 'l', z=9, space=4)
    v = round(75 - k * 10)
    on = v <= 67
    c = red if on else amber
    text(m, str(v) + '%', 595, -116, 78, white, 'e', 'r', z=8)
    slab(m @ T(0, 22, 6), 1192, 42, 21, 6, 2, '#111111')
    slab(m @ T(0, 22, 7), 1160, 16, 8, 4, 2, '#525252')
    x = 290 - 580 * k
    slab(m @ T(-290 + x / 2, 22, 9) @ scale(580 + x, 13), 1, 1, 0.1, 0, 0, c, 2)
    for j in range(21):
        line(m, -580 + 58 * j, 100, 3, 26 if j % 5 == 0 else 10, gray, z=4)
        if j % 5 == 0:
            text(m, str(60 + j) + '%', -580 + 58 * j, 146, 24, silver, 'm', z=5)
    q = m @ T(x, 22, 42, rz=-128 * k)
    glow(q @ T(z=-31), 260, c, 0.35)
    disk(q, 58, 32, 8, '#e9e9e9', 1)
    disk(q @ T(z=5), 53, 7, 3, white, 2)
    draw(ring(42, 1.7), q @ T(z=6), '#c8c8c8', 1)
    disk(q @ T(z=8), 10, 3, 1, '#353535')
    text(I, '引き継ぎの必要性  67%   →   ', 114, 377, 43, white, 'j', 'r')
    text(I, '即時通知' if on else '要確認', 124, 375, 56, c, 'j', 'l')

def lift(m, name, crop, w, cut, amt, z=290):
    if amt <= 0:
        return
    (x, y, X, Y) = cut
    (u, v, U, V) = crop
    k = w / (U - u)
    cx = (x + X - U - u) * k * 0.5
    cy = (y + Y - V - v) * k * 0.5
    width = (X - x) * k
    height = (Y - y) * k
    r = m @ T(cx * (1 - amt * 0.155), cy * (1 - amt * 0.165), amt * z + 4, s=1 + 0.06 * amt)
    shade(r @ T(0, 10, -12), width * 1.59, height * 1.9, 0.96 * amt)
    slab(r @ T(z=-1), width + 4, height + 4, 15, 18, 3, '#8b8b8b', 1)
    slab(r, width, height, 13, 0, 0, white, 3, shot(name, cut))

def compare(t, b):
    u = b / 8
    m = T(0, 106, 0, 5 - 6 * u, -9 + 12 * u, 0, 0.95 + 0.046 * u + 0.041 * (1 - ease(b / 2)))
    monitor(m, 'change', 1440, (280, 125, 1272, 626), 18)
    lift(m, 'change', (280, 125, 1272, 626), 1440, (986, 310, 1254, 379), sm((b - 1.75) / 1.55) * sm((8.35 - b) / 1.4), 363)
    g.disable(gl.DEPTH_TEST)
    banner('05', 'PREVIEW', '4件中1件の分岐が変化。保存前に確認', b)

def testing(t, b):
    u = b / 8
    m = T(0, 102, 0, 4 - 4 * u, 8 - 12 * u, 0, 0.94 + 0.075 * u)
    monitor(m, 'results', 1340, (280, 237, 1272, 777), 14)
    lift(m, 'results', (280, 237, 1272, 777), 1340, (295, 242, 676, 458), sm((b - 1.75) / 1.6) * sm((8.3 - b) / 1.7), 299)
    g.disable(gl.DEPTH_TEST)
    banner('06', 'MOCK TESTS', 'しきい値を75%に戻すと、4件とも合格', b)

def integration(t, b):
    u = b / 12
    banner('07', 'ONE PROFILE', 'ひとつのプロファイルを、3つの環境で', b)
    m = T(-30, 113, 0, -9 + 12 * u, -16 + 24 * u, 1 - 3 * u, 0.97)
    for (i, c) in enumerate([white, white, white]):
        flow(m @ T(z=-80), -441, 0, 460, (i - 1) * 220, b - 0.65, c, 0.62 * i)
    k = ease((b + 0.05) / 2.1)
    q = m @ T(-431, 5, 0, rx=5, ry=-15 + 6 * u, rz=-5 + 7 * u, s=0.9 + k * 0.07)
    for i in [2, 1, 0]:
        h = sm((b - 0.18 * i) / 2.5) * (1 - sm((b - 9.3) / 2.7))
        r = q @ T(-40 * i * h, -59 * i * h, -(37 + 51 * h) * i, rz=-6 * i * h)
        edge(r, 505, 418, 57, 33, 7, '#2b2b2b' if i == 0 else '#393939')
    text(q, '{   }', 0, -50, 165, white, 'm', z=4)
    for i in range(3):
        h = ease((b - 0.75 - i * 0.23) / 1.15)
        disk(q @ T((i - 1) * 47, -44, 10), 11, 6, 2, [white, purple, mint][i], 2 if h > 0.5 else 0)
    text(q, '.decision.json', 0, 106, 42, silver, 'm', z=4)
    for (i, (s, label)) in enumerate([('GUI', '画面で試す'), ('MCP', 'AIエージェントから呼び出す'), ('CLI', 'スクリプトで実行する')]):
        k = ease((b - 1.4 - i * 0.88) / 1.7)
        r = m @ T(400 + 940 * (1 - k), (i - 1) * 220, 12, ry=14 * (1 - k))
        edge(r, 811, 177, 34, 26, 5)
        text(r, s, -342, -3, 61, white, 'm', 'l', z=4)
        line(r, -175, 0, 2, 65, '#636363', z=3)
        text(r, label, -128, -2, 35, white, 'j', 'l', z=5)

def closer(t, b):
    k = ease(b / 3.7)
    u = b / 9.34
    m = T(0, -111 + 101 * (1 - k), 0, 30 * (1 - k) - 6 + 6 * u, -51 + 53 * k, -22 * (1 - k), 0.59 + 0.055 * (1 - u) + 1.27 * (1 - k))
    emblem(m, 1, (1 - k) * 0.9)
    a = sm((b - 1.15) / 1.9)
    text(I, 'Decision Studio', 0, 127 + 65 * (1 - a), 103, white, 'e', 'c', a, space=-3)
    a = sm((b - 3.1) / 1.28)
    if STORY:
        text(I, 'AIの判断基準を、あなたの手で。', 0, 269 + 23 * (1 - a), 55, white, 'j', 'c', a, space=2)
    else:
        text(I, 'いつもの仕事に、AIの判定を組み込む。' if WORKFLOW else 'AIの判断基準を、チームで共有。', 0, 258 + 23 * (1 - a), 41, silver, 'j', 'c', a, space=1)

def batch(t, b):
    """Apply the revised 65% threshold to three sample inputs."""
    u = b / 8
    banner('05', 'BATCH', '届いた問い合わせを、まとめて振り分ける', b)
    m = T(0, 102, 0, 6 - 8*u, -9 + 16*u, 1-2*u, .96)
    rows = [('管理者権限の変更', '即時通知', red),
            ('営業時間の質問', '自動返信', mint),
            ('二重請求の返金依頼', '即時通知', red)]
    for i, (subject, outcome, col) in enumerate(rows):
        y = (i-1)*212
        k = ease((b-.32*i)/1.55)
        reveal = ease((b-1.2-i*.77)/1.4)
        flow(m @ T(z=-45), -105, y, 465, y, b, col, .52*i)
        q = m @ T(-363-900*(1-k), y, 0, ry=22*(1-k))
        edge(q, 795, 160, 32)
        letter(q @ T(-270, 0, 22, s=.225))
        text(q, subject, -158, 0, 44, white, 'j','l',z=7)
        r = m @ T(479 + 94*(1-reveal), y, 18, ry=-16*(1-reveal))
        edge(r, 508, 149, 33, c='#2f2222' if col==red else '#192d26')
        line(r,-201,0,6,55,col,reveal,z=3)
        text(r, outcome, 10, 0, 51, col, a=reveal, z=4)
    text(I, '判定例   /   即時通知の基準 65%', 0, 473, 25, gray, a=sm(b))


def examples(t, b):
    banner('06', 'USE CASES', 'こんな業務にも、AIの判定を', b)
    for i, (label, top, lower, tint) in enumerate([
        ('障害報告', '不具合？', '機能要望？', amber),
        ('コードレビュー', 'マージ前に', '追加確認が必要？', purple),
        ('コマンド実行', '実行しても', '安全？', mint),
    ]):
        k = ease((b-i*.68)/2)
        q = T(565*(i-1), 91 + 870*(1-k), 12*sin(b*.67+i),
              rx=24*(1-k), ry=(1-i)*13+4*sin(.65*b), rz=(i-1)*2, s=.97)
        edge(q, 510, 574, 56, 36, 8)
        icon = q @ T(0,-142,12)
        if i == 0:
            draw(ring(66, 6),icon,tint,2)
            text(icon, '!', 0, -4, 88, tint, 'e', z=3)
        elif i == 1:
            for x in [-1,1]:
                wire(icon,[(x*44,-48,0),(x*90,0,0),(x*44,48,0)],7,tint,2)
            wire(icon,[(15,-59,0),(-15,59,0)],6,tint,2)
        else:
            wire(icon,[(-63,-49,0),(-9,0,0),(-63,49,0)],7,tint,2)
            wire(icon,[(6,49,0),(78,49,0)],7,tint,2)
        text(q,label,0,-5,34,tint,z=6)
        text(q,top,0,99,45,white,z=6)
        text(q,lower,0,167,45,white,z=6)


def access(t, b):
    """The two callers converge on one decision profile."""
    banner('07', 'DECISION STUDIO', '同じ判定を、画面からも、Claude Codeからも', b)
    m = T(0, 96, 0, 3-6*b/12, -6+12*b/12, 0, .97)
    for i, delay in enumerate([.15, 3.2]):
        y = -180+360*i
        k = ease((b-delay)/1.65)
        if k <= 0:
            continue
        flow(m @ T(z=-28), -170, y, 505, 0, b, white, delay+.42)
        q = m @ T(-444-960*(1-k), y, 18, ry=8*(1-k))
        edge(q, 797, 285, 38, 30, 6)
        if not i:
            text(q, 'Decision Studio の画面',0,-61,40,white,z=4)
            slab(q @ T(0,44,9),550,85,17,8,3,silver,2)
            text(q, '判定を実行',0,44,39,'#171717',z=15)
        else:
            text(q,'Claude Code',0,-60,53,white,'e',z=5)
            text(q,'「この問い合わせを判定して」',0,43,38,silver,z=5)
            label = m @ T(149,116,40)
            edge(label,202,84,24,14,4)
            text(label,'MCP',0,-1,40,white,'m',z=7)
    q = m @ T(528, 0,0,ry=-7+6*b/12)
    emblem(q @ T(0,-101,0),.58)
    text(q,'問い合わせ振り分け',0,96,42,white,z=4)
    text(q,'共通の判定ルール',0,167,33,gray,z=4)
    text(I,'Claude Code からは MCP 経由で呼び出す',0,476,31,silver,a=sm((b-3.15)/1.3))


def chat_demo(b):
    # Reveal the actual user bubble, reply and proposal in three separate beats.
    monitor(T(0, 0, -460, ry=-9, s=1.36), 'ja', 1830)
    shade(T(z=-90), 3390, 2120, .89)
    enter = ease(b/1.35)
    m = T(0, 45+1150*(1-enter), ry=12*(1-enter), s=.97+.055*cl(b/10))
    edge(m, 1218, 820, 40, 23, 6, '#141414')
    for top, bottom, delay in [(0,132,0), (132,246,2.6), (246,596,4.55)]:
        a = ease((b-delay)/1.05)
        if a:
            img = shot('chat-demo',(0,top,878,bottom))
            slab(m @ T(0,(top+bottom-596)*.65+30*(1-a),5), 878*1.3,
                 (bottom-top)*1.3,0,0,0,white,3,img,a)
    text(I,'AIチャットで、振り分けの基準を調整',0,-442,55,white,a=enter)
    text(I,'会話例',765,452,25,gray,a=enter)
    # Highlight review, before cutting to a simulation of the proposed change.
    click = sm((b-7.5)/1.4)
    if click:
        q = m @ T(420-220*click,416-136*click,10)
        glow(q,145,'#ffffff',.34*click)
        disk(q,14,4,1,'#1a1a1a',3)
        draw(ring(18,2),q @ T(z=3),white,3,a=click)
        ripple = cl((b-8.95)/.92)
        draw(ring(20,1.2),q @ T(z=4,s=1+3*ripple),'#1a1a1a',3,a=1-ripple)


def changed_route(b):
    # Match the vertical offset caused by the unsaved-changes bar.
    k = ease(b/1.3)
    m = T(540*(1-k), 46, ry=-17*(1-k), s=.91+.095*cl(b/5))
    crop = (280,260,1272,572)
    monitor(m,'change',1630,crop,16)
    lift(m,'change',crop,1630,(985,309,1254,380),sm((b-.65)/1.45),298)
    text(I,'同じ問い合わせ。変わるのは、振り分け先。',0,-369,62,white)
    text(I,'要確認',-329,405,58,amber)
    text(I,'→',-108,405,48,gray)
    text(I,'担当者に即時通知',230,405,58,red)


def verify(b):
    # Captured from the test table with the CLI's two mock suite results.
    changed = b >= 2.5
    name = 'tests-65' if changed else 'tests-75'
    intro = ease(b/1.1)
    m = T(0, 68+1010*(1-intro), ry=6*(1-intro), s=.96+.06*cl(b/9.5))
    crop = (0,0,994,395 if changed else 360)
    monitor(m,name,1630,crop,14)
    if changed:
        lift(m,name,crop,1630,(15,217,979,317),sm((b-3.9)/1.65),170)
    text(I,'保存する前に、4件のテストで確認。',0,-405,65,white)
    text(I,'変更前   75%' if not changed else '変更後   65%',0,-307,39,
         red if changed else gray)
    a = ease((b-3.5)/1.2)
    text(I,'元の想定と異なるのは、管理者権限の変更だけ。',0,458,38,white,a=a)


def agent_call(b):
    text(I,'同じルールを、Claude Codeからも。',0,-395,72,white)
    a = ease(b/1.8)
    q = T(-270-1530*(1-a),36,ry=-7+8*cl(b/12))
    edge(q,1120,512,33,28,5,'#161616')
    for i,c in enumerate([red,amber,mint]):
        disk(q @ T(-498+i*36,-202,8),9,3,1,c,2)
    text(q,'Claude Code',0,-207,34,silver,'m',z=4)
    line(q,0,-152,1116,2,'#3c3c3c',z=4)
    text(q,'>',-501,-56,48,white,'m','l',z=4)
    cmd = '今日中の管理者権限変更、どこに回す？'
    n = int(cl((b-1.1)/3.1)*len(cmd))
    if n:
        text(q,cmd[:n],-443,-55,46,white,align='l',z=4)
    if b < 4.8:
        line(q,-439+46*n,-52,4,52,white,z=5)
    ping = ease((b-4.2)/1.7)
    flow(T(z=-22),237,36,633,36,b,white,4.25)
    text(I,'MCP',419,-28,35,silver,'m',a=ping)
    mark = T(653,36,ry=-26+26*ping,s=.74+.08*ping)
    emblem(mark)
    text(I,'Decision Studio',648,270,40,white,'e')
    a = ease((b-6.35)/.86)
    text(q,'引き継ぎ',-494,113,35,gray,align='l',a=a,z=5)
    text(q,'67%',-311,110,53,white,'e','l',a=a,z=5)
    text(q,'→',-144,110,42,gray,a=a,z=5)
    text(q,'担当者に即時通知',-51,110,56,red,align='l',a=a,z=5)
    text(I,'呼び出し例   /   問い合わせ振り分け   /   即時通知の基準 65%',0,449,30,gray)


def story(t, b):
    from inbox import flood, dispatch
    if b < 12:
        flood(t,b)
    elif b < 16:
        opener(t, (b-12)*2.4)
    elif b < 22:
        screen(t, (b-16)*8/6)
    elif b < 32:
        dispatch(t,b,False)
    elif b < 42:
        chat_demo(b-32)
    elif b < 50:
        dispatch(t,b,True)
    elif b < 54.5:
        changed_route(b-50)
    elif b < 64:
        verify(b-54.5)
    else:
        agent_call(b-64)


def render(t):
    begin(t)
    b = max(0, st.beat)
    j = int(b / 8)
    if STORY and b < 76:
        story(t, b)
    elif b >= 76:
        closer(t, b - 76)
    elif b >= 64:
        (access if WORKFLOW else integration)(t, b - 64)
    else:
        scenes = [opener, screen, incoming, questions, gate, slider, batch if WORKFLOW else compare, examples if WORKFLOW else testing]
        scenes[j](t, b % 8)
    return finish(t, sm((t + 0.065) / 0.39) * sm((47.33 - t) / 0.81))

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    global WORKFLOW, STORY
    versions = parser.add_mutually_exclusive_group()
    versions.add_argument('--pipeline', action='store_true', help='Follow expense claims through a branching pipeline')
    versions.add_argument('--prism', action='store_true', help='Prism: follow an incident and test a change in notification policy')
    versions.add_argument('--blender', action='store_true', help='Composite the Blender Cycles passes with the extended decision flow')
    versions.add_argument('--flow', action='store_true', help='Follow the outage through the decision flow in close-up')
    versions.add_argument('--refined', action='store_true', help='Render the revised film with hinged mail and animated test results')
    versions.add_argument('--film', action='store_true', help='Render the product film with stereo sound design')
    versions.add_argument('--story', action='store_true', help='Render the 100-inquiry story cut')
    versions.add_argument('--workflow', action='store_true', help='Render the business workflow cut')
    versions.add_argument('--original', action='store_true', help='Render the first version without kick sync')
    parser.add_argument('--uhd', action='store_true', help='Render natively at 3840x2160 (60 fps)')
    parser.add_argument('--frame', type=float, help='Preview a frame at a time in seconds')
    parser.add_argument('--out', type=Path, default=ROOT / 'output', help='Output directory')
    args = parser.parse_args()
    if args.uhd:
        st.set_resolution(3840, 2160)
    WORKFLOW = args.workflow
    STORY = args.story
    st.ORIGINAL = args.original
    args.out.mkdir(parents=True, exist_ok=True)
    name = 'Decision-Studio-Story' if STORY else 'Decision-Studio-Workflow' if WORKFLOW else 'Decision-Studio' if args.original else 'Decision-Studio-Sync'
    render_frame = render
    expanded = args.flow or args.blender or args.prism or args.pipeline
    if args.pipeline:
        import pipeline_film as film
        name = 'Decision-Studio-Pipeline'
        render_frame = film.Pipeline(preview=args.frame is not None).render
    elif args.prism:
        import prism as film
        name = 'Decision-Studio-Prism'
        render_frame = film.Prism(preview=args.frame is not None).render
    elif expanded:
        import flow as film
        name = 'Decision-Studio-Flow'
        render_frame = film.render
        if args.blender:
            import cinema
            if args.frame is None:
                cinema.prepare()
            name = 'Decision-Studio-Sapphire'
            render_frame = cinema.Compositor(preview=args.frame is not None).render
    elif args.refined:
        import refined as film
        name = 'Decision-Studio-Refined'
        render_frame = film.render
    elif args.film:
        import film
        name = 'Decision-Studio-Film'
        render_frame = film.render
    if args.uhd:
        name += '-4K'
    fps = 60
    frames = 2840 + (film.HOLD_FRAMES if expanded else 0)
    if args.frame is not None:
        if not 0 <= args.frame < frames/fps:
            parser.error(f'Frame must be within the {frames/fps:.2f} second timeline')
        path = args.out / f'{name}-{args.frame:g}s.png'
        Image.frombytes('RGB', (st.W, st.H), render_frame(args.frame)).save(path)
        print(path)
        return
    output = args.out / (name + '.mp4')
    if args.film or args.refined or expanded:
        import soundtrack
        with tempfile.TemporaryDirectory(dir=args.out) as tmp:
            mix = Path(tmp) / 'mix.wav'
            if args.prism or args.pipeline:
                film.mix_audio(mix)
            else:
                soundtrack.build(mix, film.landing_cues(), refined=args.refined or expanded,
                                 flow=film if expanded else None, sapphire=args.blender)
            encode(output, render_frame, mix, fps, frames)
    else:
        encode(output, render_frame, ROOT / 'Reveal Mode.mp3', fps, frames)


def encode(output, render_frame, music, fps, frames):
    cmd = [
        ffmpeg(), '-v', 'error', '-y', '-f', 'rawvideo', '-pixel_format', 'rgb24',
        '-video_size', f'{st.W}x{st.H}', '-framerate', str(fps), '-i', '-',
        '-i', str(music), '-map', '0:v:0', '-map', '1:a:0',
        '-vf', 'scale=out_color_matrix=bt709:out_range=tv,format=yuv420p',
        '-c:v', 'libx264', '-threads', '10', '-preset', 'fast', '-crf', '15',
        '-color_primaries', 'bt709', '-color_trc', 'bt709', '-colorspace', 'bt709',
        '-c:a', 'aac', '-b:a', '256k', '-movflags', '+faststart',
        '-metadata', 'title=Decision Studio', '-metadata', 'comment=Music: Reveal Mode',
        str(output),
    ]
    start = time.monotonic()
    with subprocess.Popen(cmd, stdin=subprocess.PIPE) as proc:
        for i in range(frames):
            proc.stdin.write(render_frame(i/fps))
            if i % 240 == 0:
                print(f'{i}/{frames}  {time.monotonic()-start:.1f}s', flush=True)
    if proc.returncode:
        raise subprocess.CalledProcessError(proc.returncode, cmd)
    print(output)


if __name__ == '__main__':
    main()
