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
import refined as r
import soundtrack
from film import BEAT, ICE, MILK, SUB, bar, disc, label, monitor, shine
from studio import ROOT, I, T, cl, ease, g, glow, scale, shade, slab, sm, white

HOLD_FRAMES = flow.HOLD_FRAMES
PLATES = ROOT / 'output' / 'prism-plates'
SHOTS = {'letter': range(138,538), 'logo': (*range(160), *range(277,870))}
GOLD, RED = '#ffca5a', '#ff6974'
# Hold the comparison for two beats, then follow the result to the downbeat.
DEPART, ROUTE_HIT, PULL_BACK, OVERVIEW = 30, 32, 33.75, 35.25
GRAPH = ((16,0),(18,2),(20.5,3.55),(21.7,4.75),(23,5.58),
         (24.5,7.04),(26.5,8.36),(28,9.91),(DEPART,11.29),
         (ROUTE_HIT,12.78),(PULL_BACK,13.78),(OVERVIEW,15.17),(40,22.8))
RESOLVE = 88  # final downbeat of Reveal Mode after the two-bar insert
CHORD_STEP = .09
GLINT_FRAME = soundtrack.FINAL_ATTACK_FRAME + HOLD_FRAMES
OPEN_GLASS = 86.5
AGENT = ((77,0),(78,1.67),(80,5.13),(81.25,7.17),(84,10.55),(85.52,12.08),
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


def prepare(shot, frames):
    script = ROOT / 'prism_cycles.py'
    updated = max(p.stat().st_mtime for p in (script, ROOT/'atelier.py', ROOT/'blender'/f'{shot}.blend'))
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
        self.single = preview
        self.blue = cinema.Compositor(preview)
        if not preview:
            cinema.prepare(shots={'letter':150})
            for shot, frames in SHOTS.items():
                prepare(shot, frames)

    def plate(self, name, n):
        if self.single and self.textures.get((name,0),(None,))[0] != n:
            prepare(name,[n])
        return super().plate(name,n)

    def title(self, m, split, light):
        self.mark(m, min(159,max(0,self.frame-537)), light)

    def urgent(self, m, color):
        # Preserve the graph's camera tilt and the actual envelope thickness.
        r.mail(m, color)

    def ending_mark(self, m, split, light):
        # One continuous Cycles take, including the travelling reflections.
        phase = self.beat-84+10.55 if self.beat < 84 else remap(self.beat,AGENT)
        n = min(869,160+round(phase*BEAT*60))
        self.mark(m,n,light)

    def opening(self,t,b):
        r.stage(t, intensity=1.2)
        pull=1-ease((b+.15)/4.14)
        clear=r.tween(b,6.84,8.58)
        exit=r.tween(b,14.99,16.14)
        self.mail_streams(b,clear,pull)
        # The two Cycles passes share camera, folds and lighting motion.
        # Change enamel on the alert beat without cutting away from the orbit.
        red=r.tween(self.frame,138,150)
        alarm=exp(-3*(b-4.32)**2)
        x=428+118*pull+15*clear-1170*exit
        y=(-8+17*sin(.69*b))*(1-clear)+(7*sin(b*.8)-9)*clear-98*exit
        z=50+990*pull-16*clear+1370*exit
        size=(1+.024*cos(.73*b))*(1-clear)+1.058*clear
        m=T(x,y,z,s=size)
        g.depth_func='1'
        glow(m @ T(z=-62),1410,'#76adff',.29*(1-red))
        glow(m @ T(z=-60),1670,'#fb2445',(.29+.32*alarm)*red)
        glow(m @ T(-70,-69,-72),1320,'#ffadb0',.18*red)
        r.ping(T(x,y,45),347,RED,(b-4.03)/1.52)
        if red<1:
            self.blue.put('letter',self.frame,m,1160)
        if red>0:
            self.put('letter',self.frame,m,1160,red)
        g.depth_func='<='
        return 20+(z-20)*(1-clear),23*(1-clear),.29*pull+.27*sin(pi*exit)

    def opening_type(self):
        b = self.beat
        a = ease((b-.08)/1.03)
        k = r.tween(b,6.07,7.1)
        off = r.tween(b,14.8,15.8)
        if k<1:
            q=T(-805,-103*k)
            label(q,'今日の問い合わせ',0,-191,59,MILK,'bold','l',a*(1-k))
            count=1+int(99*sm((b-.21)/3.62))
            label(q,str(count),-16,0,315,MILK,'e','l',a*(1-k),track=-15)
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
        def camera(s):
            beat=(s+offset-.095)/BEAT
            if b<16:
                return self.opening(s,beat)
            if b<40:
                # The repeated music starts at beat 32. Keep the sky moving
                # continuously, but sample the repeated section's actual kicks.
                kick_time=s-flow.HOLD if s>=flow.seconds(32)-.048 else s
                return flow.product(s,remap(beat,GRAPH),self,kick_time=kick_time,overlay_type=True)
            if b<50:
                return r.sorting(s,(beat-40)*1.4,frame_beat=(b-40)*1.4,keep_counts=True)
            if b<58:
                return gauge(s,beat-50)
            if b<70:
                return test(s,beat-58,b>=64)
            if b<77:
                return r.chat(s,(beat-70)*10/7)
            # Sample the flash once per frame so the shutter cannot leak it
            # into the frame preceding the music attack.
            phase=(self.frame-GLINT_FRAME)/(60*BEAT)
            return r.agent(s,remap(beat,AGENT),self.ending_mark,glint_phase=phase,draw_type=False)
        # Typeset once after the lens pass, clear of the 3D arcs and bloom.
        def overlay():
            if b<16:
                self.opening_type()
            elif b<40:
                r.brand_type(remap(b,GRAPH))
            elif b>=OPEN_GLASS:
                r.ending_type(remap(b,AGENT))
        # The last cut uses only the highlight on the glass.
        flash=max(0,1-min(abs(b-z) for z in (4,16,40,50,58,64,70,77))/.31)**3
        fast=any(a<b<z for a,z in ((0,1.8),(4,7.7),(15,17.7),(20.5,21.7),(23,24.6),
            (26.5,28.1),(DEPART,ROUTE_HIT+.05),(PULL_BACK,OVERVIEW+.05),(40,41.1),(49.3,51.1),(57.4,59.1),
            (63.4,64.6),(69.4,71),(76.4,78.1),(84,87.8)))
        return optics.render(t-offset,camera,7 if fast else 3,.13*flash,overlay)


def gauge(t, beat):
    r.stage(t, intensity=.95)
    return threshold_panel(5.79+beat*(16.27-5.79)/8)


def threshold_panel(b, *, draw_mail=True):
    enter=ease((b-5.79)/.94)
    out=sm((b-15.36)/.91)
    q=T(0,1240*(1-enter)-1150*out, -270*(1-enter), rx=16*(1-enter))
    p=sm((b-9.8)/2.38)
    cross=sm((p-.78)/.04)
    h=75-10*p
    tx=(h-70)*38
    mx=-114
    col=RED if p>=.8 else GOLD
    band=35
    for i in range(41):
        x=(i-20)*38
        tall=i%5==0
        bar(q,x,band-31,3 if tall else 2,28 if tall else 12,ICE,1,.85 if tall else .4)
        if i%10==0:
            label(q,str(i+50),x,band-81,34,SUB,'n')
    for a,z,c in [(-760,tx-570,'#49eac1'), (max(-760,tx-570),tx,GOLD),(tx,760,RED)]:
        if z>a:
            bar(q,(a+z)/2,band,z-a,11,c,2)
            glow(q @ T((a+z)/2,band,1) @ scale((z-a)/140,.4),250,c,.14)
    glow(q @ T(tx,band,3),221,RED,.38)
    disc(q @ T(tx,band,4),25,MILK)
    disc(q @ T(tx,band,5),17,RED)
    bar(q,tx,band+45,3,54,RED,4)
    label(q,'通知基準  '+str(ceil(h))+'%',tx,band+112,53,MILK,'bold')
    if 0<p<1:
        shine(q @ T(tx,band,6),RED,.48*sin(pi*p))
    pulse=exp(-6*(b-11.5)**2)
    glow(q @ T(mx,band-5,6),165,col,.41)
    bar(q,mx,band-63,4,125,MILK,8)
    disc(q @ T(mx,band,10),11,MILK)
    if draw_mail:
        env=q @ T(mx,-190+6*sin(b),28,ry=9*sin(b*.74),rz=-6+4*cos(b),s=.98+.16*pulse)
        glow(env @ T(z=-42),520,col,.26+.24*pulse)
        r.mail(env,col)
        r.ping(q @ T(mx,band,14),66,RED,(b-11.5)/1.07)
    title=ease((b-6.22)/.82)
    label(q,'引き継ぎの必要性',93,-379,56,MILK,'bold','r',title)
    label(q,'67%',125,-389,116,ICE,'e','l',title,track=-4)
    for a,name,c in [(1-cross,'要確認',GOLD),(cross,'担当者に即時通知',RED)]:
        u=ease((b-6.7)/.89)*a
        label(q,name,0,308+37*(1-u),103,c,'black','c',u,track=-3)
    label(q,'判定例  ／  管理者権限の変更',0,438,37,SUB,'medium',alpha=enter)
    return 0,.5,.28*(1-enter+out)

def test(t, beat, ok):
    b=16+beat*4/3
    r.stage(t, sm((b-23.42)/1.16), intensity=1.02)
    return test_panel(b,ok)


def test_panel(b, ok, *, short=False):
    enter=ease((b-15.95)/1.25)
    focus=sm((b-17.25)/1.17) if short else sm((b-16.9)/1.04)
    out=sm((b-30.86)/.82) if short else sm((b-31.34)/.86)
    turn=sm((b-23.42)/1.16)
    show=abs(2*turn-1)
    tilt=sin(turn*pi)
    q=T(0, 36+990*(1-enter)-75*focus+1120*out, -137*(1-enter)-122*focus-310*tilt,
        ry=-16*(1-enter)+8*tilt,rx=8*(1-enter)-8*tilt)
    monitor(q,'tests-75' if ok else 'tests-65',1512)
    headline='通知基準を75%に戻して、再テスト。' if ok else '想定外の通知を、テストで発見。'
    label(I,headline,0,-412-420*out+54*(1-enter),76,'#122345' if ok and not short else MILK,'black',alpha=enter*show,track=-2)
    if focus:
        w=T(0,155+83*focus+1040*out+(398 if short else 484)*tilt,45*focus,s=.78+.22*focus)
        edge,base=('#43cdae','#082323') if ok else ('#d5737b','#241423')
        shade(w @ T(0,19,-18),2110,475,.93*focus)
        slab(w @ T(z=1),1590,245,36,6,2,edge,3,a=focus)
        slab(w @ T(z=3),1585,240,34,0,0,base,3,a=focus)
        r.result_mail(w,b,focus,GOLD if ok else RED)
        if ok:
            label(w,'管理者権限の変更',-486,-5,60,MILK,'bold','l',focus)
            label(w,'→',74,-4,70,ICE,alpha=focus)
            label(w,'要確認',334,-7,86,GOLD,'black',alpha=focus)
            r.tick(w @ T(613,0,20,s=1.47),cl((b-25.02)/.94),r.MINT)
        else:
            for x,txt,val,c in [(-343,'期待した結果','要確認',GOLD),(334,'変更後の結果','担当者に即時通知',RED)]:
                label(w,txt,x,-57,39,SUB,'bold',alpha=focus)
                label(w,val,x,29,75,c,'black',alpha=focus)
            label(w,'→',-88,20,72,MILK,alpha=focus)
    if ok:
        a=ease((b-25.31)/1.08)
        label(I,'4件すべて合格',0,439+35*(1-a)+420*out,60,r.MINT if short else '#006151','black',alpha=a*(1-out))
    else:
        label(I,'通知基準 75% → 65%  ／  4件中1件が不合格',0,443+320*out,42,ICE,'bold',alpha=focus*show)
    return 0,1.,.33*(1-enter+out+tilt)



def mix_audio(path):
    music, fx, air, note, click, impact, paper, *_ = soundtrack.tracks(flow)
    at = flow.seconds
    sr = soundtrack.RATE
    rng = np.random.default_rng(93)

    # The clicks follow the counter as the envelopes orbit.
    air(.56,1.03,.018,.86,2400)
    for i,beat in enumerate(ARRIVALS):
        click(at(beat), .41+.34*(i%10)/10, rng.uniform(.008,.026))
    for b in (4, cue_beat(12.87,GRAPH), cue_beat(7.17,AGENT)):
        note(at(b),880,.083,.67,.4)
        note(at(b+.24),1174.66,.065,.83,.37)
    air(at(6.86),1.53,.025,-.63)
    paper(at(7.92),.58)
    paper(at(9.06),.59)
    click(at(9.69),.52,.085)

    # Follow the physical glass layers as they meet. Detune the upper
    # partials slightly so the strike decays into the key of the music.
    for beats,pan in (((17.02,17.32,17.63),-.55),
                      ((OPEN_GLASS,cue_beat(13.72,AGENT),cue_beat(14.56,AGENT)),0)):
        u=np.arange(sr)/sr
        for i,hz in enumerate((587.33,880,1174.66)):
            t=at(beats[i])
            tone=sum(a*np.sin(2*pi*hz*f*u)*np.exp(-d*u)
                     for a,f,d in ((1,1,7),(.23,2.72,14),(.09,4.13,19)))
            tone*=.076*(1-np.exp(-2100*u))
            k=round(t*sr)
            fx[k:k+sr] += tone[:,None]*np.array([1-pan,1+pan])
            click(t,pan,.077)
    for b in (4,8,16,17.63,ROUTE_HIT,40,50,58,64,70,77,84.82,OPEN_GLASS):
        impact(at(b),.105 if b!=16 else .15)
    for b,pan in ((15.95,-1),(20.97,1),((PULL_BACK+OVERVIEW)/2,-1),(40,.8),(45.9,.7),
                  (49.98,-1),(58,1),(64,-.87),(69.98,1),(76.96,-1),(84.8,-.71),(86.1,1)):
        air(at(b),.79,.026,pan,2200)
    for i,(start,stop) in enumerate(flow.TRAVEL):
        # Follow the light itself, which finishes ahead of the camera.
        air(at(cue_beat((start+stop)/2+.02,GRAPH)),.77,.021,.99,2700)
        contact=at(cue_beat(stop-.15,GRAPH))
        click(contact,.3,.084)
        note(contact,(440,587.33,880)[i],.067,.69,.26)
    for i in range(3):
        note(at(cue_beat(16.4+2*i,GRAPH)), (440,587.33,880)[i],.044,.53,(i-1)*.58)
    for i,(lane,_,_) in enumerate(r.BEFORE):
        landed=ceil(at(40+r.transit(i)[2]/1.4)*60)/60
        click(landed,(lane-1)*.9,rng.uniform(.016,.046))
    for i in range(3):
        click(at(40+(8.90+.13*i)/1.4),.72*(i-1),.084)
    # Slider detents use the inverse of the very same easing as the thumb.
    for i in range(1,11):
        tick=at(50+slider_beat(i/10))
        click(tick,.27-i*.049,.11)
        note(tick,1370-52*i,.04,.102,.3-i*.06)
    change=50+slider_beat(.8)
    for b,hz in ((change,293.66),(change+.22,220),(59.39,440),(59.64,293.66),
                 (64.78,587.33),(65.03,880),(65.27,1174.66)):
        note(at(b),hz,.102,.71,.23 if b>64 else -.15)
    for local in (2.02,3.98,7.99):
        click(at(70+local*.7),.4,.092)
    for j in range(len(r.AGENT_QUERY)):
        typed=1.67+3.46*(j+1)/len(r.AGENT_QUERY)
        click(at(cue_beat(typed,AGENT)),-.52+j*.024,.066)
    for i,hz in enumerate((293.66,440,880)):
        note(at(RESOLVE+CHORD_STEP*i),hz,.106/(1+.45*i),2.52,.17*(i-1))

    # Keep the music at a fixed gain through every effect, including the results.
    mix=music*.79+fx*1.14
    if not np.isfinite(mix).all() or len(mix)!=(2840+HOLD_FRAMES)*800:
        raise ValueError('Unexpected signal or duration in Prism mix')
    mix*=min(1.12,.86/abs(mix).max())
    with wave.open(str(path),'wb') as out:
        out.setparams((2,2,sr,0,'NONE','not compressed'))
        out.writeframes((mix*32767).astype('<i2').tobytes())
