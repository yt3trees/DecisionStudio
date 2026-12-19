"""Short film about the 67% notification example. Render with --short."""
import subprocess
import wave
from math import sin, cos, pi, exp

import numpy as np

import cinema
import optics
import refined as r
import studio as st
from film import label, bar, arc, BEAT, MILK, ICE, INK
from prism import threshold_panel, test_panel, RED, GOLD
from studio import I, T, glow, slab, ease, sm, scale
from soundtrack import FINAL_ATTACK_FRAME
from tools_video import ROOT, ffmpeg

r.sky, r.sky_pass = optics.screen(cinema.SKY)
N = 1241
START = (2840-N)/60
ORIGIN = .095+48*BEAT

def opening(b):
    zoom = 1-ease(b/1.8)
    out = sm((b-5.28)/1.20)
    lid = sm((b-.46)/1.04)*(1-sm((b-5.34)/.83))
    lift = sm((b-1.18)/.89)*(1-sm((b-4.93)/.64))
    pos = T(430-544*out, 12+127*lift+14*sin(b)-205*out, 440*zoom+28*out,
            rx=7*zoom, ry=-32*zoom-6+5*sin(.85*b)-7*out, rz=-6+2*sin(b)+7*lift-18*zoom+2*out,
            s=2.67+.55*zoom-1.69*out)
    for i in range(3):
        ring = T(448,0,-430,rx=16+6*i,ry=-23,rz=25*i+21*b,s=1+out)
        arc(ring,525+68*i,1.6,ICE,a=.24*(1-out))
        glow(ring @ T(0,-525-68*i,5),78,ICE,.71*(1-out))
    glow(pos @ T(z=-69),569,GOLD,.22)
    r.mail(pos,GOLD,188*lid)
    if lift:
        q=pos @ T(-4*lift,-135*lift,-4,rz=-3*lift)
        slab(q @ T(0,41*lift) @ scale(1,1+82*lift/158),215,158,9,1,.4,'#fffaf2',3)
        slab(q @ T(-55,-53,1),65,20,5,0,0,'#ffe6ae',3)
        label(q,'本日中',-55,-54,13,'#804317','black',z=1.4)
        label(q,'管理者権限を',-87,-21,23,INK,'black','l',z=1)
        label(q,'変更したいです。',-87,8,21,INK,'bold','l',z=1)
        bar(q,-19,39,134,2,'#d2d5de')
        bar(q,-48,49,76,2,'#d2d5de')
    x=-811-1200*sm((b-5.03)/.9)
    k=ease((b-.08)/.98)
    bar(I,x+42,-210,84*k,5,GOLD)
    label(I,'問い合わせの振り分け',x+110,-214,41,ICE,'bold','l',k)
    r.caption('この依頼、',x,-63,123,b-.1)
    r.caption('すぐ通知する？',x-3,107,124,b-.59,GOLD,track=-6)
    return 0,3.5,.26*zoom

def end(b,phase):
    b-=8
    e=ease((b-23.68)/.67)
    logo=T(0,-164+150*(1-e),620*(1-e),ry=-67*(1-e)+5*sin(b),rz=19*(1-e),s=.68+.78*(1-e))
    r.icon(logo,1-e,0 if phase<0 else exp(-21*phase**2))
    return 0,1.,0

def end_type(b):
    b-=8
    a=ease((b-24.12)/1.07)
    label(I,'Decision Studio',0,89+80*(1-a),148,MILK,'e',alpha=a,track=-5)
    r.caption('AIの判断を、テストできるルールに。',0,261,61,b-24.41,ICE,'c',weight='bold')

def frame(t):
    t+=START
    b=(t-ORIGIN)/BEAT
    def camera(time):
        k=(time-ORIGIN)/BEAT
        r.stage(time,intensity=.77,kick_gain=1-r.tween(k,31.4,31.68))
        if b<5.48: return opening(k)
        if b<6.6:
            opening(k)
            st.g.depth_func='1'
        if b<16: return threshold_panel(k,draw_mail=b>=6.6)
        if b<31.68: return test_panel(k,b>=24,short=True)
        return end(k,(round(t*60)-FINAL_ATTACK_FRAME)/(60*BEAT))
    flash=max(0,1-min(abs(b-z) for z in (6.6,16,24))/.36)**3
    overlay=(lambda: end_type(b)) if b>=31.68 else None
    return optics.render(t,camera,8 if b<2 or 5<b<7 or 15.2<b<17 or 23<b<25 or 31<b<33 else 3,.15*flash,overlay)

def mix_audio(path):
    sr=48000
    buf=subprocess.check_output([ffmpeg(),'-v','error','-i',str(ROOT/'Reveal Mode.mp3'),'-ar',str(sr),'-ac','2','-f','f32le','-'])
    music=np.frombuffer(buf,dtype='<f4').reshape(-1,2)[round(START*sr):2840*800].copy()
    x=np.arange(len(music))/sr
    gain=.68*np.clip(x/.13,0,1)*np.clip((N/60-x)/.23,0,1)
    music*=gain[:,None]
    rng=np.random.default_rng(27)
    def add(beat,s,pan=0):
        pos=round((ORIGIN-START+beat*BEAT)*sr)
        music[pos:pos+len(s)] += s[:,None]*np.array([1-pan,1+pan])
    for beat,freq,gain,decay,pan in [(1.35,880,.099,10,.27),(1.58,1174.66,.072,9,.27),
            (6.6,587.33,.094,9,-.17),(11.50,293.66,.138,8,-.15),(11.72,220,.12,8,-.15),
            (18.42,440,.12,9,0),(18.67,293.66,.106,6,0),(25.07,587.33,.11,6,.2),(25.32,880,.105,6,.22),(25.57,1174.66,.091,5,.19),
            (32,293.66,.1,3,0),(32.08,440,.07,3,.16),(32.21,880,.055,3,-.16)]:
        u=np.arange(sr*2)/sr
        add(beat,np.sin(2*pi*u*freq)*gain*np.exp(-decay*u)*(1-np.exp(-1200*u)),pan)
    for beat in [1.26,5.88,15.91,18.39,23.93,31.96]:
        u=np.arange(28800)/sr
        noise=np.convolve(rng.normal(0,1,len(u)),np.ones(21)/np.sqrt(21),'same')
        add(beat-.30/BEAT,noise*np.sin(pi*u/.6)**4*.033)
    for i in range(1,11):
        u=np.arange(2200)/sr
        add(9.8+2.38*np.interp(i/10,np.linspace(0,1,201)**2*(3-2*np.linspace(0,1,201)),np.linspace(0,1,201)),
            (.33*rng.normal(size=len(u))+np.sin(2*pi*(1370-i*52)*u))*.102*np.exp(-141*u),.3-i*.06)
    music*=.69/abs(music).max()
    with wave.open(str(path),'wb') as f:
        f.setparams((2,2,sr,0,'NONE','not compressed'))
        f.writeframes((music*32767).astype('<i2').tobytes())
