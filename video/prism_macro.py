"""Prism camera inserts. Scene units and materials come from the original Blender files."""
from math import cos, sin, pi, radians, exp, log
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parent
FOLD = range(493, 538)
TITLE = range(538, 616)
FINALE = range(2830, 2931)
NODES = (574, 582, 590, 598)


def ramp(f, start, end):
    u = max(0., min(1., (f-start)/(end-start)))
    return u*u*(3-2*u)


def mix(a, b, u):
    return a+(b-a)*u


def geometric(a, b, u):
    return exp(mix(log(a),log(b),u))


def camera(scene, point, distance, lens, yaw=0, roll=0, x=0, y=0, blur=0):
    from mathutils import Euler, Vector
    cam = scene.camera
    rotation = Euler((0,radians(yaw),radians(roll)), 'XYZ')
    cam.rotation_euler = rotation
    cam.location = Vector(point) + rotation.to_matrix() @ Vector((0,0,distance))
    cam.data.lens = lens
    cam.data.shift_x, cam.data.shift_y = -x/1920, y/1920
    cam.data.clip_start = .008
    dof = cam.data.dof
    dof.use_dof = blur > .002
    dof.focus_distance = distance
    dof.aperture_fstop = 1.35/max(.001,blur)
    dof.aperture_blades = 9


def fold(scene, f):
    import bpy
    from mathutils import Vector
    # Hold the open letter. Track a real silver seam on its left wing.
    scene.frame_set(min(501,f))
    paper = bpy.data.objects['Ticket 2']
    paper.location = (.06,2.41,.048)
    paper.scale = (1,1,1)
    paper.rotation_euler = (0,0,radians(3))
    stock = next(o for o in paper.children if o.name.startswith('Stock'))
    stock.location = (0,-.83,0)
    stock.scale = (1,1+.83/1.371,1)
    root = bpy.data.objects['02 | Priority mail']
    u = ramp(f,493,538)
    lock = ramp(f,493,527)
    root.rotation_euler = tuple(mix(a,radians(b),lock)
                                for a,b in zip(root.rotation_euler,(0,0,6)))
    k = mix(.29,.58,ramp(f,510,543))
    seam = Vector((mix(-2.184,-.31,k),mix(-1.419,-.156,k),.233))
    focus = root.location + root.rotation_euler.to_matrix() @ seam
    b = (f/60-.095)/.5535
    factor = 1.058/(1-34/2400)
    camera(scene,focus*lock,geometric(15,.51,u),mix(70*1160*factor/1920,52,u),
           x=443*(1-lock)/(1-34/2400),y=(7*sin(.8*b)-9)*(1-lock)/(1-34/2400),
           blur=.42*sin(pi*u))


def title(scene,f):
    import bpy
    from mathutils import Vector
    scene.frame_set(f-537)
    root = bpy.data.objects['01 | Sapphire assembly']
    u = ramp(f,538,586)
    angle = 39*sin(pi*ramp(f,546,601))
    root.rotation_euler = tuple(map(radians, (3*u,angle+mix(0,12-4*(f-537)/33.21,u),
                                               mix(-3.1,-3+(f-537)/33.21,u))))
    split = 1-ramp(f,555,585)
    for name,gap in [('Titanium case',-1.28),('Optical wafer',-.65),('Cover glass',-.115),
                     ('Decision paths',.49)]:
        bpy.data.objects[name].location.z = split*gap
    for i,seat in enumerate(NODES):
        node = bpy.data.objects[f'Node {i+1}']
        node.location.z = split*.49+(1.09+.11*i)*(1-ramp(f,seat-16,seat))
    # Continue the diagonal on the porcelain inlay between the left and top nodes.
    aim = Vector((-.59,.565,.57+.49*split))
    point = (root.rotation_euler.to_matrix() @ aim)*(1-ramp(f,543,572))
    camera(scene,point,geometric(1.22,15,u),mix(50,76*754*1.08/1920,u),
           x=-550*ramp(f,550,596),y=-20*u,blur=.47*(1-u))


def finale(scene, f):
    import bpy
    # Begin with the same projection as the orbit shot. The lens enters
    # through the open right edge, then rises through the centre of the rails.
    b = (f/60-.095)/.5535
    phase = 10.55+b-84
    s = ramp(f,2830,2847)
    scene.frame_set(round(160+33.21*mix(phase,16,s)))
    root = bpy.data.objects['01 | Sapphire assembly']
    root.rotation_euler = tuple(a*(1-s) for a in root.rotation_euler)
    split = ramp(f,2830,2859)*(1-ramp(f,2891,2929))
    for name,gap in [('Titanium case',-1.9),('Optical wafer',-.81),('Cover glass',-.12),
                     ('Decision paths',1.18)]:
        bpy.data.objects[name].location.z = split*gap
    for i in range(4):
        bpy.data.objects[f'Node {i+1}'].location.z = split*(1.62+.17*cos(i*pi/2))
    enter = ramp(f,2831,2864)
    lift = ramp(f,2873,2894)
    back = ramp(f,2883,2926)
    yaw = 88*enter*(1-lift)
    distance = geometric(15,2.95,enter)*geometric(1,.247,ramp(f,2862,2883))
    distance = geometric(distance,15,back)
    centre = ramp(phase,10.55,12.08)
    start = 76*754*(1.08+.25*centre)/(1920*(1-(12+182*centre)/2400))
    lens = mix(mix(start,30,enter),76*754*.64/(1920*(1-12/2400)),back)
    k = 1/(1-(12+182*centre)/2400)
    z = .87*enter*(1-back)
    camera(scene,(0,.16*sin(pi*enter),z),distance,lens,yaw,10*sin(pi*enter)-6*sin(pi*lift),
           x=543*(1-centre)*k*(1-s),y=36*(1-centre)*k*(1-s)-146*back/(1-12/2400),
           blur=.57*enter*(1-back))


def render(frames, draft=False):
    import bpy
    sys.path.insert(0,str(ROOT))
    from prism_cycles import configure
    dest = ROOT/'output'/('prism-macro/study' if draft else 'prism-plates/macro')
    dest.mkdir(parents=True,exist_ok=True)
    for name in ('letter','logo'):
        selected = [f for f in frames if (f in FOLD)==(name=='letter')]
        if not selected:
            continue
        scene = configure(name)
        # Blender evaluates actions again on render. Sample the hand-off poses
        # before taking over the animated assemblies, leaving the lights live.
        root = bpy.data.objects['02 | Priority mail' if name=='letter' else '01 | Sapphire assembly']
        poses = {}
        for f in selected:
            scene.frame_set(min(501,f) if name=='letter' else round(160+33.21*(10.55+(f/60-.095)/.5535-84)))
            poses[f] = root.location.copy(), root.rotation_euler.copy()
        root.animation_data_clear()
        if name=='logo':
            for child in root.children:
                child.animation_data_clear()
        scene.render.resolution_x, scene.render.resolution_y = (640,360) if draft else (1920,1080)
        scene.cycles.samples = 5 if draft else 28
        scene.cycles.transmission_bounces = 8
        scene.cycles.max_bounces = 10
        for f in selected:
            root.location, root.rotation_euler = poses[f]
            shot = fold if f in FOLD else title if f in TITLE else finale
            shot(scene,f)
            if f in NODES:
                from bpy_extras.object_utils import world_to_camera_view
                from mathutils import Vector
                bpy.context.view_layer.update()
                node = bpy.data.objects[f'Node {NODES.index(f)+1}']
                pos = world_to_camera_view(scene,scene.camera,node.matrix_world @ Vector((0,0,.61)))
                print('Seat', f, round((pos.x-.5)*1920), round((.5-pos.y)*1080), flush=True)
            scene.render.filepath = str(dest/f'macro-{f:04d}.png')
            bpy.ops.render.render(write_still=True)


if __name__ == '__main__':
    mode,*numbers = sys.argv[sys.argv.index('--')+1:]
    render(list(map(int,numbers)),mode=='draft')
