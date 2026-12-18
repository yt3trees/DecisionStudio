"""Decision Studio product film. Time is measured in beats of Reveal Mode."""
from math import sin, cos, pi, exp
from functools import lru_cache
import optics
from studio import (I, T, scale, draw, slab, ring, cord, sm, cl, ease, mix, shade,
                    glow, shot, text, white, g, gl, response)
from inbox import BEFORE

ICE = '#a9cdff'
BLUE = '#427bff'
GOLD = '#ffbe48'
HOT = '#ff6460'
GREEN = '#45e4bd'
INK = '#111620'
MILK = '#f6f8ff'
STEEL = '#adc4e2'
SUB = '#acb9d1'
BEAT = .5535

def label(m, s, x, y, size, color=MILK, weight='bold', align='c', alpha=1, z=6, track=0):
    text(m,s,x,y,size,color,weight,align,alpha,z,space=track)

def bar(m,x,y,w,h,c,z=1,a=1):
    if w>0 and h>0:
        slab(m @ T(x,y,z) @ scale(w,h),1,1,0,0,0,c,3,a=a)

def disc(m,r,c,mode=3):
    slab(m,2*r,2*r,r,0,0,c,mode)

def wire(m,pts,w,c,mode=3,a=1):
    draw(cord(tuple(pts),w),m,c,mode,a=a)

def arc(m,r,d,c,mode=3,a=1):
    draw(ring(r,d),m,c,mode,a=a)

def shine(m,col,strength):
    glow(m,620,col,.27*strength)
    glow(m,155,col,.56*strength)
    glow(m @ scale(9,.2),110,col,.6*strength)
    glow(m @ scale(2,.3),53,white,.94*strength)

def line_in(s,x,y,size,b,color=MILK,weight='black',align='l',track=-2):
    a=ease(b/1.16)
    label(I,s,x,y+68*(1-a),size,color,weight,align,a,track=track)

def chrome(m,w,h,r,base='#10141f'):
    shade(m @ T(0,35,-79),w*1.44,h*1.59,.8)
    slab(m @ T(z=-18),w+12,h+12,r+6,26,7,'#bdcce4',6)
    slab(m @ T(z=-8),w+8,h+8,r+4,14,4,'#323b4a',8)
    slab(m,w,h,r,12,4,base,8)

def monitor(m,name,w,crop=None):
    img=shot(name,crop)
    h=img.height*w/img.width
    chrome(m,w+25,h+25,30)
    slab(m @ T(z=2),w,h,20,0,0,white,3,img)

def seal(m,opening=0):
    """Four machined rings on a dark, layered face."""
    q=m @ T(z=-130*opening)
    glow(q @ T(0,0,-120),956,ICE,.23)
    slab(q,404,404,98,45,12,STEEL,6)
    slab(m @ T(z=-57*opening+10),400,400,96,22,6,'#192337',8)
    slab(m @ T(z=17),396,396,94,14,5,'#b2c9dc',6)
    slab(m @ T(z=20),388,388,91,8,3,'#0d1422',8)
    q=m @ T(z=36+85*opening)
    for i in (-1,1):
        for j in (-1,1):
            wire(q,[(85*i,29*j,0),(31*i,79*j,0)],13,STEEL,6)
            wire(q @ T(z=7),[(85*i,29*j,0),(31*i,79*j,0)],8,MILK,2)
    for x,y in [(-114,0),(0,-106),(114,0),(0,106)]:
        k=q @ T(x,y,0)
        arc(k,35,17,STEEL,6)
        arc(k @ T(z=8),35,11,MILK,2)
        glow(k @ T(z=12),158,ICE,.18)

def letter(m,col):
    slab(m @ T(z=-7),242,166,23,18,5,STEEL,6)
    slab(m,240,164,22,12,4,col,7)

def cover(t,b):
    """Spiral of mail resolves into a single urgent envelope."""
    optics.start(t,silk=.55)
    pull=1-ease(b/5.6)
    rush=sm((b-6.6)/1.42)
    # Five lanes on a common helix. Focus on its nearest turn.
    anchor=T(448+80*pull,10,-80+1160*pull+1120*rush,rx=7,ry=-9,rz=-25+21*pull)
    for i in range(99):
        lane,slot=divmod(i,20)
        f=(slot-9.5)*.314+lane*.46+b*.115
        radius=458+lane*189
        x=radius*cos(f)
        y=radius*sin(f)*.65
        z=-radius*(.85+.8*sin(f)) - 200*lane
        q=anchor @ T(x,y,z,27*cos(f),32*sin(f)+23,28*sin(3*f)+7*lane,.8+lane*.05)
        letter(q,('#8496b4','#637899','#a5bfdc','#8d9bb1','#7386a4')[lane])
    m=T(416-365*rush,20+32*sin(b*.73),160+780*pull+865*rush,
        10-12*pull,-24+19*rush,-12+12*rush,s=2.48+.14*sin(b*.56)+1.9*rush)
    glow(m @ T(z=-80),640,ICE,.41)
    letter(m,'#bedcff')
    dot=m @ T(98,-66,12)
    disc(dot,20,HOT)
    label(dot,'1',0,-1,25,white,'e')
    glow(dot @ T(z=1),145,HOT,.3+.18*sin(3*b))
    g.disable(gl.DEPTH_TEST)
    a=sm((b-.6)/1.45)*(1-sm((b-6.6)/.79))
    shade(T(-583,0),1870,1890,.93*a)
    if a:
        g.enable(gl.DEPTH_TEST)
        g.depth_func='1'
        q=T(-810,45*(1-a))
        label(q,'今日の問い合わせ',0,-186,61,MILK,'bold','l',a,track=2)
        n=min(100,1+int(99*sm((b-.25)/5.5)))
        label(q,str(n),-17,15,330,MILK,'e','l',a,track=-15)
        label(q,'件',len(str(n))*174+10,94,79,ICE,'black','l',a)
    return 70,17-6*a,.91*(pull+rush)

def urgent(t,b):
    # Pull the request from behind the front of the envelope.
    exit=sm((b-6.85)/1.2)
    optics.start(t,paper=1)
    k=ease(b/2.15)
    m=T(442-100*exit,133+79*(1-k),-30+480*(1-k)+1120*exit,
        -10+10*k,-23+16*k,10-6*k+21*exit,s=2.66)
    shade(m @ T(10,24,-60),350,268,.31)
    slab(m @ T(z=-15),240,164,21,9,3,'#243451',8)
    for i,(tag,first,last) in enumerate([('質問','営業時間を','教えてください。'),
                                         ('至急','すべてのサービスが','停止しています。')]):
        lift=ease((b-.15-3.3*i)/1.65)
        swap=sm((b-3.34)/1.16) if i==0 else 0
        paper=m @ T(-7*lift-13*swap,-130*lift+12*swap,-13+4*i,rz=-6*lift-12*swap)
        slab(paper,218,165,9,3,1,'#fffcf9' if i else '#f8fbff',3)
        slab(paper @ T(-66,-56,1),46,19,5,0,0,'#fee4e2' if i else '#dbeaff',3)
        label(paper,tag,-66,-56,11,'#c43336' if i else '#2255aa','black',z=2)
        label(paper,first,-89,-25,16,INK,'bold','l',z=2)
        label(paper,last,-89,-1,16,INK,'bold','l',z=2)
        bar(paper,-16,26,148,2,'#cdd5e2',2)
    slab(m,240,164,21,8,2,'#263c62',7)
    line_in('100件のうち、',-813-950*exit,-95,103,b-.26,INK)
    line_in('どれから対応する？',-813-950*exit,49,88,b-1.41,'#2152cc')
    return 0,4.2*exit,.78*exit

def product(t,b):
    optics.start(t,silk=1.55)
    spin=ease(b/2.45)
    slide=sm((b-3.32)/1.34)
    punch=sm((b-5.14)/1.77)
    m=T(-514*spin,-60+65*spin-920*slide,550*(1-spin),rx=-27*(1-spin),
        ry=-64*(1-spin)-12+2*b,rz=-26*(1-spin),s=.91+1.4*(1-spin))
    if slide<1:
        seal(m,1-spin)
        label(I,'Decision Studio',-270,-45-920*slide,144,MILK,'e','l',ease((b-.59)/1.1),track=-6)
        label(I,'問い合わせを、AIで振り分ける。',-256,103-920*slide,53,ICE,'bold','l',ease((b-1.06)/.88))
        shine(m @ T(-110+195*sm(b/3),-145,57),ICE,exp(-3*(b-1.85)**2))
    if slide>0:
        # Dolly toward the highlighted gate in the actual app screenshot.
        m=T(-10+118*punch,1220*(1-slide)+138*punch,-210+232*punch,
            rx=17*(1-slide),ry=-9+9*punch,rz=-3+3*punch,s=.96+.61*punch)
        monitor(m,'ja',1830)
    return 0,0,.42*sin(pi*slide)


# Keep the display examples in the same order as the three output lanes.
LANES = ((GREEN,'自動返信','営業時間の質問'),
         (GOLD,'要確認','管理者権限の変更'),
         (HOT,'担当者に即時通知','全サービスの停止'))


def landing_cues():
    for i,(lane,_,_) in enumerate(BEFORE):
        yield .095+(24+mail_delay(i)+1.99)*BEAT, (lane-1)*.84


def mail_delay(i):
    return .62+3.18*((53*i+29)%100)/100


def stream(t,b):
    """One unsorted inbox, three destinations, then one example from each."""
    optics.start(t,silk=.8)
    enter=ease(b/1.14)
    focus=sm((b-7.38)/1.52)
    close=sm((b-13.16)/.87)
    world=T(0,40+880*close,-75*(1-enter),rx=12*(1-enter),ry=4*cos(b*.39)*(1-focus),
            rz=-9*(1-enter),s=1+.025*sin(b*.44))
    counts=[0,0,0]
    for i,(lane,x,y) in enumerate(BEFORE):
        # Spread the sources across a shuffled 20x5 tray with 3D parallax.
        index=(i*37+13)%100
        col,row=index%20,index//20
        delay=mail_delay(i)
        flight=sm((b-delay)/1.99)
        if flight==1:
            counts[lane]+=1
        if focus==1:
            continue
        source_x=76*(col-9.5)
        source_y=57*(row-2)-27
        arc_height=sin(pi*flight)
        reveal=ease((b-.025*col)/.99)
        x=mix(source_x,x,flight)
        y=mix(source_y,(y-74)*1.12,flight) - (66+index%4*16)*arc_height
        z=(1-reveal)*-560+(155+index%4*42)*arc_height
        q=world @ T(x,y+805*(1-reveal),z,rx=18*arc_height,ry=24*arc_height,
                    rz=(lane-1)*16*arc_height+45*(1-reveal),s=.241*(1+.38*arc_height)*(1-focus))
        tint=LANES[lane][0] if flight>.32 else STEEL
        if arc_height>.01:
            glow(q @ T(z=-32),620,tint,.45*arc_height)
        letter(q,tint)
    for lane,(color,name,example) in enumerate(LANES):
        x=(lane-1)*566
        bar(world,x,201,459,2,color,a=enter*.64)
        center=x+(-226+len(name)*19.5)*(1-focus)
        label(world,name,center,269-3*focus,39,color,'bold',alpha=enter)
        label(world,str(counts[lane]),x+223,261,75,MILK,'e','r',enter*(1-focus))
        if focus>0:
            q=world @ T(x,-134,12,ry=(lane-1)*(15-6*focus),rz=8*(lane-1)*(1-focus),
                        s=1.02*focus)
            glow(q @ T(z=-29),567,color,.19)
            letter(q,color)
            label(world,example,x,62,46,MILK,'bold',alpha=focus)
            label(world,'↓',x,142,48,color,'medium',alpha=focus)
    a=sm((b-7.78)/.56)
    label(I,'100件の問い合わせを、一括で振り分け。',0,-365-45*a,76,MILK,'black',
          alpha=enter*(1-a),track=-2)
    label(I,'障害の報告は、すぐに担当者へ。',0,-365+52*(1-a),80,MILK,'black',alpha=a*(1-close),track=-2)
    label(I,'振り分け例',0,452,27,SUB,'medium',alpha=enter*(1-close))
    return 0,.85,.43*(1-enter+close)


def compose(t,b):
    """The UI image is captured from the app with an illustrative exchange."""
    optics.start(t,silk=1.2)
    slide=ease(b/1.53)
    reply=sm((b-2.42)/.95)
    proposal=sm((b-4.21)/1.23)
    out=sm((b-9.13)/.89)
    line_in('振り分けルールは、',-836-1050*out,-132,68,b,MILK)
    line_in('AIと作る。',-839-1050*out,-5,105,b+.02,ICE)
    a=ease((b-4.33)/1.24)*(1-out)
    bar(I,-771,136,124,4,ICE,a=a)
    label(I,'テストも一緒に提案',-834,212,44,MILK,'bold','l',a)
    # The user request stays visible while the assistant reply unfolds below it.
    m=T(358+1450*(1-slide+out),-2,ry=-9+7*slide+3*sin(b*.55),s=1.16)
    y=147-82*reply-65*proposal
    img=shot('chat-routing',(265,24,851,121))
    slab(m @ T(119,-225+y,6),586,97,34,0,0,white,3,img)
    if reply:
        q=m @ T(0,-100+y+28*(1-reply),6)
        slab(q,878,115,12,0,0,white,3,shot('chat-routing',(0,132,878,247)),reply)
    if proposal:
        q=m @ T(0,132+y+58*(1-proposal),5)
        slab(q,878,350,13,0,0,white,3,shot('chat-routing',(0,246,878,596)),proposal)
    if b>6.96:
        p=sm((b-6.96)/1.06)
        q=m @ T(373-152*p,330-109*p,10)
        disc(q,16,INK)
        arc(q @ T(z=1),17,2,white)
        u=cl((b-8.05)/.77)
        arc(q @ T(z=3,s=1+2.8*u),18,1.2,INK,a=1-u)
    label(m,'会話例',0,358,24,SUB,'medium')
    return 0,.5,.35*(1-slide+out)


def verify(t,b):
    optics.start(t,paper=1.)
    enter=ease(b/1.34)
    close=sm((b-7.12)/.91)
    m=T(0,16+860*(1-enter)+1040*close,-84+10*b,rx=10*(1-enter),ry=-7+1.41*b,s=.99)
    monitor(m,'tests-75',1660)
    line_in('想定どおりに振り分けられるか、テスト。',0,-401,69,b+.1,INK,'black','c')
    for j in range(4):
        a=cl((b-1.32-.63*j)/.93)
        if 0<a<1:
            glow(m @ T(565,-101+108*j,7),207,GREEN,.44*sin(pi*a))
    a=ease((b-3.85)/1.15)*(1-close)
    label(I,'4件すべて合格',0,405+22*(1-a),66,'#00634f','black',alpha=a)
    label(I,'Mock テスト',0,477,26,'#35465e','medium',alpha=a)
    return 0,1,.3*close


def notebook(q):
    for i in [2,1,0]:
        slab(q @ T(-12*i,9*i,-20*i,rz=-7*i),216,251,20,14,4,
             ('#f1f6ff','#6986b4','#283d60')[i],8)
    for i,w in enumerate((122,152,115,135)):
        bar(q,-75+w/2,-66+i*29,w,9,'#466198',5)
    glow(q @ T(69,80,17),242,BLUE,.34)
    slab(q @ T(83,78,18),119,119,59,14,5,BLUE,2)
    wire(q @ T(83,78,24),[(-26,0,0),(-7,19,0),(27,-17,0)],7,white)


def branch(q):
    chrome(q,265,242,39)
    wire(q,[(-56,-59,14),(-56,59,14)],9,ICE,2)
    wire(q,[(57,59,14),(57,-4,14),(49,-24,14),(34,-31,14),(12,-31,14)],8,ICE,2)
    wire(q,[(33,-54,14),(9,-31,14),(33,-8,14)],7,ICE,2)
    for x,y in ((-56,-60),(-56,60),(57,60)):
        disc(q @ T(x,y,18),23,INK)
        arc(q @ T(x,y,23),19,6,ICE,2)


def use_cases(t,b):
    optics.start(t,silk=1.1)
    line_in('問い合わせ以外の業務にも。',0,-391,73,b+.05,MILK,'black','c')
    out=sm((b-7.12)/.9)
    for i,(art,title,task) in enumerate([
            (notebook,'議事録','対応が必要な作業を抽出'),
            (branch,'コードレビュー','追加の承認が必要か判定')]):
        a=ease((b-.24-.98*i)/1.8)
        x=(2*i-1)*438
        m=T(x,985*(1-a+out))
        art(m @ T(0,-82,32,rx=-9+6*sin(.6*b),ry=(1-2*i)*(36-25*a+7*cos(b*.64)),
                  rz=(2*i-1)*(26-22*a),s=1.09))
        label(m,title,0,171,63,MILK,'black')
        label(m,task,0,275,47,ICE,'bold')
    return 0,1,.31*out


def camera(t):
    b=(t-.095)/BEAT
    if b<8: return cover(t,b)
    if b<16: return urgent(t,b-8)
    if b<24: return product(t,b-16)
    if b<38: return stream(t,b-24)
    if b<48: return compose(t,b-38)
    if b<56: return verify(t,b-48)
    if b<64: return use_cases(t,b-56)
    if b<76: return connected(t,b-64)
    return signature(t,b-76)


@lru_cache(None)
def trace(lane):
    """A fan of fibre-optic paths around the profile, in local 3D coordinates."""
    return tuple(point(lane,j/75) for j in range(76))

def point(lane,u):
    x=-1440+1440*u
    y=(1-sm(u))*(236*lane+145*sin(6.28*u+.35*lane)) + 13*lane
    return (x,y, -189+143*sin(pi*u+lane*.37))

def mesh_light(m,b):
    for j in range(-4,5):
        c=ICE if j%2 else '#83a6fc'
        wire(m,trace(j),1.55,c,3,.37)
        u=(b*.226+j*.197)%1
        q=m @ T(*point(j,u))
        bar(q,0,0,8,5,white,2)
        glow(q @ T(z=4),134,c,.72)
        glow(q @ T(z=5),47,white,.67)

def connected(t,b):
    optics.start(t,silk=1.27)
    intro=ease(b/2.2)
    out=sm((b-10.52)/1.48)
    send=sm((b-5.4)/1.8)
    hit=exp(-4*abs(b-7.18))
    hub=T(554-554*out,55-55*out,120*(1-intro)+230*out)
    mesh_light(hub,b)
    mesh_light(hub @ T(rz=180),-b)
    shade(T(-510,-45,-25),1950,1760,.96*(1-out))
    for j,r in enumerate([298,341,402]):
        q=hub @ T(0,0,-53,rx=17+6*j,ry=-28+4*b,rz=41*j+13*b)
        arc(q,r,1.2,ICE,a=.28+.37*hit)
        dot=q @ T(r,0,1)
        glow(dot,95,ICE,.65)
        disc(dot,5,white)
    seal(hub @ T(0,0,10,rx=-19+1.58*b,ry=30-2.7*b,rz=13*(1-intro),
                 s=.91+.16*intro+.08*hit+.51*out),.77*(1-intro))
    shine(hub @ T(-158,-127,100),ICE,hit)
    q=T(-356-1280*(1-intro+out),-5)
    label(q,'同じルールを',-465,-337,76,MILK,'black','l')
    label(q,'Claude Codeで使う。',-465,-231,82,MILK,'black','l',track=-2)
    pane=q @ T(24,92,23,ry=-6+6*send)
    chrome(pane,982,349,30)
    for i,col in enumerate((HOT,GOLD,GREEN)):
        disc(pane @ T(-441+i*32,-127,5),8,col)
    label(pane,'Claude Code',0,-131,30,SUB,'m')
    bar(pane,0,-86,967,2,'#46516a')
    msg='全サービス停止の報告を振り分けて'
    n=int(cl((b-1.75)/3.42)*len(msg))
    label(pane,'>',-437,-19,46,ICE,'m')
    if n:
        label(pane,msg[:n],-381,-19,43,white,'medium','l')
    if b<5.7:
        bar(pane,-376+43*n,-18,4,46,ICE,z=9)
    a=ease((b-7.14)/.86)
    label(pane,'緊急',-430,91,56,white,'black','l',a)
    label(pane,'→',-223,97,53,SUB,'medium',alpha=a)
    label(pane,'担当者に即時通知',-115,92,56,HOT,'black','l',a)
    label(q,'MCP 経由の呼び出し例',-464,383,35,SUB,'medium','l')
    pulse=hub @ T(-400*(1-send)-212,0,66)
    shine(pulse,ICE,sin(pi*send))
    return 0,1.35,.4*out

def signature(t,b):
    optics.start(t,silk=1.45)
    lock=ease(b/3.65)
    stage=sm((b-1.32)/2.4)
    q=T(0,-132*stage,225*(1-lock),rx=-18*(1-lock),ry=-68*(1-lock),
        rz=-43*(1-lock),s=1.43-.72*stage)
    for i in range(3):
        m=T(0,-138*stage,-285,ry=16*(1-stage),rx=20*sin(i+b/4))
        arc(m,355+i*179,1.8,ICE,a=.7*(1-sm((b-i*.2)/3.95)))
    seal(q,1.4*(1-lock))
    shine(q @ T(-155+370*cl(b/4.9),-118,79),ICE,exp(-1.8*(b-3.68)**2))
    label(I,'Decision Studio',0,126+113*(1-stage),134,white,'e',alpha=stage,track=-6)
    a=ease((b-3.88)/1.35)
    label(I,'AIの判断を、テストできるルールに。',0,271+33*(1-a),56,ICE,'bold',alpha=a,track=1)
    return 0,2.8*(1-lock),.34*(1-lock)

def render(t):
    # Sub-frame shutter samples only during motion. Never blend across a cut.
    b=(t-.095)/BEAT
    moving=any(start<=b<=end for start,end in [
        (0,8),(8,10),(11.25,13),(14.7,19),(19.15,30),(31.35,33),
        (37.1,39.6),(40.4,43.5),(47,49.5),(55,59.2),(63,66),(74.5,79.5)])
    fast=any(a<b<z for a,z in [(6.6,8),(15,16),(19.32,20.66),(37.1,39.4),
                                (47.05,48),(55,56),(74.5,76)])
    cut=any(abs(b-edge)<.014 for edge in (8,16,24,38,48,56,64,76))
    takes=1 if not moving or cut else (10 if fast else 4)
    return optics.render(t,camera,takes)
