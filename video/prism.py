"""Prism. All cuts, music and camera moves share the same beat clock."""
from math import ceil, cos, exp, pi, sin
import os
import shutil
import subprocess
import wave

import numpy as np

import cinema
import flow
import optics
import prism_macro as macro
import prism_routes
import refined as r
import soundtrack
from film import BEAT, ICE, MILK, SUB, arc, bar, disc, label, shine, wire
from studio import ROOT, I, T, cl, ease, g, glow, mix, scale, shot, slab, sm, white

HOLD_FRAMES = flow.HOLD_FRAMES
PLATES = ROOT / 'output' / 'prism-plates'
SHOTS = {'letter': range(138,macro.FOLD.start), 'logo': (*range(79,160), *range(277,870)),
         'macro': (*macro.FOLD, *macro.TITLE, *macro.FINALE),
         'routes': range(prism_routes.NEUTRAL + 1)}
GOLD, RED = '#ffca5a', '#ff6974'
# Hold the comparison for two beats, then follow the result to the downbeat.
DEPART, ROUTE_HIT, PULL_BACK, OVERVIEW = 30, 32, 33.75, 35.25
GRAPH = ((16,0),(18,2),(20.5,3.55),(21.7,4.75),(23,5.58),
         (24.5,7.04),(26.5,8.36),(28,9.91),(DEPART,11.29),
         (ROUTE_HIT,12.78),(PULL_BACK,13.78),(OVERVIEW,15.17),(40,22.8))
RESOLVE = 88  # final downbeat of Reveal Mode after the two-bar insert
GLINT_FRAME = soundtrack.FINAL_ATTACK_FRAME + HOLD_FRAMES
# Projected ring centres and short screen-space velocities during the pullback.
NODE_CENTRES = ((-173,-224,-30,15),(-270,-11,-9,-1),(-507,116,-9,0),(-684,-19,0,0))
STILL = 2988
OPEN_GLASS = 86.5
CHAT_BEAT = 69.6
CHAT_RATE = 1.72
ASSEMBLE = CHAT_BEAT + 9.0/CHAT_RATE
AGENT = ((78.75,.28),(79.42,1.67),(80.94,5.13),(81.78,7.17),(84,10.55),(85.52,12.08),
         (OPEN_GLASS,13.05),(RESOLVE,16),(94,22))


def remap(beat, points):
    return float(np.interp(beat, *zip(*points)))


def cue_beat(local, points):
    beats, positions = zip(*points)
    return float(np.interp(local, positions, beats))


def inverse_smooth(fraction):
    return .5-sin(np.arcsin(1-2*fraction)/3)


def arrival(i):
    return .21+3.62*inverse_smooth(i/99)


ARRIVALS = tuple(arrival(i) for i in range(100))


def slider_beat(fraction):
    return (9.8+2.38*inverse_smooth(fraction)-5.79)*8/10.48


def orbit_clock(b):
    # Integral of a smooth velocity ramp. Brake on the warning, then
    # accelerate again before the three streams move out of the shot.
    def ramp(start, span):
        u = cl((b-start)/span)
        return span*u**3*(1-.5*u) + max(0, b-start-span)
    return b - .91*(ramp(3.77,.62) - ramp(5.97,1.25))


def prepare(shot, frames):
    script = ROOT / f"prism_{shot if shot in ('routes','macro') else 'cycles'}.py"
    sources = ('letter','logo') if shot=='macro' else (shot,)
    deps = [script, ROOT/'atelier.py', *(ROOT/'blender'/f'{name}.blend' for name in sources)]
    if shot=='macro':
        deps.append(ROOT/'prism_cycles.py')
    updated = max(p.stat().st_mtime for p in deps)
    required = []
    for i in frames:
        png = PLATES/shot/f'{shot}-{i:04d}.png'
        if not png.exists() or png.stat().st_mtime < updated or not png.stat().st_size:
            required.append(str(i))
    if not required:
        return
    local = ROOT/'output'/'blender-tools'/'blender-4.5.18-windows-x64'/'blender.exe'
    exe = os.getenv('BLENDER_EXE') or (str(local) if local.exists() else shutil.which('blender'))
    if not exe:
        raise FileNotFoundError('Set BLENDER_EXE to the Blender 4.5 executable.')
    PLATES.mkdir(parents=True,exist_ok=True)
    log = PLATES/f'{shot}.log'
    print(f'Prism: {len(required)} {shot} frames. Log: {log}', flush=True)
    with log.open('w', encoding='utf-8') as output:
        subprocess.run([exe, '-b','--factory-startup','-noaudio','--python-exit-code','1',
                        '-P',str(script),'--',shot,*required], cwd=ROOT, check=True,
                       stdout=output,stderr=subprocess.STDOUT)


class Prism(cinema.Compositor):
    plates = PLATES

    def __init__(self, preview=False):
        super().__init__()
        self.background[0]['quiet'] = 1.
        self.single = preview
        self.prepared = set()
        self.blue = cinema.Compositor(preview)
        if not preview:
            cinema.prepare(shots={'letter':150})
            for shot, frames in SHOTS.items():
                prepare(shot, frames)

    def plate(self, name, n):
        if self.single and (name,n) not in self.prepared:
            prepare(name,[n])
            self.prepared.add((name,n))
        return super().plate(name,n)

    def title(self, m, split, light):
        if self.frame in macro.TITLE:
            shift = macro.ramp(self.frame,550,596)
            self.insert(T(-550*shift,-20*shift,s=1.08+.96*(1-shift)))
            return
        self.mark(m, min(159,max(0,self.frame-537)), light)

    def insert(self, halo=None):
        f = self.frame
        g.depth_func='1'
        if halo is not None:
            glow(halo @ T(z=-125),1020,'#386cff',.33)
            glow(halo @ T(82,-45,-36),610,'#71caff',.18)
        slab(I,1920,1080,0,0,0,white,3,self.plate('macro',f))
        if 526<=f<=549:
            x = (f-537.5)*57
            shine(T(x,-.837*x,1),white,1.29*exp(-((f-537.5)/6.2)**2))
        for seat,(x,y,vx,vy) in zip(macro.NODES,NODE_CENTRES):
            dt = f-seat
            if 0<=dt<7:
                point = T(x+dt*vx,y+dt*vy,1)
                glow(point,245,ICE,.49*(1-dt/7)**2)
                glow(point,85,white,.61*(1-dt/7)**2)
        g.depth_func='<='

    def orbit_mail(self, m, color):
        slab(m,316,316,0,0,0,color,13,self.plate('routes',prism_routes.NEUTRAL))

    def envelope(self, m, lane, alpha=1):
        # Retain the local perspective of the graph, including the rotation
        # of its parent. Only the lighting and fine tilt are baked in Cycles.
        phase = (self.frame-1515) % prism_routes.PERIOD if lane < 3 else 0
        tex = self.plate('routes',lane*prism_routes.PERIOD + phase)
        slab(m,316,316,0,0,0,white,3,tex,alpha)

    def urgent(self, m, color):
        self.envelope(m,2)

    def ending_mark(self, m, split, light):
        if self.frame in macro.FINALE:
            halo = T(*m[:3,3],s=np.linalg.norm(m[:3,0]))
            self.insert(halo)
            return
        phase = self.beat-84+10.55 if self.beat < 84 else remap(self.beat,AGENT)
        n = min(160+round(remap((STILL/60-.095)/BEAT,AGENT)*BEAT*60),160+round(phase*BEAT*60))
        self.mark(m,n,light)

    def opening(self,t,b):
        r.stage(t, intensity=1.2)
        pull=1-ease((b+.15)/4.14)
        clear=r.tween(b,6.84,8.58)
        exit=r.tween(self.frame,493,527)
        self.mail_streams(orbit_clock(b),clear,pull,self.orbit_mail)
        # The two Cycles passes share camera, folds and lighting motion.
        # Change enamel on the alert beat without cutting away from the orbit.
        red=r.tween(self.frame,138,150)
        alarm=exp(-3*(b-4.32)**2)
        x=(428+118*pull+15*clear)*(1-exit)
        y=((-8+17*sin(.69*b))*(1-clear)+(7*sin(b*.8)-9)*clear)*(1-exit)
        z=50+990*pull-16*clear
        size=(1+.024*cos(.73*b))*(1-clear)+1.058*clear
        m=T(x,y,z,s=size)
        g.depth_func='1'
        glow(m @ T(z=-62),1410,'#76adff',.29*(1-red))
        glow(m @ T(z=-60),1670,'#fb2445',(.29+.32*alarm)*red)
        glow(m @ T(-70,-69,-72),1320,'#ffadb0',.18*red)
        r.ping(T(x,y,45),347,RED,(b-4.03)/1.52)
        if red<1:
            self.blue.put('letter',self.frame,m,1160)
        if self.frame in macro.FOLD:
            self.insert()
        elif red>0:
            self.put('letter',self.frame,m,1160,red)
        g.depth_func='<='
        return 20+(z-20)*(1-clear),23*(1-clear),.29*pull+.27*sin(pi*exit)

    def opening_type(self):
        b = self.beat
        a = ease((b-.08)/1.03)
        k = r.tween(b,6.07,7.1)
        off = r.tween(b,14.27,15.19)
        if k<1:
            q=T(-805,-103*k)
            label(q,'今日の問い合わせ',0,-191,59,MILK,'bold','l',a*(1-k))
            count=1+int(99*sm((b-.21)/3.62))
            lock = sin(pi*r.tween(b,3.83,4.48))
            label(q @ T(-16,0,s=1+.039*lock),str(count),0,0,315,MILK,'e','l',a*(1-k),track=-15)
            label(q,'件',160*len(str(count))+22,92,74,ICE,'black','l',a*(1-k))
            w=542*count/100
            bar(q,271,201,542,2,'#4a638c',a=a*(1-k))
            bar(q,w/2,201,w,4,ICE,a=a*(1-k))
            glow(q @ T(w,201,7),106,ICE,.67*a*(1-k))
        if b>7.13:
            x=-803-1090*off
            r.caption('今すぐ',x,-165,106,b-7.15)
            r.caption('対応すべき',x,-20,120,b-7.49)
            r.caption('1通は？',x-8,159,171,b-7.87,'#ff8791',track=-5)

    def render(self,t):
        original=r.sky,r.sky_pass
        try:
            r.sky,r.sky_pass=self.background
            return self.compose(t)
        finally:
            r.sky,r.sky_pass=original

    def compose(self,t):
        self.frame=round(t*60)
        self.beat=b=(t-.095)/BEAT
        # Keep the source music clock for kick response and the final fade.
        offset=flow.HOLD if b>=40 else 0
        self.background[0]['driftOffset'] = offset-max(0,t-STILL/60)
        def camera(s):
            beat=(s+offset-.095)/BEAT
            if b<16:
                return self.opening(s,beat)
            if b<40:
                # The repeated music starts at beat 32. Keep the sky moving
                # continuously, but sample the repeated section's actual kicks.
                kick_time=s-flow.HOLD if s>=flow.seconds(32)-.048 else s
                return flow.product(s,remap(beat,GRAPH),self,kick_time=kick_time,
                                    overlay_type=True,reflections=True)
            if b<47.4:
                return sorting(s,(beat-40)*1.4,self.envelope)
            if b<CHAT_BEAT:
                return threshold_story(s,beat-50,b-50,self.envelope)
            if b<ASSEMBLE:
                return r.chat(s,(beat-CHAT_BEAT)*CHAT_RATE)
            if b<AGENT[0][0]:
                return build_flow(s,beat-ASSEMBLE)
            # Sample the flash once per frame so the shutter cannot leak it
            # into the frame preceding the music attack.
            phase=(self.frame-GLINT_FRAME)/(60*BEAT)
            return r.agent(s,remap(beat,AGENT),self.ending_mark,self.urgent,
                           glint_phase=phase,draw_type=False)
        # Typeset once after the lens pass, clear of the 3D arcs and bloom.
        def overlay():
            if b<16:
                self.opening_type()
            elif b<40:
                phase = remap(b,GRAPH)
                if self.frame<621:
                    phase = 1.04+1.29*cl((self.frame-591)/30)
                r.brand_type(phase)
            elif b<47.4:
                sorting_type((b-40)*1.4)
            elif b>=OPEN_GLASS:
                phase = remap(b,AGENT)
                if self.frame<GLINT_FRAME:
                    phase = 14.24+1.76*cl((self.frame-2916)/(GLINT_FRAME-2916))
                r.ending_type(phase)
        # The last cut uses only the highlight on the glass.
        flash=max(0,1-min(abs(b-z) for z in (4,40,CHAT_BEAT,AGENT[0][0]))/.31)**3
        fast=any(a<b<z for a,z in ((0,1.8),(3.8,4.6),(6.5,8.6),(15,17.7),(20.5,21.7),(23,24.6),
            (26.5,28.1),(DEPART,ROUTE_HIT+.05),(PULL_BACK,OVERVIEW+.05),(40,41.1),(48.6,50.8),
            (57.4,59.1),(63.4,64.6),(69,70.8),(74.8,76.4),(78.2,79.5),(84,87.8)))
        return optics.render(t-offset,camera,7 if fast else 3,.13*flash,overlay,grade=1.)


def transition_mail(b, fall, envelope):
    """Keep the middle example in view as the other two recede."""
    local = (b+10)*1.4
    pose = T(0,280*fall,-600*fall,rx=8*fall)
    label(I,'100件を、まとめて振り分け。',0,-413-64*fall,78,MILK,'black',alpha=1-fall,track=-2)
    label(pose,'振り分け例',0,460,29,SUB,'medium',alpha=1-fall)
    for lane,(color,example,route) in enumerate(r.ROUTES):
        dx = (lane-1)*566
        m = pose @ T(dx*fall*.64,0)
        if lane != 1:
            env = m @ T(dx,-146-105*fall,54-840*fall,rx=4*sin(local*.84+lane)+16*fall,
                        ry=(lane-1)*-14+6*cos(local*.91+lane),rz=(lane-1)*6+25*fall,s=1.22*(1-fall))
            glow(env @ T(z=-53),645,color,.28*(1-fall))
            envelope(env,lane)
            label(m,example,dx,56,49,MILK,'bold',alpha=1-fall,track=-1)
        bar(m,dx,159,440,2,color,a=.53*(1-fall))
        label(m,str(ROUTE_COUNTS[lane]),dx,236,102,MILK,'e',alpha=1-fall)
        label(m,route,dx,347,50,color,'black',alpha=1-fall)


ROUTE_COUNTS = tuple(sum(item[0]==lane for item in r.BEFORE) for lane in range(3))


def flights():
    # A row peels away from the bottom of each stack. Fill the lowest row
    # first, so that arriving messages never fly over the completed grid.
    for lane,total in enumerate(ROUTE_COUNTS):
        dest = sorted(((x-(lane-1)*566,y+56) for l,x,y in r.BEFORE if l==lane),
                      key=lambda p: (-p[1],p[0] if lane==0 else -p[0]))
        for i,(col,row) in enumerate(dest):
            wave = i/(total-1)
            yield lane,col,row,.79+2.83*wave,2.76+2.84*wave


FLIGHTS = tuple(flights())


def stream(lane,u):
    h = sin(pi*u)
    side = lane-1
    return (side*(327+239*u+131*h)+(1-abs(side))*114*sin(2*pi*u),
            -217+190*u-43*h, -290*(1-u)+421*h)


PATHS = tuple(tuple(stream(i,k/48) for k in range(49)) for i in range(3))


def sorting(t,b,envelope):
    r.stage(t,intensity=.64)
    enter = ease(b/1.34)
    focus = r.tween(b,7.45,8.73)
    field = T(0,0,-125*(1-enter),rx=16*(1-enter),rz=-5*(1-enter))
    trace = r.tween(b,.67,1.63)*(1-r.tween(b,4.1,5.08))
    for lane,(color,_,_) in enumerate(r.ROUTES):
        if trace:
            wire(field @ T(z=-85),PATHS[lane],2,color,a=.38*trace)
            for j in range(3):
                u = ((b-.79)/1.97+j/3)%1
                point = field @ T(*stream(lane,u))
                glow(point,225,color,.31*trace*sin(pi*u))
                glow(point,28,MILK,.92*trace*sin(pi*u))
    for lane,col,row,depart,land in FLIGHTS:
        side = lane-1
        color = r.ROUTES[lane][0]
        hero = col==0 and row==106
        k = r.tween(b,7.44+.13*lane,8.9+.13*lane) if hero else 0
        shrink = r.tween(b,7.3+abs(col)*.001,8.21+row*.0007) if not hero else 0
        if shrink==1:
            continue
        u = r.tween(b,depart,land)
        h = sin(pi*u)
        x,y,z = stream(lane,u)
        appear = ease((b-.12*lane-.0007*row)/.84)
        if not appear:
            continue
        s = .63+.37*u-.18*h
        x += col*(s-.33*h)
        y += (row-132.5)*(.61+.39*u-.61*h)-15*h*col/204
        z += 56*h*col/204
        q = field @ T(mix(x,side*566,k),mix(y+216*(1-appear),-146,k),
                      z-540*(1-appear)-520*shrink+54*k+96*sin(pi*k),
                      rx=28*h+32*(1-appear)+k*4*sin(b*.84+lane),
                      ry=-side*32*h+k*(-14*side+6*cos(b*.91+lane)),
                      rz=side*(18*h+6*k)-11*(1-appear),
                      s=(.238*s+.982*k)*(1-shrink))
        if 0<u<1:
            glow(q @ T(z=-12),523,color,.42*h*h)
        if k:
            glow(q @ T(z=-53),645,color,.28*k)
        dye = r.tween(b,depart+.19,depart+.44)
        if dye<1:
            envelope(q,3)
        if dye:
            envelope(q,lane,dye)
    return 0,15*trace+19*sin(pi*focus),.23*(1-enter)


def sorting_type(b):
    enter = ease(b/1.34)
    focus = r.tween(b,7.45,8.73)
    field = T(0,0,-125*(1-enter),rx=16*(1-enter),rz=-5*(1-enter))
    counts = [0,0,0]
    for lane,_,_,_,land in FLIGHTS:
        counts[lane] += int(b >= land)
    label(field,'100件を、まとめて振り分け。',0,-413+45*(1-enter),
          78,MILK,'black',alpha=enter,track=-2)
    hit = sin(pi*r.tween(b,5.6,6.36))
    for lane,(color,example,name) in enumerate(r.ROUTES):
        x = (lane-1)*566
        a = ease((b-8.48-.25*lane)/.95)
        bar(field,x,149+10*focus,440*enter,2+hit,color,a=.53*enter+.35*hit)
        number = field @ T(x,236-32*(1-enter),s=1+.074*hit)
        glow(number @ T(z=-9),366,color,.22*hit)
        label(number,str(counts[lane]),0,0,102,MILK,'e',alpha=enter)
        label(field,name,x,347,50,color,'black',alpha=enter)
        label(field,example,x,56+38*(1-a),49,MILK,'bold',alpha=a,track=-1)
    label(field,'振り分け例',0,460,29,SUB,'medium',alpha=enter)


RESET_START, RESET_END = 13.74, 14.72
CHECKS = tuple(8.1+.32*j for j in range(4))
PASS_BEAT = 15.12


def threshold_motion(b):
    """Normalized slider position, evaluated once for all samples of a frame."""
    start, end = slider_beat(0), slider_beat(1)
    return r.tween(b,start,end)*(1-r.tween(b,RESET_START,RESET_END))


def comparison(q, enter, p, tint, hit):
    label(q,'AIの判定値',-257,-170,45,ICE,'bold',alpha=enter)
    label(q,'通知基準',257,-170,45,MILK,'bold',alpha=enter)
    label(q,'67%',-257,-59,145,ICE,'e',alpha=enter,track=-6)
    label(q @ T(257,-59,s=1+.046*hit),f'{ceil(75-10*p)}%',0,0,145,MILK,'e',alpha=enter,track=-6)
    label(q,'≥' if p>=.8 else '<',0,-56,93,tint,'e',alpha=enter)
    tx, mx, y = 41*(5-10*p), -123, 99
    for k in range(21):
        bar(q,41*(k-10),y-31,2,22 if k%5==0 else 10,ICE,1,enter*.61)
    for left,right,color in [(-410,tx,GOLD),(tx,410,RED)]:
        bar(q,(left+right)/2,y,right-left,10,color,2,enter)
        glow(q @ T((left+right)/2,y,3) @ scale((right-left)/150,.29),220,color,.15*enter)
    bar(q,mx,y-26,4,48,ICE,4,enter)
    disc(q @ T(tx,y,5,s=enter),27,MILK)
    disc(q @ T(tx,y,6,s=enter),19,RED)
    disc(q @ T(mx,y,7,s=enter),10,MILK)
    glow(q @ T(mx,y,9),135,ICE,.5*enter)
    glow(q @ T(tx,y,8),185,RED,.31*enter)
    shine(q @ T(mx,y,10),tint,hit*.8)
    label(q,'担当者に即時通知' if p>=.8 else '要確認',0,232,88,tint,'black',alpha=enter,track=-3)


def test_evidence(b, testing):
    # Native header and TC-03 row from each test run. Both crops stop
    # before the action buttons. Hide the row while the threshold moves.
    ok = b >= RESET_END
    visible = testing*(1-sm((b-13.30)/.44)+sm((b-RESET_END)/.46))
    if visible > 0:
        source = 'tests-75' if ok else 'tests-65'
        border = r.MINT if ok else RED
        card = T(0,215+51*(1-visible),-210*(1-visible),rx=-13*(1-visible))
        glow(card @ T(0,12,-38) @ scale(4,.57),540,border,.19*visible)
        slab(card,1530,181,21,5,1,border,3,a=visible)
        slab(card @ T(z=1),1526,177,19,0,0,'#202020',3,a=visible)
        slab(card @ T(0,-55,2),1510,58,12,0,0,white,3,shot(source,(10,52,877,85)),visible)
        slab(card @ T(0,28,2),1510,111,9,0,0,white,3,shot(source,(10,218,877,282)),visible)
    row = T(0,405+148*(1-testing))
    for j,start in enumerate(CHECKS):
        x = -714+j*212
        a = sm((b-start)/.52)
        label(row,f'{j+1:02d}',x+72,1,46,SUB,'n',alpha=testing)
        arc(row @ T(x,0),31,3,SUB,a=testing*.69)
        if j==2:
            a *= 1-sm((b-13.36)/.38)+sm((b-14.85)/.4)
        if a>.001:
            badge = row @ T(x,0,4,s=a)
            if j!=2 or ok:
                r.tick(badge,1,r.MINT)
            else:
                disc(badge,32,RED,2)
                for d in (-1,1):
                    wire(badge @ T(z=4),[(-11,-11*d,0),(11,11*d,0)],5,'#300812')
                r.ping(badge @ T(z=3),81,RED,(b-9.04)/1.1)
    failed = sm((b-9.34)/.56)*(1-sm((b-13.36)/.38))
    for a,msg,c in [(failed,'4件中1件が不合格',RED),(sm((b-PASS_BEAT)/.64),'4件すべて合格',r.MINT)]:
        label(row,msg,758,19*(1-a),70,c,'black','r',a,track=-2)


def threshold_story(t,b,frame_beat,envelope):
    p = threshold_motion(frame_beat)
    cross = sm((p-.75)/.1)
    tint = RED if p>=.8 else GOLD
    back = RESET_START+(RESET_END-RESET_START)*inverse_smooth(.2)
    hit = exp(-19*(b-slider_beat(.8))**2)+.77*exp(-21*(b-back)**2)
    enter = sm((b+.08)/.91)
    testing = sm((b-7.51)/.94)
    u = sm((b+1.05)/1.77)
    fall = sm((b+1.41)/1.07)
    r.stage(t,intensity=.64+.18*u,kick_gain=1-.45*u)
    if fall<1:
        transition_mail(b,fall,envelope)
    head = T(0,-385+44*(1-enter)-45*testing)
    for msg,show in [('通知基準を下げると？',1-sm((b-7.4)/.51)),
                     ('想定外の通知を、テストで発見。',sm((b-7.94)/.65)*(1-sm((b-13.36)/.58))),
                     ('基準を75%に戻して、再テスト。',sm((b-13.97)/.59))]:
        label(head,msg,0,26*(1-show),80,MILK,'black',alpha=show*enter,track=-3)
    x = -532
    size = 1-.13*testing
    cy = 45-193*testing
    base = T(0,cy+130*(1-enter),-100*(1-enter),rx=5*(1-enter))
    drift = sin(pi*u)
    local = (b+10)*1.4
    env = T(x*u,mix(-146,cy-58*size+7*sin(b*.84),u)-50*drift,54+21*u+176*drift+44*hit,
            rx=mix(4*sin(local*.84+1),4*sin(b*.67),u),ry=mix(6*cos(local*.91+1),-6*cos(b*.62),u)+28*drift,
            rz=(-5+3*sin(b*.69))*u-8*drift,s=(1.22+.24*u+.09*hit)*size)
    glow(env @ T(z=-53-56*u),645+30*u,tint,.28-.04*u+.25*hit)
    if cross<1:
        envelope(env,1)
    if cross>0:
        envelope(env,2,cross)
    subject = T(x*u,mix(56,cy+156*size,u)+9*drift,s=(.754+.246*u)*size)
    label(subject,'管理者権限の変更',0,0,65,MILK,'black',track=-2)
    details = base @ T(x,0,s=size)
    label(details,'想定',-97,250,42,SUB,'bold',alpha=enter)
    label(details,'要確認',64,248,52,GOLD,'black',alpha=enter)
    if testing>.001:
        badge = details @ T(-139,27,174,s=testing)
        disc(badge,49,'#0a1530')
        arc(badge @ T(z=1),47,3,tint)
        label(badge,'03',0,1,42,MILK,'n')
        test_evidence(b,testing)
    if enter>.001:
        comparison(base @ T(333,0,s=size),enter,p,tint,hit)
    return 0,.45,.18*drift


# The same screenshot as flow.product. Draw each real node from its bounds
# in the 1800-wide graph, then settle onto the uncut source for the hold.
COLUMNS = (
    (flow.NODES[0],),
    (flow.NODES[1],(623,333,446,132),(623,495,446,132)),
    (flow.NODES[2],),
    (flow.NODES[3],(1523,333,484,132),(1523,495,484,132)),
)
LAND = (.92,1.23,1.54,1.85)


def build_flow(t,b):
    if b<.67:
        r.chat(t,9+b*CHAT_RATE)
    else:
        r.stage(t,intensity=1.12)
    entry = sm((b-.29)/.61)
    out = sm((b-3.66)/.47)
    label(I,'提案を反映して、フローで確認。',0,-398+45*(1-entry)-220*out,
          77,MILK,'black',alpha=entry*(1-out),track=-2)
    q = T(0,32+270*out,-90*out,rx=-6*out,s=.94)
    world = q @ T(-900,-305.5)
    if entry>0:
        slab(q @ T(z=-6),1810,621,24,8,2,'#6085b0',3,a=entry)
        slab(q,1804,615,21,1,0,'#1a1a1a',3,a=entry)
    blend = sm((b-1.96)/.24)
    if blend<1:
        for i,column in enumerate(COLUMNS):
            for j,(x,y,w,h) in enumerate(column):
                a = ease((b-LAND[i]+.56-.055*j)/.56)
                if not a:
                    continue
                rect = tuple(round(v*1868/1800) for v in (x-w/2,y-h/2,x+w/2,y+h/2))
                panel = world @ T(x,y+71*(1-a),3+84*(1-a),ry=-22*(1-a),s=.73+.27*a)
                glow(panel @ T(z=-1) @ scale(w/h,1),h*2,ICE,.36*sin(pi*a))
                slab(panel,w,h,18,0,0,white,3,shot('outage-flow',rect),a)
        for i in range(3):
            a = sm((b-LAND[i]+.09)/.4)
            wire(world,flow.PATHS[i],3,RED if i==2 else ICE,a=.72*a)
    if blend>0:
        slab(q @ T(z=8),1800,611,19,0,0,white,3,shot('outage-flow'),blend)
    for i in range(3):
        u = sm((b-1.57-.48*i)/.64)
        if 0<u<1:
            flow.signal(world @ T(z=3),i,u,sin(pi*u),flare=.29)
    glow(q @ T(623,-134,12) @ scale(2.55,1),220,RED,.31*sm((b-2.87)/.29))
    return 0,.65,.24*out


def mix_audio(path):
    music, fx, air, note, click, impact, paper, _, length, add = soundtrack.tracks(flow)
    at = flow.seconds
    rng = np.random.default_rng(93)

    def contact(beat, pan, gain):
        # Damped low body, then a short metallic response at the opposite ear.
        t = at(beat)
        x = length(.32)
        body = np.sin(2*pi*(105*x + 1.5*(1-np.exp(-80*x))))*np.exp(-23*x)
        body += .38*np.sin(2*pi*263*x)*np.exp(-34*x)
        body *= gain*(1-np.exp(-1800*x))
        add(t,body,pan)
        add(t+.027,.19*body,-pan)
        click(t+.004,pan,.48*gain)

    # The clicks follow the counter as the envelopes orbit.
    air(.56,1.03,.018,.86,2400)
    for i,beat in enumerate(ARRIVALS):
        click(at(beat), .41+.34*(i%10)/10, rng.uniform(.008,.026))
    for b in (4, cue_beat(12.87,GRAPH), cue_beat(7.17,AGENT)):
        note(at(b),880,.083,.67,.4)
        note(at(b+.24),1174.66,.065,.83,.37)
    air(at(3.88),.76,.026,.83,960)
    contact(4.16,.52,.111)
    air(at(6.86),1.53,.025,-.63)
    paper(at(7.92),.58)
    paper(at(9.06),.59)
    click(at(9.69),.52,.085)

    # Follow the physical glass layers as they meet. Detune the upper
    # partials slightly so the strike decays into the key of the music.
    u=length(1.29)
    for ending in (False,True):
        for i,(seat,hz) in enumerate(zip(macro.NODES,(440,587.33,880,1174.66))):
            t=(GLINT_FRAME+seat-macro.NODES[-1] if ending else seat)/60
            pan=(i-1.5)*.15 if ending else NODE_CENTRES[i][0]/960
            tone=sum(a*np.sin(2*pi*hz*f*u)*np.exp(-d*u)
                     for a,f,d in ((1,1,7),(.23,2.72,14),(.09,4.13,19)))
            tone*=(.056 if ending else .072)*(1-np.exp(-2100*u))
            add(t,tone,pan)
            add(t+.043,tone*.23,-pan+.13)
            add(t+.093,tone*.12,pan-.19)
            click(t,pan,.077)
    for b in (4,8,16,ROUTE_HIT,40,50,58,64,CHAT_BEAT,AGENT[0][0],84.82,OPEN_GLASS):
        impact(at(b),.105 if b!=16 else .15)
    air(537.5/60,.50,.035,1,4900)
    air(2882/60,.93,.032,-1,1450)
    impact(macro.NODES[-1]/60,.079)
    for b,pan in ((15.44,-1),(20.97,1),((PULL_BACK+OVERVIEW)/2,-1),(40,.8),(45.9,.7),
                  (49.86,-1),(58,1),(64,-.87),(CHAT_BEAT,1),(ASSEMBLE+.32,-1),
                  (AGENT[0][0],1),(84.8,-.71),(86.1,1)):
        air(at(b),.79,.026,pan,2200)
    for i,(start,stop) in enumerate(flow.TRAVEL):
        # Follow the light itself, which finishes ahead of the camera.
        air(at(cue_beat((start+stop)/2+.02,GRAPH)),.77,.021,.99,2700)
        arrival_beat=cue_beat(stop-.15,GRAPH)
        contact(arrival_beat,.34,.074 if i<2 else .095)
        note(at(arrival_beat),(440,587.33,880)[i],.073,.81,.26)
    for i in range(3):
        note(at(cue_beat(16.4+2*i,GRAPH)), (440,587.33,880)[i],.044,.53,(i-1)*.58)
    for lane,_,_,_,land in FLIGHTS:
        landed=ceil(at(40+land/1.4)*60)/60
        click(landed,(lane-1)*.9,rng.uniform(.015,.037))
    for i in range(3):
        note(ceil(at(44)*60)/60,(293.66,440,587.33)[i],.055,.71,(i-1)*.75)
        contact(40+(8.90+.13*i)/1.4,.72*(i-1),.076)
    paper(at(49.52),-.26)
    contact(50.58,-.54,.092)
    # Slider detents use the inverse of the very same easing as the thumb.
    for i in range(1,11):
        tick=at(50+slider_beat(i/10))
        click(tick,.27-i*.049,.11)
        note(tick,1370-52*i,.04,.102,.3-i*.06)
        reset = RESET_START+(RESET_END-RESET_START)*inverse_smooth(i/10)
        click(at(50+reset),-.12+i*.055,.062)
    change=50+slider_beat(.8)
    for j,start in enumerate(CHECKS):
        click(at(50+start+.22),-.72+j*.22,.082)
    contact(change,-.47,.091)
    contact(50+PASS_BEAT,.32,.086)
    for b,hz in ((change,293.66),(change+.22,220),(59.06,440),(59.34,293.66),
                 (50+PASS_BEAT,587.33),(50+PASS_BEAT+.25,880),(50+PASS_BEAT+.49,1174.66)):
        note(at(b),hz,.102,.71,.23 if b>64 else -.15)
    for local in (2.02,3.98,7.99):
        click(at(CHAT_BEAT+local/CHAT_RATE),.4,.092)
    for j,landing in enumerate(LAND):
        pan = -.75+.5*j
        contact(ASSEMBLE+landing,pan,.066)
        note(at(ASSEMBLE+landing),(293.66,440,587.33,880)[j],.052,.55,pan)
    for j in range(len(r.AGENT_QUERY)):
        typed=1.67+3.46*(j+1)/len(r.AGENT_QUERY)
        click(at(cue_beat(typed,AGENT)),-.52+j*.024,.066)
    for i,hz in enumerate((293.66,440,587.33)):
        note(GLINT_FRAME/60,hz,.089/(1+.45*i),1.78,.25*(i-1))

    # Keep the music at a fixed gain through every effect, including the results.
    mix=music*.79+fx*1.14
    if not np.isfinite(mix).all() or len(mix)!=(2840+HOLD_FRAMES)*800:
        raise ValueError('Unexpected signal or duration in Prism mix')
    mix*=min(1.12,.86/abs(mix).max())
    with wave.open(str(path),'wb') as out:
        out.setparams((2,2,soundtrack.RATE,0,'NONE','not compressed'))
        out.writeframes((mix*32767).astype('<i2').tobytes())
