"""机の上の紙を描く、小さな 3D レンダラー (ModernGL)。

1 コマを数十回に分けて描き、毎回、時刻・レンズの位置・光の位置・環境光の向きを少しずつ変えて平均する。
柔らかい影、ボケ、動きのブレ、輪郭のなめらかさが、すべてこの平均から出る。乱数はコマによらず同じなので、ちらつかない。

座標: x 右、y 上、z 手前 (机の面が 0)。zoom 1 のカメラが真上から見ると、机の 1 が 1920x1080 の 1 画素になる。
"""
import json
from functools import lru_cache
from pathlib import Path
import moderngl as gl, numpy as np
from PIL import Image

HERE = Path(__file__).resolve().parent
Image.MAX_IMAGE_PIXELS = None
FOV = np.radians(30); DIST = 540 / np.tan(FOV / 2)
g = gl.create_standalone_context(require=430)
linear = lambda h: np.array([((c / 255) / 12.92 if c / 255 <= .04045 else ((c / 255 + .055) / 1.055) ** 2.4) for c in bytes.fromhex(h.lstrip('#'))], 'f4')

VERT = '''#version 430
layout(location=0) in vec2 corner; layout(location=1) in vec2 dir; layout(location=2) in vec3 prof; layout(location=3) in vec2 nrm;
layout(location=4) in vec4 r0; layout(location=5) in vec4 r1; layout(location=6) in vec4 r2; layout(location=7) in vec4 size; layout(location=8) in vec4 mat;
layout(location=9) in vec4 colF; layout(location=10) in vec4 colB; layout(location=11) in vec4 uvF; layout(location=12) in vec4 misc;
uniform mat4 VP; uniform float dither;
out vec3 P; out vec3 N; out vec2 uv; out vec2 q; flat out vec4 S; flat out vec4 M; flat out vec4 cF; flat out vec4 cB; flat out vec4 X; flat out float side;
void main(){
  float r=size.w, b=mat.x; vec2 half_=size.xy*.5;
  vec3 p=vec3(corner*(half_-r)+dir*(r-b*prof.x), prof.y*(size.z*.5-b*prof.z)); vec3 n=vec3(dir*nrm.x, nrm.y);
  vec4 h=vec4(p,1.); P=vec3(dot(r0,h),dot(r1,h),dot(r2,h)); N=vec3(dot(r0.xyz,n),dot(r1.xyz,n),dot(r2.xyz,n));
  q=p.xy; uv=p.xy/size.xy+.5; uv.y=1.-uv.y; uv=uvF.xy+uv*uvF.zw; S=size; M=mat; cF=colF; cB=colB; X=misc; side=n.z;
  gl_Position=VP*vec4(P,1.);
  if(fract(dither+misc.w)>=misc.x) gl_Position=vec4(2.,2.,2.,1.);   // 透け具合: 何回に 1 回描くかで表す
}'''
CUT = '''
uniform sampler2DArray faces; uniform sampler2D shotA; uniform sampler2D shotB; uniform float mixAB;
in vec3 P; in vec3 N; in vec2 uv; in vec2 q; flat in vec4 S; flat in vec4 M; flat in vec4 cF; flat in vec4 cB; flat in vec4 X; flat in float side;
vec4 face(){ bool f=side>.0; float l=f?cF.a:cB.a; vec2 t=f?uv:vec2(uv.x,1.-uv.y);
  if(l>-.5) return texture(faces,vec3(t,l));
  if(l<-1.5&&f) return mix(texture(shotA,uv),texture(shotB,uv),mixAB);
  return vec4(0.); }
void cut(){ if(X.y>0.){ vec2 d=abs(q)-(S.xy*.5-S.w); float s=length(max(d,0.))+min(max(d.x,d.y),0.)-S.w; if(s<-X.y) discard; }
  if(X.z>.5 && face().a<.5) discard; }
'''
prog = g.program(vertex_shader=VERT, fragment_shader='#version 430\n' + CUT + '''
uniform vec3 eye; uniform vec3 L; uniform vec3 D; uniform mat4 LVP; uniform mat4 DVP; uniform sampler2DShadow keyMap; uniform sampler2DShadow domeMap; uniform vec2 rough2; uniform float keyGain; uniform vec4 pool;
out vec4 frag;
float shadow(sampler2DShadow m, mat4 vp, vec3 p, float bias){ vec4 c=vp*vec4(p,1.); vec3 s=c.xyz*.5+.5; if(any(lessThan(s,vec3(0.)))||any(greaterThan(s,vec3(1.)))) return 1.;
  vec2 e=1./vec2(textureSize(m,0)); float a=0.; for(int i=0;i<4;i++) a+=texture(m,vec3(s.xy+e*(vec2(i&1,i>>1)*1.5-.75),s.z-bias)); return a*.25; }
float box(vec2 p, vec2 c, vec2 h, float s){ vec2 d=abs(p-c)-h; return 1.-smoothstep(-s,s,max(d.x,d.y)); }
vec3 studio(vec3 r){ // 天井の面光源 2 枚と、明るい部屋
  vec3 c=mix(vec3(.42,.46,.5),vec3(.86,.9,.94),smoothstep(-.1,.9,r.z)); if(r.z>.05){ vec2 p=r.xy/r.z; c+=vec3(3.4,3.3,3.15)*box(p,vec2(-.62,.75),vec2(.42,.3),.07)+vec3(1.5,1.65,1.8)*box(p,vec2(1.15,-.1),vec2(.16,.95),.08); } return c; }
void main(){
  cut(); vec3 n=normalize(N+vec3(0.,0.,1e-6)), v=normalize(eye-P); bool f=side>0.; vec4 t=face(); vec3 base=f?cF.rgb:cB.rgb; base=mix(base,(f&&cF.a<-2.5)?t.rgb*base:t.rgb,t.a);
  float unlit=(f?M.z:0.);
  if(X.y<-.5){ // 机: 細かい点の目盛り
    vec2 u=P.xy/48.; vec2 w=fwidth(u); vec2 d=abs(fract(u+.5)-.5); float a=1.-smoothstep(.026,.026+max(w.x,w.y)*1.2,length(d)); a*=clamp(.05/max(w.x,w.y),0.,1.); base=mix(base,base*.72,a*.8);
    float g0=exp(-dot(P.xy-pool.xy,P.xy-pool.xy)/(pool.z*pool.z)); base*=mix(.86,1.05,g0); }
  float ks=shadow(keyMap,LVP,P+n*.8,.00035), ds=shadow(domeMap,DVP,P+n*.8,.0005);
  float key=max(dot(n,L),0.)*ks*keyGain, dome=2.*max(dot(n,D),0.)*ds;
  vec3 light=vec3(1.02,1.,.965)*key*.66+vec3(.965,1.,1.045)*(dome*.40+.045+.05*max(-n.z,0.));
  vec3 c=base*mix(light,vec3(.42)+.58*light,unlit);
  float rg=M.y; vec3 h=normalize(n+rg*vec3(rough2,0.)); vec3 r=reflect(-v,h); float fr=.04+.96*pow(1.-clamp(dot(n,v),0.,1.),5.)*(1.-rg*.7);
  c+=(studio(r)-.55*unlit)*fr*M.w*(.35+.65*ds)*(.55+.45*smoothstep(.0,.5,fr));
  if(!(c.r+c.g+c.b<1e4)) c=vec3(0.); frag=vec4(c,X.z<-.5?0.:1.);   // a: もやをかける所は 1
}''')
depth = g.program(vertex_shader=VERT, fragment_shader='#version 430\n' + CUT + 'void main(){ cut(); }')
ink = g.program(vertex_shader='''#version 430
in vec4 a0; in vec4 a1; in vec4 a2; out vec2 uv; out float al;
void main(){ vec2 c=vec2(gl_VertexID&1,gl_VertexID>>1); vec2 p=(c-.5)*a0.zw; float s=sin(a1.x),k=cos(a1.x); p=mat2(k,s,-s,k)*vec2(p.x+p.y*a1.z,p.y); p+=a0.xy; uv=a2.xy+c*a2.zw; al=a1.y;
 gl_Position=vec4(p.x/960.-1.,1.-p.y/540.,0.,1.); }''', fragment_shader='#version 430\nuniform sampler2D atlas; in vec2 uv; in float al; out vec4 f; void main(){ f=texture(atlas,uv)*al; }')
QUAD = '#version 430\nout vec2 uv; void main(){ uv=vec2((gl_VertexID<<1)&2,gl_VertexID&2); gl_Position=vec4(uv*2.-1.,0.,1.); }'
develop = g.program(vertex_shader=QUAD, fragment_shader='''#version 430
in vec2 uv; out vec4 f; uniform sampler2D img; uniform sampler2D over; uniform float n; uniform float t; uniform float white; uniform vec3 veil;
vec3 srgb(vec3 c){ return mix(12.92*c,1.055*pow(max(c,1e-5),vec3(1./2.4))-.055,step(.0031308,c)); }
void main(){ vec4 raw=texture(img,uv)/n; vec3 c=raw.rgb; vec3 b=(textureLod(img,uv,5.).rgb+textureLod(img,uv+.004,5.5).rgb+textureLod(img,uv-.004,5.5).rgb+textureLod(img,uv,6.5).rgb)/(4.*n); c=mix(c,b,.055);
  vec2 p=uv-.5; c*=1.-.24*dot(p,p); vec3 k=vec3(.86); c=mix(c,k+(1.-k)*(1.-exp(-(c-k)/(1.-k))),step(k,c)); c=srgb(c); c=mix(vec3(.5),c,1.035)-.004;
  vec3 mist=vec3(.850,.904,.957); vec3 vl=veil*clamp(raw.a,0.,1.); c=mix(c,mist,vl.x*smoothstep(.60,.80,uv.y)); c=mix(c,mist,vl.y*(1.-smoothstep(.33,.445,uv.x))); c=mix(c,mist,vl.z*(1.-smoothstep(.165,.215,uv.y)));
  vec4 o=texture(over,uv)/n; c=c*(1.-o.a)+o.rgb; c=mix(c,vec3(.965,.975,.985),white);
  float d=fract(52.9829189*fract(dot(gl_FragCoord.xy+5.588238*mod(floor(t*60.),64.),vec2(.06711056,.00583715)))); f=vec4(c+(d-.5)*(1.6/255.),1.); }''')

# ---------- 角の丸い板 (大きさ、角、厚みは 1 枚ごとに変えられる) ----------
def plate(q, m):
    ring = []
    for cx, cy, a in [(1, 1, 0), (-1, 1, 1), (-1, -1, 2), (1, -1, 3)]:
        for t in np.linspace(a * np.pi / 2, (a + 1) * np.pi / 2, q): ring.append((cx, cy, np.cos(t), np.sin(t)))
    n, v, idx = len(ring), [], []
    s = np.linspace(0, np.pi / 2, m)
    prof = [(1 - np.sin(a), 1, 1 - np.cos(a), np.sin(a), np.cos(a)) for a in s] + [(1 - np.cos(a), -1, 1 - np.sin(a), np.cos(a), -np.sin(a)) for a in s]
    for e, z, o, nr, nz in prof:
        for c in ring: v.append((*c, e, z, o, nr, nz))
    for k in range(len(prof) - 1):
        for j in range(n): a, b = k * n + j, k * n + (j + 1) % n; idx += [a, a + n, b, b, a + n, b + n]
    last = (len(prof) - 1) * n
    for j in range(1, n - 1): idx += [0, j, j + 1, last, last + j + 1, last + j]
    return g.buffer(np.array(v, 'f4').tobytes()), g.buffer(np.array(idx, 'i4').tobytes())
MESH = dict(low=plate(4, 2), high=plate(14, 6))
FMT = '4f 4f 4f 4f 4f 4f 4f 4f 4f/i'
class Batch:
    """同じ画像を使う板の束。行ごとに 36 個の数。"""
    def __init__(s, cap, mesh):
        s.buf = g.buffer(reserve=cap * 144, dynamic=True); s.cap = cap; v, i = MESH[mesh]
        s.vao = {p: g.vertex_array(p, [(v, '2f 2f 3f 2f', 0, 1, 2, 3), (s.buf, FMT, *range(4, 13))], i) for p in (prog, depth)}
    def put(s, a): s.n = len(a); s.buf.orphan(); s.buf.write(a.astype('f4').tobytes())
POOL = {}

def slabs(n=1, *, pos=(0, 0, 0), rot=None, size=(100, 60, 4), radius=6, bevel=1.2, rough=.35, unlit=0, spec=1, front='#ffffff', back='#ffffff', lf=-1, lb=-1, uv=(0, 0, 1, 1), alpha=1, frame=0, cut=0, key=None):
    a = np.zeros((n, 36), 'f4'); R = np.broadcast_to(np.eye(3) if rot is None else rot, (n, 3, 3)); p = np.broadcast_to(np.asarray(pos, 'f4'), (n, 3))
    for k in range(3): a[:, k * 4:k * 4 + 3] = R[:, k]; a[:, k * 4 + 3] = p[:, k]
    a[:, 12:15] = np.asarray(size, 'f4'); a[:, 15] = radius; a[:, 16] = np.minimum(bevel, a[:, 14] * .499); a[:, 17] = rough; a[:, 18] = unlit; a[:, 19] = spec
    a[:, 20:23] = linear(front) if isinstance(front, str) else front; a[:, 23] = lf; a[:, 24:27] = linear(back) if isinstance(back, str) else back; a[:, 27] = lb
    a[:, 28:32] = np.asarray(uv, 'f4'); a[:, 32] = alpha; a[:, 33] = frame; a[:, 34] = cut; a[:, 35] = (np.arange(n) * .618034 + (hash(key) % 97) / 97 if key else np.arange(n) * .618034) % 1
    return a

def euler(rx=0, ry=0, rz=0):
    """度。z → y → x の順に回す。配列でもよい。"""
    a, b, c = (np.radians(np.asarray(v, 'f8')) for v in np.broadcast_arrays(rx, ry, rz)); o, i = np.zeros_like(a), np.ones_like(a); m = lambda *r: np.moveaxis(np.array(r).reshape(3, 3, *a.shape), (0, 1), (-2, -1))
    X = m(i, o, o, o, np.cos(a), -np.sin(a), o, np.sin(a), np.cos(a)); Y = m(np.cos(b), o, np.sin(b), o, i, o, -np.sin(b), o, np.cos(b)); Z = m(np.cos(c), -np.sin(c), o, np.sin(c), np.cos(c), o, o, o, i)
    return X @ Y @ Z

# ---------- 画像 ----------
SRGBA = 0x8C43
def tex2d(im, srgb=True, comp=4):
    im = im.convert('RGBA'); t = g.texture(im.size, 4, im.tobytes(), internal_format=SRGBA if srgb else None); t.build_mipmaps(); t.filter = (gl.LINEAR_MIPMAP_LINEAR, gl.LINEAR); t.anisotropy = 16; t.repeat_x = t.repeat_y = False; return t
class Shots:
    def __init__(s): s.keep = {}
    def __call__(s, name):
        if name not in s.keep:
            if len(s.keep) > 14: s.keep.pop(next(iter(s.keep))).release()
            s.keep[name] = tex2d(Image.open(HERE / (name if '/' in name else 'shots/' + name)).convert('RGBA') if name.endswith('.png') else Image.open(HERE / (f'{name}.png' if '/' in name else f'shots/{name}.png')))
        else: s.keep[name] = s.keep.pop(name)
        return s.keep[name]
shots = Shots()
def _faces():
    layers, base, count = [], {}, {}
    for n in ('front', 'blue', 'yellow'):
        im = Image.open(HERE / f'cards/{n}.png').convert('RGBA'); base[n] = len(layers)
        layers += [im.crop((x, y, x + 1024, y + 608)) for y in range(0, im.height, 608) for x in range(0, im.width, 1024)]; count[n] = len(layers) - base[n]
    a = np.stack([np.asarray(i) for i in layers]).astype('f4') / 255; rgb = np.where(a[..., :3] <= .04045, a[..., :3] / 12.92, ((a[..., :3] + .055) / 1.055) ** 2.4); a[..., :3] = rgb
    t = g.texture_array((1024, 608, len(layers)), 4, a.astype('f2').tobytes(), dtype='f2'); t.build_mipmaps(); t.filter = (gl.LINEAR_MIPMAP_LINEAR, gl.LINEAR); t.anisotropy = 16; t.repeat_x = t.repeat_y = False
    return t, base, count
FACES, LAYER, COUNT = _faces()
TYPE = json.loads((HERE / 'type/atlas.json').read_text('utf8'))
def _atlas():
    a = np.asarray(Image.open(HERE / 'type/atlas.png').convert('RGBA')).astype('f4') / 255; a[..., :3] *= a[..., 3:]
    t = g.texture((a.shape[1], a.shape[0]), 4, (a * 255 + .5).astype('u1').tobytes()); t.build_mipmaps(); t.filter = (gl.LINEAR_MIPMAP_LINEAR, gl.LINEAR); return t
ATLAS = _atlas(); AW, AH = ATLAS.width / 2, ATLAS.height / 2

# ---------- 文字 (画面に固定。x, y は左上から) ----------
class Ink:
    def __init__(s): s.rows = []
    def glyph(s, c, x, y, sx=1, sy=1, rot=0, a=1, skew=0):
        if a > .002: s.rows.append((x, y, c['w'] * sx, c['h'] * sy, rot, min(a, 1), skew, 0, c['u'] / AW, c['v'] / AH, c['w'] / AW, c['h'] / AH))
    def whole(s, id, x, y, scale=1, a=1, rot=0, sx=1, sy=1):
        """x, y は中心。"""
        s.glyph(TYPE[id]['chars'][0], x, y, scale * sx, scale * sy, rot, a)

buf_ink = g.buffer(reserve=48 * 4000, dynamic=True); vao_ink = g.vertex_array(ink, [(buf_ink, '4f 4f 4f/i', 'a0', 'a1', 'a2')])

# ---------- カメラと光 ----------
def look(eye, at, up):
    f = at - eye; f = f / np.linalg.norm(f); s = np.cross(f, up); s /= np.linalg.norm(s); u = np.cross(s, f); m = np.eye(4); m[0, :3], m[1, :3], m[2, :3] = s, u, -f; m[:3, 3] = -m[:3, :3] @ eye; return m
class Cam:
    """at: 見る点。zoom: 寄り。pitch: 手前へ倒す角度 (0 は真上)。yaw: 机の上で回る角度。lens: ボケの強さ。focus: ピントの合う点 (省くと at)。"""
    def __init__(s, at=(0, 0, 0), zoom=1., pitch=0., yaw=0., roll=0., lens=6., focus=None, shift=(0, 0)):
        s.at, s.zoom, s.lens = np.array(at, 'f8'), zoom, lens; R = euler(0, 0, yaw) @ euler(pitch, 0, 0) @ euler(0, 0, roll); s.R = R; s.eye = s.at + R @ np.array([0, 0, DIST / zoom]); s.focus = np.array(focus if focus is not None else at, 'f8'); s.shift = shift
    def matrix(s, lx, ly, jx, jy, W, H):
        f = max(1., float((s.eye - s.focus) @ s.R[:, 2])); a = s.lens / s.zoom; dx, dy = lx * a, ly * a; V = np.eye(4); V[:3, :3] = s.R.T; e = s.eye + s.R @ np.array([dx, dy, 0]); V[:3, 3] = -s.R.T @ e
        near, far = max(8., f * .03), f * 9; t = np.tan(FOV / 2) * near; r = t * 16 / 9; ox = -dx * near / f; oy = -dy * near / f; P = np.zeros((4, 4))
        P[0, 0] = near / r; P[1, 1] = near / t; P[0, 2] = (ox) / r + jx * 2 / W - s.shift[0] / 960; P[1, 2] = (oy) / t + jy * 2 / H + s.shift[1] / 540; P[2, 2] = -(far + near) / (far - near); P[2, 3] = -2 * far * near / (far - near); P[3, 2] = -1
        return P @ V, e
    def project(s, p):
        q = s.R.T @ (np.asarray(p, 'f8') - s.eye); k = DIST / -q[2]; return 960 + q[0] * k + s.shift[0], 540 - q[1] * k + s.shift[1], k
    def onto(s, x, y, z=0.):
        """画面の (x, y) に見える、高さ z の点。"""
        d = s.R @ np.array([(x - 960 - s.shift[0]) / DIST, (540 + s.shift[1] - y) / DIST, -1.]); return s.eye + d * (z - s.eye[2]) / d[2]
    def at_depth(s, x, y, k):
        """画面の (x, y) に、倍率 k で見える点 (カメラの前に浮かべる)。"""
        f = DIST / k; return s.eye + s.R @ np.array([(x - 960 - s.shift[0]) / k, (540 + s.shift[1] - y) / k, -f])
def ortho(d, c, r, res):
    d = d / np.linalg.norm(d); V = look(c + d * 6000, c, np.array([0, 1, 0.]) if abs(d[1]) < .95 else np.array([1., 0, 0])); P = np.diag([1 / r, 1 / r, -2 / 12000, 1.]); return P @ V
class Scene:
    """1 瞬間の中身。slab: (行, 画像 A, 画像 B, 混ぜ具合, 網目の細かさ)。"""
    def __init__(s): s.veil = (0, 0, 0); s.batches, s.ink, s.cam, s.light, s.desk, s.white, s.key, s.sun = [], Ink(), Cam(), None, '#c9d7e6', 0, 1., (-.52, .62, 1.05)
    def lit(s):
        """影を計算する範囲。カメラが見ている所に合わせる。"""
        c = s.cam.onto(960, 560); return c, float(np.clip(1330 / s.cam.zoom, 900, 4300))
    def add(s, rows, a=None, b=None, k=0, mesh='high'):
        if len(rows): s.batches.append((rows, a, b, k, mesh))

class Film:
    def __init__(s, W=1920, H=1080):
        s.W, s.H = W, H; mk = lambda c: g.texture((W, H), c, dtype='f4'); s.acc = mk(4); s.over = g.texture((W, H), 4, dtype='f2')
        s.one = g.texture((W, H), 4, dtype='f2'); s.f1 = g.framebuffer([s.one], g.depth_texture((W, H))); s.facc = g.framebuffer([s.acc]); s.fover = g.framebuffer([s.over]); s.out = g.simple_framebuffer((W, H))
        s.copy = g.program(vertex_shader=QUAD, fragment_shader='#version 430\nin vec2 uv; out vec4 f; uniform sampler2D img; void main(){ f=texelFetch(img,ivec2(gl_FragCoord.xy),0); }'); s.vcopy, s.vdev = g.vertex_array(s.copy, []), g.vertex_array(develop, [])
        s.maps = []
        for r in (4096, 2048):
            t = g.depth_texture((r, r)); t.compare_func = '<='; t.filter = (gl.LINEAR, gl.LINEAR); t.repeat_x = t.repeat_y = False; s.maps.append((r, t, g.framebuffer(depth_attachment=t)))
    def draw(s, sc, p):
        for i, (rows, a, b, k, mesh) in enumerate(sc.batches):
            q = POOL.setdefault(mesh, []); 
            while len(q) <= i: q.append(Batch(1100, mesh))
            if p is depth and s.fresh: q[i].put(rows)
            if a is not None:
                shots(a).use(1); shots(b or a).use(2); p['mixAB'].value = k
            q[i].vao[p].render(instances=q[i].n)
    def frame(s, scene, t, n=32, shutter=.5):
        """scene(秒) → Scene。n: 重ねる回数。shutter: 1 コマのうち開いている割合。"""
        gold = .6180339887; W, H = s.W, s.H
        s.facc.use(); s.facc.clear(0, 0, 0, 0); s.fover.use(); s.fover.clear(0, 0, 0, 0)
        for i in range(n):
            k = (i + .5) / n; perm = lambda m, o=0.: ((i * m + o) * gold) % 1
            sc = scene(t + (k - .5) * shutter / 60, t)
            r, th = np.sqrt((((i * 7) % n) + .5) / n), 2 * np.pi * perm(7); lx, ly = r * np.cos(th), r * np.sin(th)
            r, th = np.sqrt((((i * 11) % n) + .5) / n), 2 * np.pi * perm(11, .3); sun = np.array(sc.sun, 'f8'); sun /= np.linalg.norm(sun); u = np.cross(sun, [0, 0, 1.]); u /= np.linalg.norm(u); v = np.cross(sun, u); key = sun + (u * np.cos(th) + v * np.sin(th)) * r * .16; key /= np.linalg.norm(key)
            z, th = (((i * 13) % n) + .5) / n, 2 * np.pi * perm(13, .7); z = .06 + .94 * z; q = np.sqrt(1 - z * z); dome = np.array([q * np.cos(th), q * np.sin(th), z])
            jx, jy = (i * .7548776662 + .5) % 1 - .5, (i * .5698402909 + .5) % 1 - .5; ra, rb = np.sqrt(-2 * np.log(max(1e-4, (((i * 5) % n) + .5) / n))), 2 * np.pi * perm(5, .1)
            VP, eye = sc.cam.matrix(lx, ly, jx * 1.15, jy * 1.15, W, H); c, rad = sc.lit()
            KVP, DVP = ortho(key, c, rad, 4096), ortho(dome, c, rad * 1.1, 2048)
            m = lambda M: M.T.astype('f4').tobytes()
            FACES.use(0); g.enable(gl.DEPTH_TEST); g.disable(gl.BLEND | gl.CULL_FACE); dith = perm(1); s.fresh = True
            for name, un in (('faces', 0), ('shotA', 1), ('shotB', 2)): prog[name].value = un; depth[name].value = un
            depth['dither'].value = prog['dither'].value = dith
            for (res, tx, fb), M in zip(s.maps, (KVP, DVP)): fb.use(); fb.clear(depth=1.); depth['VP'].write(m(M)); s.draw(sc, depth); s.fresh = False
            s.f1.use(); s.f1.clear(*linear(sc.desk), 1.); prog['VP'].write(m(VP)); prog['LVP'].write(m(KVP)); prog['DVP'].write(m(DVP)); prog['eye'].value = tuple(eye); prog['L'].value = tuple(key); prog['D'].value = tuple(dome); prog['keyGain'].value = sc.key * 1.13
            prog['rough2'].value = (ra * np.cos(rb) * .5, ra * np.sin(rb) * .5); prog['pool'].value = (float(c[0]), float(c[1]), 1500. / sc.cam.zoom, 0.); s.maps[0][1].use(3); s.maps[1][1].use(4); prog['keyMap'].value, prog['domeMap'].value = 3, 4
            far = 60000; desk = slabs(1, pos=(c[0], c[1], -5), size=(far, far, 10), radius=1, bevel=.1, rough=.6, spec=.25, front=sc.desk, frame=-1); s.fresh = True
            q = POOL.setdefault('desk', [Batch(1, 'low')]); q[0].put(desk); q[0].vao[prog].render(instances=1); s.draw(sc, prog)
            g.disable(gl.DEPTH_TEST); g.enable(gl.BLEND); g.blend_func = (gl.ONE, gl.ONE); s.facc.use(); s.one.use(0); s.vcopy.render(vertices=3)
            if sc.ink.rows: # 文字は重ねて平均してから、最後に色を変えずに置く
                s.f1.use(); s.f1.clear(0, 0, 0, 0); g.blend_func = (gl.ONE, gl.ONE_MINUS_SRC_ALPHA); a = np.array(sc.ink.rows, 'f4'); a[:, 0] += jx * .5; a[:, 1] += jy * .5; buf_ink.orphan(); buf_ink.write(a.tobytes()); ATLAS.use(0); vao_ink.render(gl.TRIANGLE_STRIP, vertices=4, instances=len(a)); g.blend_func = (gl.ONE, gl.ONE); s.fover.use(); s.one.use(0); s.vcopy.render(vertices=3)
        g.disable(gl.BLEND); s.acc.build_mipmaps(); s.acc.filter = (gl.LINEAR_MIPMAP_LINEAR, gl.LINEAR); s.out.use(); s.acc.use(0); s.over.use(1); develop['img'].value, develop['over'].value, develop['n'].value, develop['t'].value, develop['white'].value = 0, 1, float(n), t, sc.white; develop['veil'].value = sc.veil; s.vdev.render(vertices=3)
        return s.out.read(components=3, alignment=1)
def image(data, W, H): return Image.frombytes('RGB', (W, H), data).transpose(Image.FLIP_TOP_BOTTOM)
