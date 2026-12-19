"""Decision Studio, revised 47-second cut. Local times are beats of Reveal Mode."""
from math import sin, cos, exp, pi
from functools import lru_cache
import optics
from studio import (T, I, scale, cl, sm, ease, mix, p, target, g, gl, slab, shade,
                    glow, shot, response, white)
from film import (BEAT, bar, disc, wire, arc, label, shine, chrome, monitor,
                  MILK, ICE, INK, STEEL, SUB)
from inbox import BEFORE

MINT, GOLD, RED = '#41ebbe', '#ffc452', '#ff6367'
BLUE = '#215ce5'
ROUTES = ((MINT, '営業時間の質問', '自動返信'),
          (GOLD, '管理者権限の変更', '要確認'),
          (RED, '全サービスの停止', '担当者に即時通知'))

# A moving caustic with a broad, defocused reflection and a fine glass edge.
sky, sky_pass = optics.screen("""
uniform float hit, daylight, intensity;
float bell(float x){return exp(-x*x);}
void main(){
 vec2 p=(uv-.5)*vec2(1.778,1.);
 vec3 frost=vec3(.855,.911,.994)-vec3(.1,.065,.016)*dot(p,p);
 frost+=.085*bell((p.x-.23)*2.+p.y*.46)+.045*sin(4.*p.x-p.y*6.+t);
 vec3 blue=vec3(.15,.43,.98);
 vec3 c=vec3(.009,.021,.056)+vec3(.083,.142,.26)*bell(2.1*length(p-vec2(.54,-.42)));
 c+=vec3(.032,.095,.215)*bell(2.4*length(p-vec2(-.57,.48)));
 float x=p.x+.09*sin(.48*t);
 float y=p.y+.4*p.x+.175*sin(4.*x+.36*t)+.053*sin(6.3*x-.22*t);
 vec3 light=vec3(0);
 for(int i=0;i<3;i++){
   float a=float(i);
   float d=y+(.18+.13*cos(2.*x+.34*t))*a-.16+.09*sin(3.4*x+a+t*.41);
   float power=(.51+.47*sin(3.4*x-1.98*a-.65*t))*(.78+.12*hit);
   vec3 tint=mix(blue,vec3(.15,.83,1.),.31+.29*sin(a+2.*x));
   float line=bell(d*390.)+.27*bell(d*89.);
   float v=d*(88.+27.*cos(4.*x+.35*t))+a;
   float fibre=.55+.45*cos(6.283*v);
   light+=tint*power*(.13*line+.18*bell(8.*d)*smoothstep(-.001,.085,d)+
          .065*fibre*fibre*bell(12.*d)+.087*bell(5.*d));
 }
 float mask=.36+.64*smoothstep(.075,.73,length(p));
 c+=intensity*light*mask;
 frost+=light*.27*intensity;
 frag=vec4(mix(c,frost,daylight),1.);
}""")


def stage(t, light=0., intensity=1., *, kick_time=None, kick_gain=1.):
    target.use()
    target.clear()
    g.disable(gl.DEPTH_TEST | gl.BLEND)
    p['t'] = sky['t'] = t
    sky['hit'] = kick_gain*response(t if kick_time is None else kick_time)[0]
    sky['intensity'], sky['daylight'] = intensity, light
    sky_pass.render(vertices=3)
    g.enable(gl.DEPTH_TEST | gl.BLEND)
    g.depth_func = '<='


def tween(b, start, end):
    return sm((b-start)/(end-start))


def arrive(b, start, span):
    # A short deceleration followed by a small, damped settle.
    u = cl((b-start)/span)
    return ease(u) + .055*sin(pi*u)**3


def caption(s, x, y, size, b, color=MILK, align='l', track=-2, weight='black'):
    f = ease(b/1.04)
    label(I, s, x, y+58*(1-f), size, color, weight, align, f, track=track)


def ping(m, r, color, u):
    if 0 < u < 1:
        glow(m, r*5, color, .42*sin(pi*u))
        arc(m @ T(s=.28+1.44*ease(u)), r, r*.021, color, a=(1-u)**2)


def icon(m, opening, light):
    """Exploded glass, chrome rail and four individually seated nodes."""
    back = m @ T(z=-26-126*opening)
    glow(back @ T(z=-20), 985, '#568dff', .35)
    slab(back, 411, 411, 102, 48, 14, STEEL, 6)
    slab(m @ T(z=-21-62*opening), 406, 406, 100, 19, 5, '#172238', 8)
    slab(m @ T(z=-9), 405, 405, 99, 16, 5, '#d4ebff', 6)
    slab(m, 397, 397, 96, 15, 5, '#091226', 12)
    top = m @ T(z=20+60*opening)
    for i in (-1, 1):
        for j in (-1, 1):
            path = [(85*i, 29*j, 0), (31*i, 79*j, 0)]
            wire(top, path, 13, STEEL, 6)
            wire(top @ T(z=7), path, 7.5, MILK, 2)
    for i, (x, y) in enumerate(((0,-106), (114,0), (0,106), (-114,0))):
        q = top @ T(x, y, 3+(32+10*i)*opening)
        glow(q @ T(z=-6), 164, '#598bfc', .25+.19*light)
        arc(q, 35, 18, STEEL, 6)
        arc(q @ T(z=9), 35, 10.5, MILK, 2)
    shine(top @ T(-118, -81, 35), ICE, light)


def mail(m, color, lid=None):
    slab(m @ T(z=-7), 243, 167, 22, 16, 4, STEEL, 6)
    if lid is None:
        slab(m, 240, 164, 21, 10, 3, color, 9)
        return
    slab(m @ T(z=-6), 239, 163, 21, 0, 0, '#244070', 8)
    slab(m, 240, 164, 21, 7, 2, color, 10)
    hinge = m @ T(0, -81, 3-15*tween(lid,75,155)) @ T(rx=lid) @ T(0,81)
    slab(hinge, 240, 164, 21, 2, 1, color, 11)


def result_mail(panel, b, focus, color):
    # The tilted shell reaches 0.75 * (121.5 sin 13° + 23 cos 13°)
    # behind its origin. Keep even that rear edge above the card at z=3.
    anchor = panel @ T(-627, 0, 6)
    glow(anchor, 290*focus, color, .23*focus)
    mail(anchor @ T(z=42, ry=13, rz=-7+4*sin(b), s=.74*focus), color)


def inbox(t, b):
    # Both shots share the same envelope and camera path through the first downbeat.
    turn = tween(b, 6.8, 8.62)
    stage(t, turn, 1.3)
    pull = 1-ease(b/4.3)
    if turn < 1:
        for i in range(99):
            lane, index = divmod(i, 11)
            phi = lane*2.39996+.39*index+.26*b
            r = (532+78*index+68*cos(phi*3))*(1+6*turn**2)
            z = -345-183*index+117*sin(phi)+1140*pull-1120*turn
            q = T(447+r*cos(phi), r*sin(phi)*.81, z,
                  rx=31*cos(phi), ry=40*sin(phi), rz=phi*57.3+70, s=1.13+.16*cos(phi))
            mail(q, ('#5078b2','#344f89','#91b5ea')[lane%3])
        g.disable(gl.DEPTH_TEST)
        shade(T(-601, 0), 2080, 2140, .89*(1-turn))
        g.enable(gl.DEPTH_TEST)
    lift = tween(b,8.29,9.24)
    swap = tween(b, 11.35, 12.57)
    exit = tween(b, 14.96, 16.12)
    base = T(429+102*pull-1230*exit, 11+24*sin(.68*b)+157*turn-150*exit,
             102+684*pull-141*turn+1330*exit,
             rx=7*(1-turn)-2*turn, ry=-21+17*turn+35*exit,
             rz=-13+16*turn+4*sin(.87*b)-36*exit, s=2.64+.14*cos(b*.66)+.17*turn)
    lid = 188*tween(b,7.48,8.73)
    if turn:
        shade(base @ T(0, 16, -52), 344, 242, .26*turn)
    glow(base @ T(z=-48), 582, '#74bcff', .34*(1-turn))
    mail(base, '#93baff', lid)
    if b < 7.6:
        badge = base @ T(96, -62, 10, s=arrive(b,4.91,.89)*(1-tween(b,7.09,7.56)))
        if b > 4.92:
            glow(badge, 140, RED, .35)
            ping(badge, 27, RED, cl((b-5.18)/1.42))
            slab(badge, 53, 53, 26.5, 6, 2, '#ff4958', 2)
            label(badge, '!', 0, -2, 37, white, 'e', z=2)
    if b < 8:
        # The number is quantised at frame rate, never across shutter samples.
        count = min(100, 1+int(99*tween(round(t*60)/60, .28, 2.94)))
        a = tween(b, .23, 1.33)*(1-tween(b,6.87,7.91))
        q = T(-804, 48*(1-a)-122*turn, 40)
        g.depth_func = '1'
        label(q, '今日の問い合わせ', 0, -191, 62, MILK, 'bold', 'l', a, track=1)
        label(q, str(count), -18, 12, 310, MILK, 'e', 'l', a, track=-13)
        label(q, '件', 165*len(str(count))+11, 91, 82, ICE, 'black', 'l', a)
        g.depth_func = '<='
    if b > 7.54:
        for i, (tag, first, last, color) in enumerate((
                ('質問', '営業時間を', '教えてください。', BLUE),
                ('至急', '全サービスが', '停止しています。', '#d3233a'))):
            if i and b <= 11.35:
                continue
            k = lift if i == 0 else tween(b,11.35,12.25)
            sheet = base @ T(-6*k-(13*swap if not i else 0), -132*k+16*swap*(1-i),
                             -4.6+2.4*i, rz=(-7-6*swap if not i else -3)*k)
            # Extend the tucked end as the note rises, keeping it behind the pocket.
            slab(sheet @ T(0, 41*k) @ scale(1,1+82*k/158), 215, 158, 9, 1, .4,
                 '#ffffff' if i else '#f3f8ff', 3)
            a = tween(k,.13,.69)
            slab(sheet @ T(-65, -54, .56), 47, 19, 5, 0, 0,
                 '#ffe2e7' if i else '#d9e8ff', 3, a=a)
            label(sheet, tag, -65, -55, 12, color, 'black', alpha=a, z=1)
            label(sheet, first, -89, -25, 19, INK, 'bold', 'l', a, z=1)
            label(sheet, last, -89, 1, 19, color if i else INK, 'black', 'l', a, z=1)
            for j,w in enumerate((149,96)):
                bar(sheet,-88+w/2,31+j*11,w,2,'#ced9ec',1,a)
        caption('どれから', -786-1150*exit, -102, 116, b-8.19, INK)
        caption('対応する？', -793-1150*exit, 58, 143, b-8.55, BLUE)
    return 40, 15*(1-turn), .43*(pull+exit)


def brand_type(b):
    pan = tween(b, 3.55, 4.75)
    if pan < 1:
        caption('Decision Studio', -252, -68-1080*pan, 143, b-1.04, track=-6, weight='e')
        caption('問い合わせを、AIで振り分ける。', -244, 94-1080*pan, 53, b-1.13, ICE, weight='bold')


def brand(b, mark=icon, *, draw_type=True):
    settle = ease(b/2.33)
    pan = tween(b, 3.55, 4.75)
    if pan < 1:
        q = T(-550*settle, -20-1080*pan, 558*(1-settle),
              rx=-24*(1-settle), ry=-66*(1-settle)-8+2*b, rz=-24*(1-settle), s=1.08+.95*(1-settle))
        mark(q, 1-settle, exp(-4*(b-1.63)**2))
        if draw_type:
            brand_type(b)
    return pan


def product(t, b):
    stage(t, intensity=1.45)
    pan = brand(b)
    if pan:
        # The actual app's three decision nodes remain visible until the cut.
        push = ease((b-4.12)/1.72)
        q = T(0, 1024*(1-pan)+44, -165*(1-push), rx=19*(1-pan),
              ry=-13*(1-push)+1.4*(b-6), s=.81+.19*push)
        monitor(q, 'outage-flow', 1700)
        caption('全サービス停止', -407, -387, 75, b-4.51, align='c')
        caption('→', -54, -380, 71, b-4.76, SUB, 'c')
        caption('担当者に即時通知', 338, -387, 75, b-5.02, RED, 'c')
        label(q, '判定フローの例（Mock）', 0, 389, 33, SUB, 'medium')
        # Track TC-04's real input, primary question, gate and selected route.
        u = tween(b, 4.54, 6.39)
        x = mix(-684,589,u)
        y = 25-153*(tween(x,-551,-476)-tween(x,-51,29)+tween(x,282,362))
        glow(q @ T(x,y,13), 182, ICE, .56*sin(pi*u))
        glow(q @ T(x,y,14), 34, white, sin(pi*u))
        glow(q @ T(589,-128,18) @ scale(2.4,1), 246, RED, .33*tween(b,5.97,6.51))
    return 0, .4, .32*sin(pi*pan)


# An interleaved row of emails passes through the sorter. Mail and stereo cues
# share the exact same landing times, including the final letter of every lane.
def transit(i):
    source = (37*i+13) % 100
    depart = .86+1.96*((source*41)%100)/99
    land = 3.13+2.47*((source*79)%100)/99
    return source, depart, max(land, depart+1.76)


def landing_cues():
    for i, (lane, _, _) in enumerate(BEFORE):
        yield .095+(24+transit(i)[2])*BEAT, (lane-1)*.87


def sorting(t, b, *, frame_beat=None, route_art=None, keep_counts=False, batch_art=None):
    stage(t, intensity=.64)
    enter = ease(b/1.34)
    focus = tween(b, 7.45, 8.73)
    exit = tween(b, 13.16, 14.08)
    world = T(0, -910*exit, -125*(1-enter), rx=16*(1-enter), rz=-5*(1-enter))
    count = [0,0,0]
    if frame_beat is None:
        frame_beat = (round(t*60)/60-.095)/BEAT-24
    # Only one letter per route moves toward the lens for the examples.
    for i, (lane, x, y) in enumerate(BEFORE):
        col, row = x-(lane-1)*566, y+56
        color = ROUTES[lane][0]
        source, depart, land = transit(i)
        local = b-land
        if frame_beat >= land:
            count[lane] += 1
        hero = col == 0 and row == 106
        k = tween(b, 7.44+.13*lane, 8.9+.13*lane) if hero else 0
        shrink = tween(b, 7.3+abs(col)*.001, 8.21+row*.0007) if not hero else 0
        if shrink == 1:
            continue
        fly = tween(b, depart, land)
        height = sin(pi*fly)
        sx = (source%20-9.5)*78
        sy = (source//20-2)*59-56
        # Bend the flights into three separate arcs rather than straight crossovers.
        u = (1-height*.8)*(1-fly)
        v = (1-height*.65)*fly
        cx = sx*u+x*v+(lane-1)*410*(1-u-v)
        cy = sy*u+(row*1.123-189)*v-(155+16*(i%5))*(1-u-v)
        appear = ease((b-.021*(source%20))/1.04)
        settle = exp(-max(local,0)*7)*sin(max(local,0)*13)
        z = height*(140+73*(i%4))-640*(1-appear)-520*shrink
        q = world @ T(mix(cx, (lane-1)*565, k), mix(cy+328*(1-appear)+8*settle, -146, k),
                      z+54*k, rx=height*21+33*(1-appear)+k*4*sin(b*.84+lane),
                      ry=height*35+k*((lane-1)*-14+6*cos(b*.91+lane)),
                      rz=height*(lane-1)*26-22*(1-appear)+k*(lane-1)*6,
                      s=(.24*(1+.22*height+.08*settle)+.98*k)*(1-shrink))
        if height > .01:
            glow(q @ T(z=-19), 622, color, .56*height**2)
        if 0 < local < .68:
            ping(q @ T(z=-20), 137, color, local/.68)
        if k:
            glow(q @ T(z=-53), 645, color, .28*k)
        if batch_art:
            batch_art(q, lane if fly > .35 else 3)
        elif route_art and k > .015:
            route_art(q, lane, frame_beat)
        else:
            mail(q, color if fly>.35 else '#9cb9dd')
    # Swap the numbers and examples in separate beats; keep each route fixed.
    title = 1 if batch_art else 1-tween(b,7.38,7.98)
    label(world, '100件を、まとめて振り分け。', 0, -413+45*(1-enter)-36*(1-title),
          78, MILK, 'black', alpha=enter*title, track=-2)
    a = 0 if batch_art else ease((b-8.05)/.91)
    heading = 'では、通知基準を下げたら？' if keep_counts else '障害の報告は、すぐ担当者へ。'
    label(world, heading, 0, -407+32*(1-a),
          75, MILK, 'black', alpha=a, track=-2)
    for lane, (color, example, name) in enumerate(ROUTES):
        x = (lane-1)*566
        a = ease((b-8.48-.25*lane)/.95)
        n = enter if keep_counts else enter*(1-tween(b, 7.57, 8.13))
        bar(world, x, 149+10*focus, 440*enter, 2, color, a=.53*enter)
        label(world, str(count[lane]), x, 236-32*(1-n), 102, MILK, 'e', alpha=n)
        label(world, name, x, 347 if keep_counts else 347-88*focus, 50, color, 'black', alpha=enter)
        label(world, example, x, 56+38*(1-a), 49, MILK, 'bold', alpha=a, track=-1)
    label(world, '振り分け例', 0, 460, 29, SUB, 'medium', alpha=enter)
    return 0, .9, .27*(1-enter+exit)


def chat(t, b):
    stage(t, intensity=1.12)
    enter = ease(b/1.38)
    reply = tween(b, 2.02, 2.98)
    proposal = tween(b, 3.98, 5.09)
    out = tween(b, 9.16, 10.12)
    x = -811-1100*out
    caption('ルールは、', x, -153, 85, b-.1)
    caption('AIと作る。', x-5, -15, 113, b-.36, ICE)
    a = ease((b-4.35)/1.15)
    bar(I, x+57, 123, 114*a, 4, ICE)
    label(I, 'テストも同時に提案', x, 205+22*(1-a), 45, MILK, 'bold', 'l', a)
    # Start with the actual message enlarged. Reveal only relevant content in
    # the proposal; keep the path, metadata and tool IDs out of the reading order.
    q = T(296+1300*(1-enter+out), 15, 35*(1-enter),
          rx=8*(1-enter), ry=-23*(1-enter)-3+2*sin(.5*b), rz=9*(1-enter), s=1.21)
    ask = q @ T(79*reply, -75-86*reply-99*proposal, 14, s=1.4-.23*reply)
    glow(ask @ T(z=-68), 776, '#3676ff', .18)
    slab(ask @ T(z=-3), 594, 104, 35, 4, 1.8, '#95c9ff', 6)
    slab(ask, 586, 97, 33, 0, 0, white, 3, shot('chat-routing',(265,24,851,121)))
    if reply:
        top = -59-102*proposal+97*(1-reply)
        height = 149+256*proposal
        panel = q @ T(0, top, 3)
        chrome(panel @ T(0,height/2,s=reply) @ scale(1,height/405), 879, 405, 34, '#141414')
        slab(panel @ T(0,73,6,s=reply), 862, 115, 18, 0, 0, white, 3,
             shot('chat-routing',(8,132,870,247)), reply)
        if proposal:
            item = panel @ T(0, 138+124*proposal, 6)
            slab(item @ T(s=proposal), 818, 244, 25, 0, 0, white, 3,
                 shot('chat-routing',(30,325,848,569)), proposal)
            if b > 6.89:
                k = tween(b, 6.89, 7.99)
                cursor = item @ T(331-158*k, 195-132*k, 10, s=ease((b-6.89)/.5))
                disc(cursor, 15, INK)
                arc(cursor @ T(z=1), 16, 2, white)
                ping(cursor @ T(z=2), 34, BLUE, cl((b-7.99)/.94))
    label(q, 'AIチャットの会話例', 0, 341, 27, SUB, 'medium')
    return 0, .45, .34*(1-enter+out)


def tick(m, u, color):
    if u <= 0:
        return
    q = m @ T(s=arrive(u, 0, 1))
    disc(q, 32, color, 2)
    path = [(-16,0,0),(-4,12,0),(17,-13,0)]
    wire(q @ T(z=3), path, 4.6, '#082533')
    for x,y,_ in path:
        disc(q @ T(x,y,7.7), 4.6, '#082533')
    ping(m, 44, color, u)


def tests(t, b, envelope=mail):
    stage(t, 1., .9)
    enter = ease(b/1.14)
    focus = tween(b, 2.8, 4.14)
    exit = tween(b, 7.26, 8.13)
    caption('振り分けを、事前にテスト。', 0, -413-690*exit, 77, b, INK, 'c')
    q = T(0, 4+820*(1-enter)-69*focus+1050*exit, -160*(1-enter)-95*focus,
          rx=10*(1-enter), ry=-11*(1-enter)-3+3*focus, rz=2*(1-enter))
    monitor(q, 'tests-75', 1580)
    # The last test is the outage from the opening. Pull its result out of the
    # table in large type so "expected = actual" reads at small playback sizes.
    for i in range(4):
        u = cl((b-1.16-.61*i)/.81)
        if u:
            row = q @ T(538, -97+i*103.5, 5)
            glow(row, 238, MINT, .44*sin(pi*u))
            tick(row @ T(0, 0, 5, s=.83), u, MINT)
    if focus:
        active = q @ T(0, 211+38*focus, 7+65*focus, s=.67+.33*focus)
        chrome(active @ scale(1,focus), 1480, 166, 35, '#0f1b33')
        envelope(active @ T(-622, 0, 15, ry=-14, rz=-7, s=.5*focus), RED)
        label(active, '全サービス停止', -518, -3, 60, MILK, 'bold', 'l', focus)
        label(active, '→', -21, -3, 64, SUB, 'bold', alpha=focus)
        label(active, '担当者に即時通知', 69, -3, 60, RED, 'black', 'l', focus)
        tick(active @ T(641, 0, 13, s=1.23), cl((b-3.54)/.98), MINT)
    a = ease((b-3.98)/1.12)*(1-tween(b,7.03,7.47))
    label(I, '4件すべて合格', 0, 361+50*(1-a), 83, '#006251', 'black', alpha=a)
    label(I, 'サンプルデータでのテスト（Mock）', 0, 461, 31, '#354662', 'medium', alpha=a)
    return 0, .67, .34*exit


def notes(m, b):
    f = ease((b-.47)/1.56)
    for i in range(2,-1,-1):
        page = m @ T(-28*i*f, 12*i, -26*i, rz=-8*i*f)
        shade(page @ T(4, 10, -18), 285, 302, .33)
        slab(page, 218, 258, 21, 13, 4, ('#f2f7ff','#89baff','#295cd2')[i], 8)
    for i, w in enumerate((116, 156, 126, 140)):
        x = w*ease((b-.69-.18*i)/1.03)
        bar(m, -74+x/2, -73+33*i, x, 9, '#375787', 5)
    stamp = m @ T(83, 81, 25, s=2.2)
    tick(stamp, cl((b-2.16)/1.32), MINT)


def merge(m, b):
    slab(m @ T(z=-8), 279, 266, 60, 23, 7, STEEL, 6)
    slab(m, 271, 258, 56, 18, 6, '#091631', 12)
    branch = [(58,63,14), (58,1,14), (55,-13,14), (48,-23,14), (34,-29,14), (-57,-29,14)]
    wire(m, [(-57,-69,14),(-57,67,14)], 9, ICE, 2)
    wire(m, branch, 8, ICE, 2)
    for x,y in ((-57,-69), (-57,67), (58,63)):
        disc(m @ T(x,y,19), 24, INK)
        arc(m @ T(x,y,23), 20, 6, MILK, 2)
    u = tween(b, 2, 4.45)
    x, y = 58-115*tween(u,.42,.92), 63-92*tween(u,0,.63)-40*tween(u,.9,1)
    q = m @ T(x, y, 30)
    glow(q, 165, '#368eff', .84)
    disc(q, 12, MINT if u==1 else MILK)
    ping(q, 59, MINT, cl((b-4.42)/1.52))


def other_uses(t, b, tool=None):
    stage(t, intensity=1.13)
    exit = tween(b,7.16,8.11)
    caption('問い合わせ以外の業務にも。', 0, -403-580*exit, 77, b, align='c')
    for i, (art, title, task) in enumerate((
            (notes, '議事録', 'やるべき作業を抽出'),
            (merge, 'コードレビュー', '追加の承認が必要か判定'))):
        f = arrive(b, .09+.83*i, 1.92)
        x = (2*i-1)*441
        q = T(x, 967*(1-f+exit))
        glow(q @ T(0, -88, -175), 829, '#3479ff', .27)
        if tool:
            tool(q @ T(0,-82,28,s=1.15),i)
        else:
            art(q @ T(0, -84, 28, rx=-8+7*sin(b*.58),
                      ry=(1-2*i)*(50-34*f+7*cos(b*.78)),
                      rz=(2*i-1)*(27-23*f), s=1.15), b)
        label(q, title, 0, 176, 69, MILK, 'black')
        label(q, task, 0, 284, 48, ICE, 'bold')
    return 0, 1, .32*exit


@lru_cache(None)
def fibre(i):
    return tuple(curve(i, j/84) for j in range(85))


def curve(i, u):
    x = -1720*(1-u)
    y = (1-u)*(188*i+126*sin(6.28*u+i*.54))+12*i
    z = -218+118*sin(pi*u+i*.73)
    return x, y, z


def network(q, b, signal, opacity):
    if opacity <= 0:
        return
    for i in range(-4,5):
        color = ICE if i%2 else '#5b99ff'
        wire(q, fibre(i), 1.45, color, a=.4*opacity)
        u = (b*.17+i*.271)%1
        spot = q @ T(*curve(i, u))
        glow(spot, 103, color, .72*opacity)
        glow(spot, 23, MILK, opacity)
        if 0 < signal < 1:
            light = q @ T(*curve(i, .53+.45*signal))
            glow(light, 98, ICE, .52*sin(pi*signal)*opacity)
            glow(light, 27, white, sin(pi*signal)*opacity)


AGENT_QUERY = '全サービス停止の報告を振り分けて'


def ending_type(b):
    a = ease((b-14.24)/1.25)
    label(I, 'Decision Studio', 0, 105+105*(1-a), 145, white, 'e', alpha=a, track=-6)
    k = ease((b-15.74)/1.09)
    label(I, 'AIの判断を、テストできるルールに。', 0, 265+48*(1-k), 59, ICE, 'bold', alpha=k)


def agent(t, b, mark=icon, envelope=mail, *, glint_phase=None, draw_type=True):
    # Ease the background out of beat response as the terminal leaves.
    quiet = tween(b,11.86,12.85) if glint_phase is not None else 0
    stage(t, intensity=1.28, kick_gain=1-quiet)
    enter = ease(b/1.87)
    end = tween(b, 10.55, 12.08)
    send = tween(b, 5.41, 7.17)
    flash = exp(-5*abs(b-7.17))
    # Carry the same transform across the ending; the icon never teleports.
    open_up = tween(b, 11.94, 13.03)*(1-ease((b-13.05)/2.34))
    rest = tween(b, 12.85, 15.18)
    hub = T(543*(1-end), 36*(1-end)-146*rest, 147*(1-enter)+182*end*(1-rest))
    drop = 1-tween(b, 11.86, 13.61)
    if not draw_type:
        drop *= 1-tween(b,11.65,12.64)
    network(hub, b, send, drop)
    network(hub @ T(rz=180), -b, 1-send, drop)
    shade(T(-557,-18,-10), 1930, 1710, .89*(1-end))
    for i, r in enumerate([295, 351, 412]):
        q = hub @ T(0,0,-112,rx=31+7*i+8*end, ry=-29+4*b, rz=38*i+16*b, s=1+.64*end)
        a = 1-tween(b,12.7+.25*i,14.79+.21*i)
        if not draw_type:
            # Let the camera enter the glass without crossing a drawn orbit.
            a *= 1-tween(b,11.77+.07*i,12.7+.07*i)
        arc(q, r, 1.57, ICE, a=(.28+.42*flash)*a)
        dot = q @ T(0,-r,1)
        glow(dot, 107, ICE, .76*a)
        glow(dot, 30, MILK, a)
    q = hub @ T(0,0,12, rx=(-18+1.6*b)*(1-end)-21*open_up,
                ry=(31-2.79*b)*(1-end)-53*open_up, rz=16*(1-enter)-33*open_up,
                s=.9+.18*enter+.07*flash+.25*end-.69*rest)
    mark(q, .96*(1-enter)+open_up, flash)
    if b < 12.08:
        pane = T(-357-1230*(1-enter+end), -4)
        label(pane, 'Claude Codeでも', -453, -337, 83, MILK, 'black', 'l', track=-2)
        label(pane, '同じルールで判定。', -453, -225, 80, ICE, 'black', 'l', track=-2)
        terminal = pane @ T(22, 88, 12, ry=-7+7*send)
        chrome(terminal, 981, 354, 29, '#0b1425')
        for i, color in enumerate((RED, GOLD, MINT)):
            disc(terminal @ T(-438+32*i,-130,6), 8, color)
        label(terminal, 'Claude Code', 0, -132, 29, SUB, 'm')
        bar(terminal, 0, -87, 969, 2, '#374863')
        query = AGENT_QUERY
        n = int(cl((b-1.67)/3.46)*len(query))
        label(terminal, '>', -431, -22, 45, ICE, 'm')
        if n:
            label(terminal, query[:n], -382, -22, 44, white, 'medium', 'l')
        if b < 5.64:
            bar(terminal, -377+44*n, -19, 4, 48, ICE, 10)
        a = ease((b-7.11)/.8)
        label(terminal, '判定', -440, 86, 48, SUB, 'bold', 'l', a)
        label(terminal, '→', -261, 94, 53, MILK, 'medium', alpha=a)
        label(terminal, '担当者に即時通知', -161, 88, 65, RED, 'black', 'l', a)
        label(pane, 'MCP 連携の例', -453, 372, 38, SUB, 'medium', 'l')
        if 0 < send < 1:
            env = T(128+385*send, 68-116*sin(pi*send), 167, ry=47*send,
                    rz=10-31*send, s=.58*sin(pi*send))
            glow(env @ T(z=-20), 527, RED, .41)
            envelope(env, RED)
    else:
        if glint_phase is None:
            shine(q @ T(-170+370*tween(b,14.66,17.08),-117,79), ICE, exp(-4*(b-16)**2))
        else:
            # Cross the upper node and reach maximum intensity on the same frame.
            x = 330*(tween(glint_phase,-.61,.61)-.5)
            # Strike on the first frame of the chord, then let the light travel.
            strength = 0 if glint_phase < 0 else exp(-14*glint_phase**2)
            shine(q @ T(x,-106,79), ICE, strength)
        if draw_type:
            ending_type(b)
    return 0, 1.41, .29*open_up*(1-quiet)


CUTS = ((0,inbox), (16,product), (24,sorting), (38,chat), (48,tests), (56,other_uses), (64,agent))


def render(t, art=None):
    beat = (t-.095)/BEAT
    start, scene = next(((at, fn) for at,fn in reversed(CUTS) if beat>=at), CUTS[0])
    overlay = None
    if art and scene is inbox:
        scene = art.intro
        overlay = lambda: art.counter(beat)
    elif art and scene is agent:
        scene = art.ending
    fast = any(a<beat<z for a,z in ((6.8,9.32),(14.96,17.76),(19.55,20.75),(37.16,39.32),
                                   (47.16,49.11),(55.26,57.56),(63.16,65.87),(74.54,78.35)))
    # Pick the shot once per frame so the shutter cannot sample across a cut.
    flash = sum(max(0,1-abs(t-at)/.16)**3 for at in (8.95,13.38,26.67,31.10,44.37))
    return optics.render(t, lambda s: scene(s, (s-.095)/BEAT-start), 10 if fast else 4, .16*flash, overlay)
