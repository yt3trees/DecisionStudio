"""ModernGL scene geometry, materials, background and audio response."""
import json, math, os
from pathlib import Path
ROOT = Path(__file__).resolve().parent
ASSETS = ROOT / 'assets'
ORIGINAL = False
import moderngl as gl, numpy as np
from math import sin, cos, pi, sqrt, exp
from functools import lru_cache as cache
from PIL import Image, ImageFont, ImageDraw, ImageColor
g = gl.create_standalone_context(require=330)

def framebuf(samples=0):
    return g.framebuffer(g.renderbuffer((W, H), 4, samples=samples) if samples else g.texture((W, H), 4), g.depth_renderbuffer((W, H), samples=samples))

def set_resolution(width, height):
    """Allocate at the export size before importing the film's optical passes."""
    global W, H, target, resolved, final
    W, H = width, height
    target = framebuf(4)
    resolved = framebuf()
    final = g.simple_framebuffer((W, H))

set_resolution(1920, 1080)
quad = '''#version 330
out vec2 uv;
void main(){
 vec2 p=vec2((gl_VertexID<<1)&2,gl_VertexID&2);
 uv=p;gl_Position=vec4(p*2.-1.,0.,1.);
}'''
bg = g.program(vertex_shader=quad, fragment_shader='''#version 330
in vec2 uv;
out vec4 frag;
uniform float t;
uniform float originalLight;
uniform float hit;
uniform float spread;
void main(){
 vec2 p=(uv-.5)*vec2(1.778,1.);
 float radius=length(p*vec2(.87,1.));
 float halo=exp(-9.2*pow(abs(radius-.46-.23*spread),2.));
 float energy=hit*(.12+.88*halo);
 float n=0.;
 vec2 q=mat2(.966,-.259,.259,.966)*p*(1.-.00135*energy);
 float w=.10*sin(q.x*5.+t*.45)+.08*sin(2.*q.x-t*.69);
 for(int i=0;i<2;i++){
  float k=float(i);
  float y=(q.y-w*(.75+k))*(1.-2.*k)+.38;
  float d=y+.09*cos(t*.42+q.x*3.+3.5*k);
  float v=140.*d/(1.+.34*sin(3.*q.x+t*.24))+.25*t;
  float dd=abs(fract(v)-.5);
  n+=.055*exp(-d*d*22.)*(.42+.58*cos(4.*q.x+t*.5+k))*(.32+.68*(1.-smoothstep(.0,.18,dd)));
 }
 float b=.067+.120*exp(-3.5*dot(p-vec2(-.32,.4),p-vec2(-.32,.4)))+.045*exp(-7.*dot(p-vec2(.5,-.4),p-vec2(.5,-.4)))-.037*length(p)+1.4*n;
 float wash=energy*(.016+.08*b+.085*abs(n));
 frag=vec4(vec3(b*originalLight+wash),1.);
}''')
post = g.program(vertex_shader=quad, fragment_shader='''#version 330
in vec2 uv;
out vec4 frag;
uniform sampler2D img;
uniform float fade;
uniform float t;
void main(){
 vec3 c=texture(img,uv).rgb;
 float v=fract(52.982*fract(dot(gl_FragCoord.xy+floor(t*12.),vec2(.06711056,.00583715))));
 frag=vec4((c+(v-.5)*.009)*fade,1.);
}''')
bgvao = g.vertex_array(bg, [])
postvao = g.vertex_array(post, [])
p = g.program(vertex_shader='''#version 330
in vec3 vert; in vec3 norm; in vec2 tex;
uniform mat4 M;
out vec2 uv;out vec3 pos;out vec3 N;
void main(){
 vec4 v=M*vec4(vert,1);
 pos=v.xyz;N=mat3(M)*norm;uv=tex;
 float w=1.-v.z/2400.;
 gl_Position=vec4(v.x/960.,v.y/540.,-v.z/3400.,w);
}''', fragment_shader='''#version 330
in vec2 uv; in vec3 pos; in vec3 N;
uniform vec3 col;uniform int mode; uniform int mapped;
uniform float alpha;uniform sampler2D art;uniform float t;
uniform vec3 guideLight;
uniform vec2 guidePosition;
out vec4 frag;
float strip(float x,float k){return exp(-k*x*x);}
void main(){
 vec3 n=normalize(N),v=normalize(vec3(0,0,2400.)-pos),r=reflect(-v,n);
 float fr=pow(1.-abs(dot(n,v)),3.);
 float l=clamp(.6-dot(n,normalize(vec3(.35,.65,-.35)))*.48,0.,1.);
 float s=r.x*.78+r.y*.62+.04*sin(t*1.35);
 float b=strip(s-.37,47.)+.44*strip(s+.48,140.)+.95*strip(r.y+.73,72.)+.64*strip(r.x+.82,190.);
 float rim=strip(s-.55,2300.)+.8*strip(s+.27,740.);
 vec3 c=col;
 float a=alpha;
 if(mode==0)c=col*(.49+.60*l)+vec3(.064*b+.007*rim+.25*fr);
 if(mode==1)c=col*(.35+.18*l+.46*b+.31*rim)+vec3(.26*fr);
 if(mode==2)c=col*(.92+.11*l)+vec3(.16*b+.12*fr);
 if(mode==4){
  float f=length(uv-.5)*2.; a*=exp(-4.*f*f)*(1.-smoothstep(.76,1.,f));
 }
 if(mode==5){
  vec2 q=max(abs(uv-.5)-vec2(.235,.21),vec2(0.));
  a*=exp(-71.*dot(q,q))*(1.-smoothstep(.41,.5,max(abs(uv.x-.5),abs(uv.y-.5))));
 }
 // Product lighting for the film cut. Two softboxes, a moving edge light,
 // and an anodised metal backing catch the bevels as the camera moves.
 if(mode>=6 && mode<=12){
  float u=r.x*.79-r.y*.61+.16*sin(t*1.6);
  float panel=strip(u+.28,24.)+.67*strip(u-.68,68.);
  float edge=strip(u+.46,1700.)+.7*strip(u-.59,480.)+strip(r.y+.27,1800.);
  vec3 cool=vec3(.57,.76,1.);
  vec3 lights=cool*panel+vec3(1.,.93,.84)*edge;
  float grain=fract(sin(dot(floor(uv*vec2(470.,1700.)),vec2(4.21,7.83)))*384.32);
  c=col*(.18+.69*l)+(.32*lights+.19*b+.22*fr)*col+.53*fr*cool+.013*grain;
  if(mode==6)c=col*(.11+.63*lights+.32*b+.48*fr+.025*grain);
  if(mode==7){
   vec2 h=vec2(abs(uv.x-.5),uv.y);
   float fold=h.y-.615+.99*sqrt(h.x*h.x+.0007);
   float seam=min(abs(fold),max(abs(h.y-.43-h.x),-fold));
   float aa=max(fwidth(fold)*.55,.0006);
   float border=length(max(abs(uv-.5)-vec2(.427,.394),0.)*vec2(1.45,1.));
   c=col*(.23+.43*l+.33*panel+.13*edge+.13*b+.23*fr)+.28*fr*cool;
   c*=1.04-.16*smoothstep(-.01,.02,fold);
   c*=1.-.65*exp(-abs(fold)*23.)*step(0.,fold);
   c+=col*.55*strip(fold+.015,20500.);
   c=mix(c,vec3(.016,.021,.03),1.-smoothstep(.007-aa,.007+aa,seam));
   c+=col*.37*strip(border-.085,11000.);
  }
  if(mode==8)c=col*(.54+.34*l)+lights*.085+.028*b+.26*fr*cool+.012*grain;
  // Modes 9-11 share the same fold. For the close-up the lid is a separate
  // hinged surface and the note can pass between the back and the pocket.
  if(mode>=9 && mode<=11){
   vec2 h=vec2(abs(uv.x-.5),uv.y);
   float d=h.y-.63+1.04*sqrt(h.x*h.x+.0017);
   float crease=h.y-.40-sqrt(h.x*h.x+.0018)*1.11;
   float aa=max(fwidth(d),.001);
   float face=1.-smoothstep(-aa,aa,d);
   if(mode==10){if(d<-.094)discard; face=0.;}
   if(mode==11){if(d>0.)discard; face=1.;}
   float shine=strip(u+.33-.22*face,13.)+.54*strip(u-.44,34.);
   float rim=length(max(abs(uv-.5)-vec2(.412,.372),0.)*vec2(1.455,1.));
   float base=.60+.21*face+.22*(1.-h.y)+.13*smoothstep(-aa,aa,crease)*(1.-face);
   c=col*(base+.15*shine+.055*edge+.28*fr+.015*grain);
   c+=cool*(.047*shine+.04*panel+.23*fr)+vec3(.05)*edge*face;
   c*=1.-.4*exp(-abs(crease)*95.)*(1.-face);
   c+=.26*col*strip(crease-.011,14000.)*(1.-face);
   if(mode==9)c*=1.-.65*exp(-abs(d)*23.)*(1.-face);
   if(mode==10)c*=1.-.38*exp(-abs(d+.094)*55.);
   float seam=mode==10?d+.094:d;
   c+=mix(col,vec3(1.),.68)*(.54*strip(seam+.009,20500.)+.34*strip(rim-.119,22000.));
   c+=cool*.17*strip(u+.51,92.)*face;
  }
  if(mode==12){
   // Polished blue glass with a bevel and a dark recessed centre.
   vec2 d=abs(uv-.5)-.266;
   float rim=length(max(d,0.));
   c=col*(.56+.62*l)+cool*(.12*panel+.16*b+.06*edge+.005*grain);
   c+=cool*(.43*fr+strip(rim-.234,6400.)*(.10+.28*b)+.13*strip(rim-.214,100000.));
   c+=vec3(.09,.24,.59)*strip(uv.x+uv.y-1.76,9.);
  }
 }
 if(mapped==1){
  vec4 m=texture(art,uv);
  if(mode==3 || mode==13){c=mode==13 ? m.rgb*col : m.rgb;a*=m.a;}
  else c=mix(c,m.rgb,m.a);
 }
 // The travelling light is in the same camera space as the raised graph
 // cards. Catch the bevel and the ink, with a softer bounce on the face.
 if(guideLight.b>0. && mode!=4 && mode!=5){
  vec2 d=(pos.xy-guidePosition)/vec2(295.,218.);
  float reach=exp(-dot(d,d));
  float glint=strip(d.x+.26*d.y,38.);
  float bounce=mode==8 ? .15 : .24+.47*fr;
  c+=(1.-c)*guideLight*reach*(bounce+.37*glint);
 }
 if(a<.003)discard;
 frag=vec4(c,a);
}''')
g.blend_func = (gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA)
I = np.eye(4)

def T(x=0, y=0, z=0, rx=0, ry=0, rz=0, s=1):
    (a, b, c) = np.radians((rx, ry, rz))
    (u, v, w) = (cos(a), cos(b), cos(c))
    (i, j, k) = (sin(a), sin(b), sin(c))
    mat = np.array([[v * w, j * i * w - u * k, j * u * w + i * k, x], [v * k, j * i * k + u * w, j * u * k - i * w, y], [-j, v * i, v * u, z], [0, 0, 0, 1.0]])
    mat[:3, :3] *= s
    return mat

def scale(x, y, z=1):
    return np.diag([x, y, z, 1])

def mesh(v, idx):
    buf = g.buffer(np.asarray(v, 'f4').tobytes())
    ib = g.buffer(np.asarray(idx, 'i4').tobytes())
    return g.vertex_array(p, [(buf, '3f 3f 2f', 'vert', 'norm', 'tex')], ib)

def join(idx, start, n, loop=True):
    for j in range(n if loop else n - 1):
        a = start + j
        b = start + (j + 1) % n
        idx.extend((a, b, a + n, b, b + n, a + n))

@cache(None)
def plate(w, h, r, d, b):
    pts = []
    idx = []
    q = 16
    for (x, y, a) in [(1, 1, 0), (-1, 1, 1), (-1, -1, 2), (1, -1, 3)]:
        for ang in np.linspace(a * pi / 2, (a + 1) * pi / 2, q):
            pts.append(((w * 0.5 - r) * x, (h * 0.5 - r) * y, cos(ang), sin(ang)))
    n = len(pts)
    v = []
    rings = [(0, 0, 1, 0)] if d == 0 else [(b * (1 - sin(a)), -b * (1 - cos(a)), cos(a), sin(a)) for a in np.linspace(0, pi / 2, 7)] + [(b * (1 - cos(a)), b * (1 - sin(a)) - d, -sin(a), cos(a)) for a in np.linspace(0, pi / 2, 7)]
    for (m, (e, z, nz, nr)) in enumerate(rings):
        for (x, y, nx, ny) in pts:
            X = x + (r - e) * nx
            Y = y + (r - e) * ny
            v.append((X, Y, z, nr * nx, nr * ny, nz, X / w + 0.5, Y / h + 0.5))
        if m:
            join(idx, (m - 1) * n, n)
    for i in range(1, n - 1):
        idx.extend((0, i, i + 1))
    return mesh(v, idx)

@cache(None)
def ring(radius, tube, start=0, end=360, steps=144):
    v = []
    idx = []
    n = 18
    for (i, t) in enumerate(np.linspace(start * pi / 180, end * pi / 180, steps + 1)):
        for phi in np.arange(n) * 2 * pi / n:
            (x, y) = (sin(t), -cos(t))
            r = radius + tube * cos(phi)
            v.append((r * x, r * y, tube * sin(phi), x * cos(phi), y * cos(phi), sin(phi), 0, 0))
        if i:
            join(idx, (i - 1) * n, n)
    return mesh(v, idx)

@cache(None)
def cord(path, r):
    v = []
    idx = []
    n = 12
    for (i, (x, y, z)) in enumerate(path):
        a = np.subtract(path[min(i + 1, len(path) - 1)], path[max(0, i - 1)])
        b = np.cross(a, [0.0, 0.0, 1.0])
        b /= np.linalg.norm(b)
        c = np.cross(b, a)
        c /= np.linalg.norm(c)
        for t in np.arange(n) * 2 * pi / n:
            N = cos(t) * b + sin(t) * c
            v.append((*[x, y, z] + N * r, *N, 0, 0))
        if i:
            join(idx, (i - 1) * n, n)
    return mesh(v, idx)

@cache(None)
def rgb(col):
    return tuple((x / 255 for x in ImageColor.getrgb(col)))

def draw(obj, mat, col='#ffffff', mode=0, tex=None, a=1):
    if a <= 0:
        return
    p['M'].write(mat.T.astype('f4').tobytes())
    p['col'].value = rgb(col)
    p['mode'].value = mode
    p['alpha'].value = min(1.0, a)
    p['mapped'].value = int(tex is not None)
    if tex is not None:
        tex.use()
    if mode in [4, 5]:
        target.depth_mask = False
    obj.render()
    if mode in [4, 5]:
        target.depth_mask = True

def slab(m, w, h, r=25, d=24, b=5, c='#242424', mode=0, tex=None, a=1):
    draw(plate(w, h, r, d, b), m, c, mode, tex, a)

def shade(m, w, h, a=0.75):
    draw(plate(1, 1, 0, 0, 0), m @ scale(w, h), '#020202', 5, a=a)

def glow(m, w, c, a=0.35):
    draw(plate(1, 1, 0, 0, 0), m @ scale(w, w), c, 4, a=a)

def texture(img):
    img = img.convert('RGBA')
    z = g.texture(img.size, 4, img.tobytes())
    z.build_mipmaps()
    z.anisotropy = 8
    z.repeat_x = False
    z.repeat_y = False
    return z

@cache(None)
def shot(name, crop=None):
    im = Image.open(ASSETS / (name + '.png'))
    if crop:
        im = im.crop(tuple((int(x * 2) for x in crop)))
    return texture(im)

@cache(None)
def font(f, size):
    if f in ('black', 'bold', 'medium', 'light'):
        path = Path(os.environ.get('WINDIR', 'C:/Windows')) / 'Fonts'
        return ImageFont.truetype(str(path / f'NotoSansJP-{f.title()}.otf'), size)
    return ImageFont.truetype(str(Path(os.environ.get('WINDIR', 'C:/Windows')) / 'Fonts' / dict(j='YuGothB.ttc', r='YuGothM.ttc', e='segoeuib.ttf', m='consolab.ttf', l='segoeui.ttf', n='bahnschrift.ttf')[f]), size)

@cache(None)
def letters(s, size, f, c, space):
    F = font(f, 2 * size)
    w = math.ceil(F.getlength(s) + max(0, len(s) - 1) * space * 2)
    # Keep the ink colour in transparent texels. Filtering straight alpha
    # against transparent black would darken the edge a second time.
    im = Image.new('RGBA', (w + 16, 4 * size), (*ImageColor.getrgb(c), 0))
    d = ImageDraw.Draw(im)
    if space:
        x = 8
        for ch in s:
            d.text((x, size * 2), ch, font=F, fill=c, anchor='lm')
            x += F.getlength(ch) + 2 * space
    else:
        d.text((8, size * 2), s, font=F, fill=c, anchor='lm')
    return texture(im)
white = '#f3f3f3'
gray = '#bdbdbd'
amber = '#fbbf24'
mint = '#34d399'
red = '#f87171'
purple = '#a78bfa'
silver = '#e5e5e5'

def text(m, s, x, y, size=40, c=white, f='j', align='c', a=1, z=0, space=0):
    if a <= 0:
        return
    tr = letters(s, size, f, c, space)
    (w, h) = (tr.width / 2, tr.height / 2)
    x += dict(c=0, l=w / 2 - 4, r=-w / 2 + 4)[align]
    draw(plate(1, 1, 0, 0, 0), m @ T(x, y, z) @ scale(w, h), white, 3, tr, a)

def cl(x):
    return max(0, min(1, x))

def sm(x):
    x = cl(x)
    return x * x * (3 - 2 * x)

def ease(x):
    return 1 - (1 - cl(x)) ** 4

def mix(a, b, k):
    return a + (b - a) * k

def pulse(x):
    return exp(-6 * (x % 1))
with (ASSETS / 'kick-track.json').open() as hit_file:
    hits = json.load(hit_file)

def response(t):
    strength = reach = 0.0
    for (start, v) in hits:
        dt = t - start
        if not -0.012 < dt < 0.465:
            continue
        rise = sm((dt + 0.012) / 0.078)
        release = 1.0 - sm((dt - 0.066) / 0.385)
        env = rise * release ** 1.6 * (0.38 + 0.65 * v)
        if start > 44:
            env *= 0.78
        if env > strength:
            (strength, reach) = (env, sm((dt + 0.01) / 0.35))
    return (strength, reach)

def begin(t):
    global beat
    beat = (t - 0.095) / 0.5535
    target.use()
    target.clear(0, 0, 0, 1)
    g.disable(gl.DEPTH_TEST | gl.BLEND)
    bg['t'].value = t
    bg['originalLight'].value = 1 + 0.045 * pulse(beat) if ORIGINAL else 1
    (bg['hit'].value, bg['spread'].value) = (0, 0) if ORIGINAL else response(t)
    bgvao.render(vertices=3)
    g.enable(gl.DEPTH_TEST | gl.BLEND)
    p['t'].value = t
    g.depth_func = '<='

def finish(t, fade):
    g.disable(gl.DEPTH_TEST | gl.BLEND)
    g.copy_framebuffer(resolved, target)
    final.use()
    resolved.color_attachments[0].use()
    post['fade'].value = fade
    post['t'].value = t
    postvao.render(vertices=3)
    return final.read(components=3, alignment=1)
