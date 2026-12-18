"""Choreography for the 100 example messages in the story cut."""
from studio import (
    I, T, scale, pi, sin, cos, sm, ease, cl, mix, exp, draw, cord, slab, glow,
    shade, text, g, gl, white, silver, gray, red, mint, amber, response,
)


def envelope(m, tint, dark=False):
    """A folded, bevelled envelope. Each instance uses the same cached meshes."""
    slab(m, 58, 40, 7, 6, 1.9, tint, 0 if dark else 2)
    draw(cord(((-25, -15, 0), (0, 4, 0), (25, -15, 0)), 1.65),
         m @ T(z=1), '#d9dce3' if dark else '#17191f', 3)


def flood(t, b):
    # Start inside a stack, then pull back through the incoming mail.
    kick, _ = response(t)
    pull = ease(b / 7.9)
    away = sm((b - 10.6) / 1.4)
    wall = T(0, 0, 1080 * (1-pull) - 200 * away, rx=16-13*pull,
             ry=-29+23*pull, rz=-16+10*pull+2*sin(t), s=1.58-.58*pull)
    for i in range(100):
        row, col = divmod(i, 10)
        seed = (i * 37 % 101) / 100
        fly = 1 - ease((b + 1.5 - 5.8*seed) / 2.5)
        x = (col-4.5)*222 + 63*(row%2-.5)
        y = (row-4.5)*154 - 14*b + 77
        depth = 80*sin(8*seed + t) + 1520*fly + 1740*away*(.75+seed*.5)
        m = wall @ T(x, y, depth, 14*cos(seed*13+t)+80*fly,
                     24*sin(seed*8+t)+58*fly, 9*sin(i+t)+72*fly, 2.95)
        envelope(m, '#45474d', True)
        if seed < min(.96, b*.15):
            slab(m @ T(24,-16,4), 10,10,5,3,1,red,2)
    g.disable(gl.DEPTH_TEST)
    a = sm((t-.35)/.72)
    shade(I, 2640, 1650, (.67 + .21*sm((b-7)/.96))*a)
    if b < 8:
        count = min(100, int(100*cl(b/6.9)**1.22)+1)
        size = 1 + .13*exp(-5*abs(b-6.9))
        q = T(0, 38*(1-a), s=size)
        text(q, '今日の問い合わせ', 0,-172,54,white,a=a,space=4)
        text(q, str(count), -45, 29, 266, white,'e',a=a,space=-9)
        text(q, '件', (len(str(count))*72)-14, 92, 70,white,a=a)
    else:
        q = T(s=1+.016*kick+.035*(b-8))
        text(q,'その振り分け、',0,-78,74,silver,space=2)
        a = ease((b-8.55)/.75)
        text(q,'毎回手作業ですか？',0,57+42*(1-a),100,white,a=a,space=2)


# The two moving boundaries are 15 points apart, as in the sample profile.
# The 100 illustrative scores are independent of the four mock tests.
# Allocate the fixed slots first. Only the 28 messages changing lanes take flight.
SCORES = (*range(10,42), *range(60,65), *range(60,65), *range(60,65), 64,
          *range(75,99), *range(59,49,-1), *range(74,64,-1), *range(72,64,-1))
COLORS = (mint, amber, red)
NAMES = ('自動返信', '要確認', '即時通知')


def layout(threshold):
    slots = [0,0,0]
    result = []
    for score in SCORES:
        lane = int(score >= threshold-15) + int(score >= threshold)
        row, col = divmod(slots[lane], 7)
        slots[lane] += 1
        result.append((lane, (lane-1)*566+(col-3)*68, -56+row*53))
    return result


BEFORE, AFTER = layout(75), layout(65)


def dispatch(t, b, replay):
    """Repeat the same composition so changes can be tracked across the chat."""
    local = b - (42 if replay else 22)
    move = sm((local-2)/2.8) if replay else 0
    threshold = round(75 - 10*move)
    pop = sm((local-4.2)/.75) if not replay else 1
    kick, _ = response(t)
    title = '即時通知の基準' if replay else 'AIが問い合わせを振り分ける'
    if replay:
        text(I,title,-782,-387,52,white,align='l')
        text(I,f'{threshold}%',786,-391,98,red,'e','r')
        slab(T(155,-380),710,12,6,0,0,'#54545a',3)
        x = 330 - 350*move
        slab(T((x-200)/2,-380,1) @ scale(x+200,12),1,1,0,0,0,red,3)
        for step in range(5):
            text(I,f'{60+step*5}%',-195+175*step,-330,25,gray,'m')
        glow(T(x,-380,4),208,red,.38+.15*kick)
        slab(T(x,-380,5),50,50,25,12,4,white,2)
    else:
        text(I,title,0,-382,70,white,space=1)

    counts = [0,0,0]
    for i, (score, start, end) in enumerate(zip(SCORES,BEFORE,AFTER)):
        src,x,y = start
        dst,X,Y = end
        seed = ((i*37)%101)/100
        enter = 1 if replay else sm((local-.12-seed*2.8)/1.22)
        if enter <= 0:
            continue
        if enter > .77:
            counts[int(score >= threshold-15)+int(score >= threshold)] += 1
        crossing = src != dst
        distance = (74 if src == 1 else 59) - score
        flight = sm((local-1.55-distance*.18-.16*seed)/2.12) if replay and crossing else move
        arc = sin(pi*flight) if crossing else 0
        x = mix(x,X,flight)
        y = mix(y,Y,flight) - arc*(70+88*seed)
        x = mix((seed-.5)*2500,x,enter)
        y = mix(810+200*seed,y,enter)
        z = 180*arc + (1-enter)*480
        m = T(x,y,z,rx=(1-enter)*62+arc*15,ry=arc*30,rz=-arc*15+38*(seed-.5)*(1-enter),
              s=.96+.24*arc)
        color = COLORS[dst if flight >= .5 else src]
        if arc > 0:
            glow(m @ T(z=-6),152,color,.32*arc)
        envelope(m,color if enter > .64 else silver)
    for i, (name,color,n) in enumerate(zip(NAMES,COLORS,counts)):
        x = (i-1)*566
        text(I,name,x-233,-175,46,color,align='l')
        text(I,str(n),x+228,-185,84,white,'e','r')
        slab(T(x,-115),466,2,0,0,0,color,3,a=.42)
    if pop > 0:
        g.disable(gl.DEPTH_TEST)
        q = T(0,352+(1-pop)*45)
        on = threshold <= 67
        color = red if on else amber
        shade(q,2350,274,.86*pop)
        text(q,'今日中に管理者権限を変更したい',-790,1,45,white,align='l',a=pop)
        text(q,'引き継ぎの必要性',116,-35,26,gray,a=pop)
        text(q,'67%',116,17,57,white,'e',a=pop)
        text(q,'→',310,0,49,gray,a=pop)
        text(q,'即時通知' if on else '要確認',590,0,64,color,a=pop)
    if replay:
        a = ease((local-4.8)/.82)
        glow(T(591,346,3),460,red,.18*a)
        text(I,'100件の振り分け例',0,475,26,gray,a=1-a)
        text(I,'即時通知は24件から42件に。',0,462+18*(1-a),38,white,a=a)
    else:
        text(I,'100件の振り分け例',0,475,26,gray,a=sm(local-3.9))
