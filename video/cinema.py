"""Composite the transparent Blender passes with the live UI and 3D type."""
from math import cos, sin, pi
import os
import shutil
import subprocess

import numpy as np
from PIL import Image

import flow
import optics
import refined as r
from film import ICE, MILK, INK, BEAT, arc, bar, label, shine
from studio import ROOT, T, gl, g, scale, texture, slab, glow, shade, ease, white

PLATES = ROOT / 'output' / 'atelier'
SHOTS = {'letter':539, 'logo':870, 'routes':480, 'tools':400}


def prepare(frame=None, *, shots=SHOTS):
    """Render missing or edited passes only. Never overwrite the source scenes."""
    local = ROOT/'output'/'blender-tools'/'blender-4.5.18-windows-x64'/'blender.exe'
    blender = os.getenv('BLENDER_EXE') or (str(local) if local.is_file() else shutil.which('blender'))
    for shot,count in shots.items():
        source = ROOT/'blender'/(shot+'.blend')
        dest = PLATES/shot
        stamp = source.stat().st_mtime
        if frame and shot != frame[0]:
            continue
        indices = [frame[1]] if frame else range(count)
        missing = []
        for i in indices:
            path = dest/f'{shot}-{i:04d}.png'
            if not path.is_file() or path.stat().st_mtime < stamp or not path.stat().st_size:
                missing.append(i)
        if not missing:
            continue
        if not blender:
            raise FileNotFoundError('Set BLENDER_EXE to the Blender 4.5 executable.')
        dest.mkdir(parents=True,exist_ok=True)
        log=PLATES/(shot+'.log')
        print(f'Blender: {shot}, {len(missing)} frames. Log: {log}',flush=True)
        cmd=[blender,'-b','--factory-startup','-noaudio','--python-exit-code','1',
             '-P',str(ROOT/'atelier.py'),'--',shot,'--from-project','--frames',*map(str,missing)]
        with log.open('w',encoding='utf-8') as file:
            subprocess.run(cmd,cwd=ROOT,stdout=file,stderr=subprocess.STDOUT,check=True)

# Broad caustics, a fine refracting edge and faint out-of-focus dust.
# Keep high frequencies and moving speculars outside the central reading area.
SKY = """
uniform float hit, daylight, intensity, quiet, driftOffset, retain;
float bell(float x){return exp(-x*x);}
float hash(vec2 p){
 vec3 v=fract(p.xyx*vec3(.1031,.1030,.0973));
 v+=dot(v,v.yzx+33.33);
 return fract((v.x+v.y)*v.z);
}
void main(){
 vec2 p=(uv-.5)*vec2(1.778,1.);
 float x=p.x, y=p.y;
 float now=t+driftOffset;
 float clock=now*.31;
 vec3 c=vec3(.006,.015,.042);
 c+=vec3(.017,.058,.144)*bell(1.8*length(p-vec2(.49,-.06)));
 c+=vec3(.032,.086,.184)*bell(2.3*length(p+vec2(.63,.54)));
 vec3 frost=vec3(.89,.94,.992)-dot(p,p)*vec3(.18,.11,.04);
 vec3 caustic=vec3(0);
 for(int i=0;i<4;i++){
   float j=float(i), signY=i<2?1.:-1.;
   float k=mod(j,2.);
   float a=signY*x+.092*sin(clock+j);
   float h=signY*y+.32*a-.59+.19*sin(2.8*a+clock*.65+j*.85)+.076*cos(5.*a-clock*.8);
   float d=h+.084*k;
   float g=1.-smoothstep(-.16,.05,d);
   float by=pow(.5+.5*sin(a*4.+clock*1.7+j),2.);
   vec3 col=mix(vec3(.054,.229,.82),vec3(.39,.85,1.),by);
   float fine=pow(.5+.5*cos(1560.*d+21.*sin(d*8.)),5.);
   float s=.69*bell(560.*d)+.21*bell(93.*d)+.23*bell(32.*d)+.3*bell(8.*d);
   s+=smoothstep(.0,.014,d)*(.19+.14*fine)*bell(15.*d);
   caustic+=col*s*(.28+.45*by+.14*hit)*(1.-.45*k);
   caustic+=vec3(.016,.045,.14)*bell(4.4*(h+.081))*g;
 }
 float mask=smoothstep(.15,.83,length(p));
 float margins=smoothstep(.46,.89,abs(x))+.36*smoothstep(.38,.53,abs(y));
 c+=caustic*mask*intensity*(.22+.64*margins)*(1.-.32*quiet);
 for(int i=0;i<2;i++){
   float j=float(i);
   vec2 q=p*(11.+17.*j)+vec2(.13*now,-.17*now)*(1.+j);
   vec2 cell=floor(q);
   float n=hash(cell), m=hash(cell.yx+21.);
   float r=length(fract(q)-.21-.58*vec2(n,m));
   float spark=bell(r*(19.+34.*j))+.3*bell(r*10.);
   c+=vec3(.26,.43,.64)*mask*spark*pow(m,5.+2.*quiet)*(.39+.29*sin(m*68.+now*.83))*(1.-.57*quiet);
 }
 frost+=caustic*.15+vec3(.026,.018,.0)*sin(x*4.-2.*y+clock);
 frag=vec4(mix(c,frost,daylight),1.-retain);
}
"""


class Compositor:
    plates = PLATES

    def __init__(self, preview=False):
        self.background=optics.screen(SKY)
        self.preview=preview
        self.frame=0
        self.textures={}

    def render(self,t):
        self.frame=round(t*60)
        original=r.sky,r.sky_pass
        try:
            r.sky,r.sky_pass=self.background
            return flow.render(t,self)
        finally:
            r.sky,r.sky_pass=original

    def plate(self,name,n):
        # One reusable GPU texture per pass, shared by all shutter samples.
        key=(name,n//160 if name=='routes' else n//200 if name=='tools' else 0)
        prev,tex=self.textures.get(key,(None,None))
        if prev != n:
            if self.preview:
                prepare((name,n))
            path=self.plates/name/f'{name}-{n:04d}.png'
            if not path.is_file():
                raise FileNotFoundError(f'{path} is missing. Run the Blender pass for {name}.')
            with Image.open(path) as im:
                if tex is None:
                    tex=texture(im)
                else:
                    tex.write(im.convert('RGBA').tobytes())
                    tex.build_mipmaps()
            self.textures[key]=(n,tex)
        return tex

    def put(self,name,n,m,width,alpha=1):
        # Cycles supplies the perspective, rotation and lighting. Only the
        # camera translation and size are shared with the surrounding scene.
        q=T(*m[:3,3],s=np.linalg.norm(m[:3,0]))
        slab(q,width,width,0,0,0,white,3,self.plate(name,n),alpha)

    def mark(self,m,n,light):
        q=T(*m[:3,3],s=np.linalg.norm(m[:3,0]))
        glow(q @ T(z=-125),1020,'#386cff',.33+.16*light)
        glow(q @ T(82,-45,-36),610,'#71caff',.18)
        self.put('logo',n,m,754)
        shine(q @ T(-135,-158,20),ICE,.83*light)

    def title(self,m,split,light):
        self.mark(m,max(0,min(159,self.frame-538)),light)

    def ending(self,t,b):
        n=max(160,min(869,160+self.frame-2397))
        def emblem(m,split,light):
            self.mark(m,n,light)
        return r.agent(t,b,emblem,self.urgent)

    def urgent(self,m,color):
        start=next(n for n in (2560,1994,900,630,0) if self.frame>=n)
        self.put('routes',320+min(159,26+self.frame-start),m,326)

    def tool(self,m,i):
        n=max(0,min(199,self.frame-2198))
        self.put('tools',200*i+n,m,455)

    def route(self,m,lane,beat):
        frame=round((beat-7.44-.13*lane)*BEAT*60/1.4)
        self.put('routes',160*lane+max(0,min(frame,159)),m,326)

    def counter_pose(self,b):
        k=r.tween(b,.12,1.27)*(1-r.tween(b,6.72,7.66))
        return T(-792,48*(1-k)-97*r.tween(b,6.84,8.58)),k

    def counter(self,b):
        q,k=self.counter_pose(b)
        if k<=0:
            return
        count=1+int(99*r.tween(self.frame/60,.28,2.94))
        label(q,'今日の問い合わせ',0,-195,60,MILK,'bold','l',k,track=1)
        label(q,str(count),-17,11,324,MILK,'e','l',k,track=-14)
        label(q,'件',167*len(str(count))+22,100,78,ICE,'black','l',k)

    @staticmethod
    def mail_streams(b,day,pull,envelope=r.mail):
        if day<1:
            # Three receding streams orbit the full-size mail piece.
            for i in range(3):
                tilt=(-36,25,12)[i]
                orbit=T(415,0,-460-550*i-1100*day+1410*pull,
                        rx=tilt,ry=-16+13*i,rz=-14+28*i,s=1+4*day**2)
                radius=655+310*i
                arc(orbit,radius,1.3,ICE,a=.39*(1-day))
                arc(orbit,radius+26,.7,ICE,a=.2*(1-day))
                for j in range(33):
                    a=j*2*pi/33+b*(.118+i*.024)+1.17*i
                    radius_j=radius+77*sin(j*2.75+1.04*i)
                    m=orbit @ T(radius_j*cos(a),radius_j*sin(a),52*cos(15*a),
                                rx=-tilt+25*sin(a*4),ry=35*cos(a*5),
                                rz=18*sin(3*a)+a*57.296+88,s=.43+i*.122+.084*sin(j*29))
                    if j%7==1:
                        glow(m @ T(z=-34),406,'#64adff',.48)
                    envelope(m,('#7bb2ff','#5372aa','#4977c4','#b2cfff','#3c61ab')[j%5])
                for k in range(3):
                    a=b*.39+2.0944*k+i
                    spot=orbit @ T(radius*cos(a),radius*sin(a),3)
                    glow(spot,144,ICE,.82)
                    glow(spot,42,white,.91)
            g.disable(gl.DEPTH_TEST)
            shade(T(-704,0),2360,2200,.78*(1-day))
            g.enable(gl.DEPTH_TEST)

    def intro(self,t,b):
        day=r.tween(b,6.84,8.58)
        pull=1-ease((b+.15)/4.14)
        exit=r.tween(b,14.96,16.1)
        r.stage(t,day,1.31)
        self.mail_streams(b,day,pull)
        # Keep the priority message in front of the far-field rings.
        g.depth_func='1'
        m=T(428+118*pull-1180*exit,-8+17*sin(.69*b)-135*exit,
            50+990*pull+1360*exit,s=1+.08*day+.024*cos(.73*b))
        glow(m @ T(z=-62),1410,'#76adff',.29*(1-day))
        if day:
            shade(m @ T(18,313,-36) @ scale(1,.43),975,533,.17*day)
        self.put('letter',max(0,min(538,self.frame)),m,1140)
        if b<8:
            q,k=self.counter_pose(b)
            line=r.tween(b,.2,5.16)
            bar(q,276,206,552,2,'#354a71',a=k)
            bar(q,276*line,206,552*line,3,'#85cbff',a=k)
            glow(q @ T(552*line,206,7),102,ICE,.62*k)
        else:
            r.caption('どれから',-788-1120*exit,-111,116,b-8.04,INK)
            r.caption('対応する？',-795-1120*exit,52,145,b-8.38,r.BLUE)
        g.depth_func='<='
        return 50+990*pull+1360*exit, 23*(1-day), .29*(pull+exit)
