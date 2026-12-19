"""GPU lighting, depth-aware focus, lens scatter and temporal sampling."""
from studio import g, gl, target, final, W, H, quad, p, response, cl, sm

def screen(fragment):
    program = g.program(vertex_shader=quad, fragment_shader=
        '#version 330\nin vec2 uv;out vec4 frag;uniform float t;\n' + fragment)
    return program, g.vertex_array(program, [])

sky, sky_pass = screen("""
uniform float hit;
uniform float warmth;
uniform float silk;
uniform float paper;
float gauss(float v){return exp(-v*v);}
void main(){
 vec2 p=(uv-.5)*vec2(1.778,1.);
 vec3 cold=vec3(.34,.59,1.);
 vec3 accent=mix(cold,vec3(1.,.45,.17),warmth);
 vec3 c=vec3(.014,.021,.038)+vec3(.18,.215,.285)*exp(-4.*dot(p-vec2(.42,-.58),p-vec2(.42,-.58)));
 c+=accent*(.29+.07*hit)*exp(-5.*dot(p-vec2(-.56,.59),p-vec2(-.56,.59)));
 float y=p.y+.24*sin(p.x*2.38+.54*t)+.36*p.x;
 float f=1.3+.43*cos(3.5*p.x-.41*t);
 float z=(y+.16*cos(p.x*3.1-.28*t))*f;
 float v=fract(z*115.);
 float strands=gauss((v-.5)*7.)*gauss(z*4.);
 c+=accent*silk*(.135*gauss(z*4.)+.084*strands+.115*gauss(z*36.))*(.58+.42*sin(6.*p.x-t));
 c+=vec3(.25,.35,.54)*gauss((y-.4)*6.)*.12;
 c=mix(c,vec3(.854,.888,.952)-vec3(.16,.113,.03)*dot(p,p)*.75+vec3(.03)*sin(5.*p.x+t),paper);
 frag=vec4(c,1.);
}""")

lens, lens_pass = screen("""
uniform sampler2D source;
uniform sampler2D depth;
uniform float focus;
uniform float aperture;
uniform float streak;
uniform float weight;
void main(){
 float z=texture(depth,uv).r;
 float dist=abs(z-focus);
 float lod=clamp(log2(1.+dist*aperture)-.46,0.,5.);
 vec2 off=uv-.5;
 vec2 u=uv-off*streak*dot(off,off)*.036;
 vec3 c=textureLod(source,u,lod).rgb;
 vec3 bloom=vec3(0.);
 for(int i=0;i<6;i++){
   float a=6.283185*float(i)/6.;
   vec2 delta=vec2(cos(a)*.5625,sin(a))*.022;
   vec3 bright=textureLod(source,u+delta,4.2).rgb;
   bloom+=bright*bright*bright;
 }
 c+=(.028*bloom+.024*textureLod(source,u,6.).rgb)*(1.-smoothstep(vec3(.42),vec3(.98),c));
 c+=.1*streak*(textureLod(source,u+off*.012,1.).rgb+textureLod(source,u-off*.02,1.).rgb);
 frag=vec4(c*weight,1.);
}""")

finish, finish_pass = screen("""
uniform sampler2D source;
uniform float fade;
uniform float flash;
uniform float grade;
void main(){
 vec3 c=texture(source,uv).rgb;
 vec2 p=uv-.5;
 float n=fract(52.982*fract(dot(gl_FragCoord.xy+floor(t*24.),vec2(.06711056,.00583715))))-.5;
 c*=1.-.28*dot(p,p);
 c+=flash*vec3(.68,.84,1.)*exp(-3.*dot(p,p));
 float l=dot(c,vec3(.2126,.7152,.0722));
 vec3 curve=c+.13*c*(1.-c)*(2.*c-1.);
 curve+=vec3(.001,.004,.011)*(1.-smoothstep(.015,.34,l));
 curve-=.018*smoothstep(vec3(.86),vec3(1.03),c);
 c=mix(c,curve,grade);
 frag=vec4((c+.013*n)*fade,1.);
}""")

image = g.texture((W,H),4)
image.repeat_x = image.repeat_y = False
depth = g.depth_texture((W,H))
depth.compare_func = ''
resolved = g.framebuffer(image, depth)
acc = g.framebuffer(g.texture((W,H),4,dtype='f2'))
lens['depth'] = 1

def start(t, warmth=0., silk=1., paper=0.):
    target.use()
    target.clear()
    g.disable(gl.DEPTH_TEST | gl.BLEND)
    sky['t'] = p['t'] = t
    sky['hit'] = response(t)[0]
    sky['warmth'], sky['silk'], sky['paper'] = warmth, silk, paper
    sky_pass.render(vertices=3)
    g.enable(gl.DEPTH_TEST | gl.BLEND)
    g.depth_func = '<='

def render(t, camera, takes, flash=None, overlay=None, *, grade=0.):
    acc.clear()
    for i in range(takes):
        time=t+((i+.5)/takes-.5)*.012
        focus, aperture, streak = camera(time)
        g.disable(gl.DEPTH_TEST | gl.BLEND)
        g.copy_framebuffer(resolved,target)
        image.build_mipmaps(max_level=7)
        acc.use()
        image.use(0)
        depth.use(1)
        lens['weight'] = 1/takes
        lens['focus'] = .5-.5*focus/(3400*(1-focus/2400))
        lens['aperture'], lens['streak'] = aperture, streak
        g.enable(gl.BLEND)
        g.blend_func = (gl.ONE,gl.ONE)
        lens_pass.render(vertices=3)
        g.blend_func = (gl.SRC_ALPHA,gl.ONE_MINUS_SRC_ALPHA)
    # Screen-space titles stay out of the scene's depth and bloom mipmaps.
    # Draw at the centre of the shutter, before the common grade and fade.
    if overlay is not None:
        overlay()
    g.disable(gl.BLEND)
    final.use()
    acc.color_attachments[0].use(0)
    finish['t'] = t
    finish['fade'] = sm((t+.03)/.23)*sm((47.33-t)/.8)
    if flash is None:
        flash = sum(max(0,1-abs(t-cut)/.14)**3 for cut in (4.52,8.95,13.38,26.67,42.16,44.37))*.34
    finish['flash'] = flash
    finish['grade'] = grade
    finish_pass.render(vertices=3)
    return final.read(components=3,alignment=1)
