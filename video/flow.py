"""Track TC-04 across the real decision graph. Times are beats of Reveal Mode."""
from math import exp, pi, sin

import optics
import refined as r
from film import BEAT, ICE, MILK, STEEL, SUB, bar, disc, label, monitor, shine, wire
from studio import I, T, cl, ease, g, glow, mix, p, rgb, scale, shade, shot, slab, sm, white


# Edit points on the original music timeline. The extra two bars of
# overview are inserted after the close-ups, without retiming later shots.
HOLD_FRAMES = round(8*BEAT*60)
HOLD = HOLD_FRAMES/60
EDITS = ((24, 32, r.sorting), (38, 42, r.chat), (48, 50, r.tests),
         (56, 58, r.other_uses), (64, 64, r.agent))


def seconds(beat):
    return .095 + BEAT*beat


def retime(t):
    beat = (t-.095)/BEAT
    if beat < 23.5 or beat >= 64:
        return t
    for (old, new, _), (end, cut, _) in zip(EDITS, EDITS[1:]):
        if beat < end:
            return seconds(new + (beat-old)*(cut-new)/(end-old))
    return t


def landing_cues():
    for t, pan in r.landing_cues():
        yield retime(t)+HOLD, pan


# Coordinates of the four node centres in outage-flow.png, normalised to
# 1800 units across. The three connections use the same cubic as the UI.
NODES = ((175, 333, 282, 209), (623, 171, 446, 132),
         (1064, 333, 267, 209), (1523, 171, 484, 132))
TRAVEL = ((5.58, 7.04), (8.36, 9.91), (11.29, 12.78))
CYAN = '#74d9ff'
CORAL = '#ff747b'


def sound(air, note, click, impact):
    for i, (start, stop) in enumerate(TRAVEL):
        at = seconds(16+stop-.11)
        air(seconds(16+(start+stop)*.5), .76, .022, .95, 2480)
        click(at, .27, .071)
        note(at, (440, 587.33, 880)[i], .071, .73, .24)
    impact(seconds(28.68), .083)
    note(seconds(28.93), 1174.66, .055, .82, .35)
    air(seconds(30.52), .89, .025, -.83)
    for i in range(3):
        note(seconds(33+2*i), (440,587.33,880)[i], .036, .57, (i-1)*.52)


def cable(i, u):
    x, y, w, _ = NODES[i]
    xx, yy, ww, _ = NODES[i+1]
    x0, x1 = x+w/2, xx-ww/2
    return mix(x0, x1, .5*u*(3-3*u+2*u*u)), mix(y, yy, sm(u)), 7


PATHS = [tuple(cable(i, j/64) for j in range(65)) for i in range(3)]


def signal(world, i, u, reveal, flare=1):
    color = CORAL if i == 2 else CYAN
    wire(world, PATHS[i], 2.5, color, a=(.24+.65*u)*reveal)
    if 0 < u < 1:
        # Follow the bend, leaving a short train of highlights on the cable.
        k = sin(pi*u)**.6
        for j in range(10):
            pos = world @ T(*cable(i, cl(u-.018*j)))
            glow(pos, 34-j*2, color, k*(1-j/10))
        pos = world @ T(*cable(i, u))
        glow(pos, 125, color, .86*k)
        shine(pos @ T(z=2), white, .64*k*flare)
        disc(pos @ T(z=5, s=k), 5.3, white)


def face(world, i, lift, b, close, envelope=r.mail):
    x, y, w, h = NODES[i]
    col = CORAL if i in (0, 3) else CYAN
    q = world @ T(x, y, 6+21*lift) @ scale(1,1,.1+.9*lift)
    shade(world @ T(x, y+14, 4), w*1.42, h*1.75, .95*lift)
    glow(world @ T(x, y, 5) @ scale(w/h, 1), 2*h, col, .31*lift)
    slab(q @ T(z=-3), w+3, h+3, 21, 10, 3, STEEL, 6, a=close)
    slab(q @ T(z=-1), w, h, 20, 5, 1.7, col, 2, a=close)
    slab(q, w-2, h-2, 19, 3, 1, '#241323' if i == 3 else '#09152c', 8, a=close)
    if i == 0:
        # Keep the halo parallel to the card. Only the envelope tilts, with
        # its entire shell between the halo and the UI crossfade at z=37.
        anchor = q @ T(0, -33, 1)
        glow(anchor, 182, CORAL, .38)
        envelope(anchor @ T(z=23, ry=-10+8*r.tween(b,4,12), rz=-7+3*sin(b), s=.44), r.RED)
        label(q, '全サービス停止', 0, 48, 30, MILK, 'black')
    elif i == 1:
        label(q, '引き継ぎの必要性', -192, -10, 25, MILK, 'bold', 'l')
        label(q, '98%', 191, -15, 54, CYAN, 'e', 'r', track=-2)
        amt = .98*ease((b-6.46)/1.38)
        bar(q, 0, 32, 378, 4, '#374c6d')
        bar(q, -189+189*amt, 32, 378*amt, 4, CYAN, 2)
        glow(q @ T(-189+378*amt, 32, 4), 56, CYAN, .9)
    elif i == 2:
        for dx, title, value, color in ((-67,'判定値','98%',CYAN), (67,'通知基準','75%',MILK)):
            label(q, title, dx, -46, 20, color, 'bold')
            label(q, value, dx, 6, 46, color, 'e', track=-2)
        label(q, '≥', 0, 8, 30, SUB, 'bold')
        u = r.tween(b,9.82,10.96)
        bar(q, 0, 60, 192, 3, '#405571')
        bar(q, -96+94*u, 60, 188*u, 3, CYAN, 2)
        bar(q, 48, 60, 2, 16, MILK, 3)
        glow(q @ T(-96+188*u, 60, 5), 56, CYAN, .8)
    else:
        hot = exp(-5*(b-12.87)**2)
        anchor = q @ T(-164, 0, 1)
        glow(anchor, 182+30*hot, CORAL, .32+.24*hot)
        envelope(anchor @ T(z=21, ry=-8, rz=-6+3*sin(b), s=.36+.035*hot), r.RED)
        label(q, '担当者に即時通知', -92, -4, 38, '#ff9699', 'black', 'l', track=-1)
    # Return each overlay to its own native UI tile as the view widens.
    if close < 1:
        k = 3736/3600
        crop = tuple(round(v*k) for v in (x-w/2,y-h/2,x+w/2,y+h/2))
        # Fade through the card surface so the two sets of labels never stack.
        cover = sm((.75-close)/.15)
        if .45 < close < .75:
            slab(q @ T(z=36), w+5, h+5, 18, 0, 0, '#241323' if i == 3 else '#09152c', 3, a=cover)
        blend = sm((.60-close)/.15)
        slab(q @ T(z=37), w+5, h+5, 18, 0, 0, white, 3, shot('outage-flow',crop), blend)
    if lift < 1:
        slab(q @ T(z=38), w+5, h+5, 18, 0, 0, '#040b1b', 3, a=.86*(1-lift)*close)


def roadmap(b, steps, close, *, start=4.11):
    # Overlay stays flat while the graph turns beneath it.
    g.depth_func = '1'
    a = ease((b-start)/.77)*sm((close-.55)/.45)
    shade(T(0,-612), 4000, 835, .91*a)
    shade(T(0,661), 4000, 837, .95*close*ease((b-4.25)/.8))
    for i, s in enumerate(('入力', 'AIの判定', '基準と比較', '振り分け')):
        x = (i-1.5)*393
        active = steps[i]-steps[i+1]
        c = CORAL if i == 3 else ICE
        label(I, s, x, -400, 47, SUB, 'bold', alpha=a*(.69+.31*active))
        label(I, s, x, -400, 47, MILK, 'bold', alpha=a*active)
        if i < 3:
            bar(I, x+196, -397, 87, 3, SUB, a=.5*a)
            bar(I, x+153+43*steps[i+1], -397, 87*steps[i+1], 3, c, a=a)
        bar(I, x, -338, 92*active, 5, c, a=a)
    label(I, '判定フローの例', 0, 446, 34, SUB, 'medium', alpha=ease((b-4.42)/.98))
    k = sm((.5-close)/.45)
    label(I,'サービス停止の報告は、',126,-397+36*close,76,MILK,'black','r',k)
    label(I,'すぐに担当者へ。',126,-397+36*close,76,CORAL,'black','l',k)
    g.depth_func = '<='


def overview(world, b):
    # Keep the text still. Each bridge lights once, from input to route,
    # leaving the last part of the shot clear for reading.
    for i in range(3):
        u = r.tween(b, 15.8+2*i, 17+2*i)
        if 0 < u < 1:
            signal(world, i, u, sin(pi*u), flare=.18)
    hit = exp(-3*(b-21)**2)
    glow(world @ T(1523,171,10) @ scale(2.8,1), 200, r.RED, .18+.26*hit)


def product(t, b, art=None, *, kick_time=None, overlay_type=False, reflections=False):
    r.stage(t, intensity=1.45, kick_time=kick_time)
    pan = r.brand(b, art.title if art else r.icon, draw_type=not overlay_type)
    if not pan:
        return 0, .4, 0
    moves = [r.tween(b, start, end) for start, end in TRAVEL]
    steps = [1, *moves, 0]
    weights = [steps[i]-steps[i+1] for i in range(4)]
    reveal = r.tween(b, 13.78, 15.17)
    close = 1-reveal
    # Dolly out slightly in each bend so the departing and arriving ports
    # stay visible. Move the camera target along with the travelling light.
    turn = sum(sin(pi*u) for u in moves)
    x, y = (sum(n[j]*w for n,w in zip(NODES, weights)) for j in (0,1))
    z = sum(w*s for w,s in zip(weights, (2.81, 2.58, 2.85, 2.53)))
    z = mix(z-.84*turn, .94, reveal)
    q = T(0, 1190*(1-pan)+27*reveal, -85*(1-pan), rx=(5+9*(1-pan))*close,
          ry=(-11+1.32*(b-4)+6*turn)*close, rz=-1.8*turn, s=z)
    world = q @ T(-mix(x,900,reveal), -mix(y,305.5,reveal))
    screen = world @ T(900,305.5)
    monitor(screen, 'outage-flow', 1800)
    slab(screen @ T(z=3), 1800, 611, 20, 0, 0, '#040b1b', 3, a=.79*close)
    for i, (start, end) in enumerate(TRAVEL):
        u = r.tween(b, start+.19, end-.15)
        signal(world, i, u, close)
        if reflections and start < b < end+.47:
            # The passing source reflects off the near edge and the lettering.
            # Let it travel just inside the receiving card and decay there.
            settle = r.tween(b, end-.15, end+.47)
            point = world @ T(*cable(i, u)) @ T(66*settle, 0, 23)
            energy = r.tween(b, start, start+.26)*(1-settle)*close
            p['guidePosition'].value = tuple(point[:2,3])
            p['guideLight'].value = tuple(energy*v for v in rgb(CORAL if i==2 else CYAN))
    if close:
        try:
            for i, w in enumerate(weights):
                face(world, i, sm(w*1.85)*close, b, close, art.urgent if art else r.mail)
        finally:
            if reflections:
                p['guideLight'].value = (0.,0.,0.)
    if not close:
        overview(world, b)
    else:
        glow(world @ T(1523,171,10) @ scale(2.8,1), 200, r.RED, .18*reveal)
    # Let the logo clear the top edge before the first step appears.
    roadmap(b, steps, close, start=4.3 if overlay_type else 4.11)
    focus = r.tween(pan, .64, 1) if overlay_type else 1
    return 27*z*close*focus, mix(.4, 85*close, focus), .23*(turn+sin(pi*reveal))


def render(t, art=None):
    overview_end = seconds(32)+HOLD
    flash = max(0,1-abs(t-overview_end)/.16)**3
    in_product = t < overview_end
    if not in_product:
        t -= HOLD
    beat = (t-.095)/BEAT
    if beat < 16 or beat >= 64:
        return r.render(t, art)
    if in_product:
        camera = lambda s: product(s, (s-.095)/BEAT-16, art)
    else:
        i = max(j for j, (_,cut,_) in enumerate(EDITS) if beat >= cut)
        old, start, scene = EDITS[i]
        end, cut, _ = EDITS[i+1]
        speed = (end-old)/(cut-start)
        def camera(s):
            b = ((s-.095)/BEAT-start)*speed
            if scene is r.sorting:
                return scene(s, b, frame_beat=(beat-start)*speed, route_art=art.route if art else None)
            if scene is r.tests and art:
                return scene(s, b, art.urgent)
            if scene is r.other_uses and art:
                return scene(s, b, art.tool)
            return scene(s, b)
    flash += sum(max(0,1-abs(t-seconds(at))/.16)**3 for at in (16,50,58))
    fast = any(a < beat < z for a,z in ((16,17.76),(19.54,20.92),(21.5,23.1),
               (24.3,26),(27.25,28.8),(29.8,31.5),(41.36,43.1),(49.3,50.94),(57.26,59.18),(63.38,64)))
    return optics.render(t, camera, 10 if fast else 4, .16*flash)
