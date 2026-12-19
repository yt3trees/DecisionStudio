"""Build editable Cycles product shots. Run with Blender 4.5 in background."""
import argparse
import sys
import math
from pathlib import Path
from math import sin, cos, pi, radians as rad

import bpy
from mathutils import Vector

OUT = Path(__file__).resolve().parent / 'output' / 'atelier'
PROJECTS = Path(__file__).resolve().parent / 'blender'
PRESETS = {'letter':(1536,14), 'logo':(1080,18), 'routes':(720,12), 'tools':(840,14)}
FPS = 60
BEAT = .5535


def smooth(x):
    x = min(1., max(0., x))
    return x*x*(3-2*x)


def paint(name, rgb, metallic=0., rough=.25, *, glass=0., emit=0., coat=.34):
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    inputs = mat.node_tree.nodes.get('Principled BSDF').inputs
    for k, v in [('Base Color', (*rgb,1)), ('Metallic', metallic), ('Roughness', rough),
                 ('Coat Weight',coat), ('Coat Roughness',.105), ('Transmission Weight',glass),
                 ('Emission Color',(*rgb,1)), ('Emission Strength',emit)]:
        inputs[k].default_value = v
    mat.diffuse_color=(*rgb,1)
    return mat


def mount(obj, parent, pos, mat=None):
    obj.parent = parent
    obj.location = pos
    if mat:
        obj.data.materials.append(mat)
    return obj


def group(name, parent=None, pos=(0,0,0)):
    obj = bpy.data.objects.new(name, None)
    bpy.context.collection.objects.link(obj)
    obj.empty_display_size = .22
    return mount(obj,parent,pos)


def rounded(w,h,r):
    pts=[]
    for i,(sx,sy) in enumerate(((1,1),(-1,1),(-1,-1),(1,-1))):
        for j in range(25):
            a=(i+j/24)*pi/2
            pts.append((sx*(w/2-r)+r*cos(a),sy*(h/2-r)+r*sin(a)))
    return pts


def extrude(name, parent, xy, depth, bevel, mat, pos=(0,0,0)):
    n=len(xy)
    mesh=bpy.data.meshes.new(name)
    verts=[(x,y,z) for z in (-depth/2,depth/2) for x,y in xy]
    faces=[tuple(reversed(range(n))),tuple(range(n,2*n))]
    faces.extend((i,(i+1)%n,(i+1)%n+n,i+n) for i in range(n))
    mesh.from_pydata(verts, [], faces)
    mesh.update()
    obj=bpy.data.objects.new(name,mesh)
    bpy.context.collection.objects.link(obj)
    for p in mesh.polygons:
        p.use_smooth=True
    if bevel:
        mod=obj.modifiers.new('Polished edges','BEVEL')
        mod.width=bevel
        mod.segments=5
        mod.use_clamp_overlap=False
        mod.harden_normals=True
    obj.modifiers.new('Panel normals','WEIGHTED_NORMAL').keep_sharp=True
    return mount(obj,parent,pos,mat)


def plate(name, parent, size, r, bevel, mat, pos):
    w,h,d=size
    return extrude(name,parent,rounded(w,h,r),d,bevel,mat,pos)


def line(name,parent,points,r,mat,loop=False):
    data=bpy.data.curves.new(name,'CURVE')
    data.dimensions='3D'
    data.bevel_depth=r
    data.bevel_resolution=5
    data.use_fill_caps=True
    poly=data.splines.new('POLY')
    poly.points.add(len(points)-1)
    for p,co in zip(poly.points,points):
        p.co=(*co,1)
    poly.use_cyclic_u=loop
    obj=bpy.data.objects.new(name,data)
    bpy.context.collection.objects.link(obj)
    return mount(obj,parent,(0,0,0),mat)


def rim(parent,w,h,r,z,d,mat):
    return line('Edge inlay',parent,[(x,y,z) for x,y in rounded(w,h,r)],d,mat,True)


def ring(parent,R,r,z,mat):
    bpy.ops.mesh.primitive_torus_add(major_segments=96,minor_segments=24,major_radius=R,minor_radius=r)
    obj=bpy.context.object
    obj.name='Turned ring'
    for p in obj.data.polygons:
        p.use_smooth=True
    return mount(obj,parent,(0,0,z),mat)


def softbox(name, pos, w, h, watts, col, parent=None, angle=0):
    data=bpy.data.lights.new(name,'AREA')
    data.shape='RECTANGLE'
    data.size=w
    data.size_y=h
    data.energy=watts
    data.color=col
    obj=bpy.data.objects.new(name,data)
    bpy.context.collection.objects.link(obj)
    mount(obj,parent,pos)
    obj.rotation_euler=(-Vector(pos)).to_track_quat('-Z','Y').to_euler()
    obj.rotation_euler.rotate_axis('Z',rad(angle))
    return obj


def enable_gpu():
    prefs=bpy.context.preferences.addons['cycles'].preferences
    prefs.compute_device_type='OPTIX'
    prefs.refresh_devices()
    for device in prefs.devices:
        device.use=device.type=='OPTIX'
    if not any(d.use for d in prefs.devices):
        raise RuntimeError('This render preset requires an OptiX GPU.')


def setup(args):
    bpy.ops.wm.read_factory_settings(use_empty=True)
    s=bpy.context.scene
    s.name='Decision Studio | '+args.shot
    s.render.engine='CYCLES'
    enable_gpu()
    s.cycles.device='GPU'
    s.cycles.samples=args.samples
    s.cycles.use_adaptive_sampling=False
    s.cycles.use_denoising=True
    s.cycles.denoiser='OPENIMAGEDENOISE'
    s.cycles.denoising_use_gpu=True
    s.cycles.max_bounces=6
    s.cycles.diffuse_bounces=2
    s.cycles.glossy_bounces=4
    s.cycles.transmission_bounces=5
    s.cycles.sample_clamp_indirect=4
    s.cycles.blur_glossy=.45
    s.render.use_persistent_data=True
    s.render.film_transparent=True
    s.render.fps=FPS
    s.render.resolution_x=s.render.resolution_y=args.size
    s.render.resolution_percentage=100
    s.render.image_settings.file_format='PNG'
    s.render.image_settings.color_mode='RGBA'
    s.render.image_settings.compression=15
    s.view_settings.view_transform='AgX'
    s.view_settings.look='AgX - Medium High Contrast'
    s.world=bpy.data.worlds.new('Blue hour')
    s.world.color=(.10,.14,.23)
    bpy.ops.object.camera_add(location=(0,0,15))
    s.camera=bpy.context.object
    s.camera.data.lens=76
    s.camera.data.sensor_width=36
    softbox('Overhead diffuser',(-4.5,5.7,6),5,4,790,(.94,.98,1))
    softbox('Ice strip',(5,2,2.5),.62,7,480,(.46,.76,1))
    softbox('Cool return',(-4,-3.6,2),1.1,6,380,(.3,.48,1))
    softbox('Cobalt rim',(1,-3.8,-2),6,1.8,650,(.085,.23,1))
    softbox('Rear edge',(-3,4,-1),4,2,520,(.32,.67,1))
    arm=group('Travelling highlight')
    softbox('Ribbon',(-1,4,5),6,.58,320,(.86,.94,1),arm,19)
    return s,arm


def key(obj,frame,**props):
    for name,val in props.items():
        setattr(obj,name,val)
        obj.keyframe_insert(data_path=name,frame=frame)


def logo(s,arm):
    root=group('01 | Sapphire assembly')
    back=group('Titanium case',root)
    core=group('Optical wafer',root)
    lens=group('Cover glass',root)
    rail=group('Decision paths',root)
    titanium=paint('Titanium',(.45,.58,.82),.97,.18)
    mirror=paint('Palladium',(.91,.955,1),1,.13)
    bright=paint('Porcelain light',(.86,.965,1),.3,.17,emit=.78)
    obsidian=paint('Black ceramic',(.008,.016,.045),.52,.18)
    rimlight=paint('Fibre',(.055,.39,1),.27,.16,emit=1.8)
    glass=paint('Optical glass',(.68,.86,1),.0,.059,glass=.97,coat=.1)
    body=paint('Sapphire',(.012,.064,.43),.59,.22)
    tree=body.node_tree
    tex=tree.nodes.new('ShaderNodeTexCoord')
    grad=tree.nodes.new('ShaderNodeVectorMath')
    grad.operation='DOT_PRODUCT'
    grad.inputs[1].default_value=(.68,-.62,0)
    ramp=tree.nodes.new('ShaderNodeValToRGB')
    ramp.color_ramp.elements[0].color=(.004,.014,.058,1)
    ramp.color_ramp.elements[1].position=.48
    ramp.color_ramp.elements[1].color=(.006,.21,1,1)
    ramp.color_ramp.elements.new(.26).color=(.008,.043,.43,1)
    tree.links.new(tex.outputs['Generated'],grad.inputs[0])
    tree.links.new(grad.outputs['Value'],ramp.inputs[0])
    tree.links.new(ramp.outputs[0],tree.nodes['Principled BSDF'].inputs[0])
    plate('Chassis',back,(4,4,.46),.94,.14,titanium,(0,0,-.32))
    plate('Gasket',back,(4.015,4.015,.08),.95,.024,obsidian,(0,0,-.24))
    rim(back,4.005,4.005,.941,-.195,.014,mirror)
    plate('Glass substrate',core,(3.98,3.98,.21),.93,.093,glass,(0,0,.018))
    plate('Blue enamel',core,(3.88,3.88,.11),.89,.048,body,(0,0,.133))
    rim(core,3.876,3.876,.892,.112,.019,rimlight)
    plate('Crown',lens,(3.97,3.97,.248),.926,.112,glass,(0,0,.316))
    rim(lens,3.74,3.74,.835,.441,.012,mirror)
    for dx in (-1,1):
        for dy in (-1,1):
            path=[(.94*dx,.24*dy,.512),(.24*dx,.89*dy,.512)]
            line('Bridge',rail,path,.087,mirror)
            line('Luminous inset',rail,[(x,y,z+.056) for x,y,z in path],.045,bright)
    nodes=[]
    for i,(x,y) in enumerate(((0,1.115),(1.18,0),(0,-1.115),(-1.18,0))):
        obj=group('Node %d'%(i+1),root,(x,y,0))
        nodes.append(obj)
        ring(obj,.342,.112,.537,mirror)
        ring(obj,.345,.056,.613,bright)
        ring(obj,.421,.009,.617,titanium)
        ring(obj,.242,.015,.603,rimlight)
    # Two takes on one timeline: title reveal and agent-to-endboard.
    for f in range(870):
        if f<160:
            b=f/FPS/BEAT
            u=1-smooth(b/2.1)
            tilt=60*u+12-4*b
            rot=(-19*u+3,tilt,14*u-3+b)
            split=u
            phase=b*.74
        else:
            b=(f-160)/FPS/BEAT
            u=1-smooth(b/1.9)
            split=.6*u+smooth((b-11.62)/1.42)*(1-smooth((b-13.1)/2.09))
            rest=smooth((b-13.05)/2.18)
            rot=(9*(1-rest)+7*split,(29-2.6*b)*(1-rest)-54*split,
                 -11*u+17*split+3*sin(b*.64)*(1-rest))
            phase=b*.48
        key(root,f,rotation_euler=tuple(map(rad,rot)))
        key(arm,f,rotation_euler=(0,0,phase))
        for obj,gap in ((back,-1.28),(core,-.65),(lens,-.115),(rail,.49)):
            key(obj,f,location=(0,0,split*gap))
        for i,obj in enumerate(nodes):
            key(obj,f,location=(obj.location.x,obj.location.y,split*(.83+.29*sin(i*pi/2))))
    return 870


def typeface(parent, font, message, width, mat, pos):
    data=bpy.data.curves.new('Typeset '+message,'FONT')
    data.font=font
    data.body=message
    data.align_x='CENTER'
    data.align_y='CENTER'
    data.extrude=.0008
    obj=bpy.data.objects.new(message,data)
    bpy.context.collection.objects.link(obj)
    mount(obj,parent,pos,mat)
    bpy.context.view_layer.update()
    k=width/obj.dimensions.x
    obj.scale=(k,k,k)
    return obj


def letter(s,arm,routes=False):
    root=group('02 | Priority mail')
    s.camera.data.lens=70
    navy=paint('Ultramarine liner',(.004,.015,.073),.42,.27)
    alloy=paint('Anodised aluminium',(.38,.58,.95),.9,.19)
    blue=paint('French blue',(.027,.127,.53),.59,.275)
    wing=paint('Indigo silk',(.019,.090,.46),.53,.285)
    flap=paint('Periwinkle enamel',(.057,.23,.855),.52,.24)
    piping=paint('Ice piping',(.5,.79,1),.87,.15,emit=.18)
    red=paint('Vermilion',(.95,.018,.031),.28,.22)
    white=paint('Cotton paper',(.91,.925,1),rough=.74,coat=0)
    snow=paint('Glazed white',(1,.97,.94),rough=.26,emit=.48)
    black=paint('Form ink',(.007,.012,.038),rough=.89,coat=0)
    ink=paint('Flag ink',(.66,.002,.009),rough=.87,coat=0)
    sky=paint('Form blue',(.014,.121,.63),rough=.87,coat=0)
    muted=paint('Ruling',(.34,.43,.66),rough=.8,coat=0)
    rose=paint('Flag paper',(1,.57,.55),rough=.81,coat=0)
    pale=paint('Label paper',(.42,.68,1),rough=.81,coat=0)
    font=bpy.data.fonts.load('C:/Windows/Fonts/NotoSansJP-Black.otf')
    plate('Machined back',root,(4.66,3.13,.215),.35,.092,alloy,(0,0,-.186))
    plate('Sleeve',root,(4.60,3.07,.105),.33,.043,navy,(0,0,-.051))
    rim(root,4.605,3.084,.338,-.06,.022,piping)
    # Separate front and side folds form a real pocket above the two sheets.
    pocket=[(-2.29,1.30),(-2.29,-1.19)]
    for i in range(17):
        a=pi+pi/2*i/16
        pocket.append((-1.96+.33*cos(a),-1.19+.33*sin(a)))
    for i in range(17):
        a=pi/2*(i/16-1)
        pocket.append((1.96+.33*cos(a),-1.19+.33*sin(a)))
    pocket.extend([(2.29,1.30),(.17,-.222),(.09,-.263),(0,-.272),(-.09,-.263),(-.17,-.222)])
    del pocket[1]
    extrude('Folded sides',root,pocket,.136,.037,wing,(0,0,.14))
    front=pocket[8:28]+[(.31,-.146),(.17,-.231),(.09,-.27),(0,-.289),(-.09,-.27),(-.17,-.231),(-.31,-.146)]
    extrude('Lower panel',root,front,.026,.011,blue,(0,0,.22))
    # The two diagonal seams converge under the closed flap.
    for sign in (-1,1):
        line('Glint',root,[(sign*2.184,-1.419,.233),(sign*.31,-.156,.233)],.007,piping)
    lid=group('Hinged flap',root)
    flappts=[(-2.288,-.252),(-.166,-1.926),(-.091,-1.965),(0,-1.981),(.091,-1.965),(.166,-1.926),(2.288,-.252)]
    for sign in (1,-1):
        for j in range(13):
            a=pi*((j/12)+(1 if sign==-1 else 0))/2
            flappts.append((sign*2.032+.25*cos(a),-.25+.25*sin(a)))
    del flappts[7]
    del flappts[-1]
    extrude('Top fold',lid,flappts,.142,.052,flap)
    line('Fold trim',lid,[(x*.981,y+.044,.069) for x,y in flappts[:7]],.011,piping)
    if routes:
        # A continuous take for each destination in the batch shot.
        lid.location=(0,1.518,.296)
        s.camera.data.lens=88
        for lane,color in enumerate(((.008,.68,.405),(1,.455,.012),(.98,.038,.084))):
            for mat,factor in ((blue,.76),(wing,.48),(flap,1.)):
                socket=mat.node_tree.nodes['Principled BSDF'].inputs['Base Color']
                for n in (0,159):
                    socket.default_value=(*(v*factor for v in color),1)
                    socket.keyframe_insert(data_path='default_value',frame=160*lane+n)
            for n in range(160):
                f=160*lane+n
                b=n/60
                open_up=1-smooth(b/.60)
                angles=(6*cos(b*2+lane), (1-lane)*14+11*sin(b*2+lane)+open_up*24,
                        (1-lane)*6+3*sin(b*1.8+lane)-open_up*11)
                key(root,f,rotation_euler=tuple(map(rad,angles)))
                key(arm,f,rotation_euler=(0,0,b*1.47+lane))
        return 480
    badge=group('Urgent marker',root)
    ring(badge,.417,.036,.007,piping)
    plate('Enamel badge',badge,(.872,.872,.204),.435,.084,red,(0,0,.045))
    plate('Exclamation',badge,(.098,.311,.027),.047,.011,snow,(0,.086,.154))
    plate('Dot',badge,(.112,.112,.027),.055,.011,snow,(0,-.193,.154))
    sheets=[]
    stock=[]
    for i,(tag,first,last) in enumerate((('質問','営業時間を','教えてください。'),('至急','全サービスが','停止しています。'))):
        paper=group('Ticket '+str(i+1),root)
        sheets.append(paper)
        stock.append(plate('Stock',paper,(3.97,2.742,.014),.145,.005,white,(0,0,0)))
        plate('Tag',paper,(.865,.37,.004),.073,.001,rose if i else pale,(-1.26,.925,.009))
        typeface(paper,font,tag,.51,ink if i else sky,(-1.26,.933,.012))
        typeface(paper,font,first,2.156 if i else 1.781,black,(-.61 if i else -.796,.404,.011))
        typeface(paper,font,last,2.87,ink if i else black,(-.24,-.074,.011))
        for j,w in enumerate([2.7,1.77]):
            plate('Rule',paper,(w,.026,.002),.011,0,muted,(-1.67+w/2,-.56-.20*j,.009))
    for f in range(539):
        b=(f/FPS-.095)/BEAT
        turn=smooth((b-6.81)/1.8)
        opened=smooth((b-7.38)/1.44)
        lift=smooth((b-8.42)/1.08)
        swap=smooth((b-11.12)/1.19)
        urgent=smooth((b-11.58)/1.07)
        start=1-smooth((b+.15)/3.59)
        end=smooth((b-14.96)/1.2)
        key(root,f,location=(0,-.94*turn,0),
            rotation_euler=tuple(map(rad,(7+8*start-9*turn, -18-31*start+8*sin(b*.91)+13*turn+22*end,
                                         12+16*start-4*sin(b*.77)-15*turn+25*end))))
        key(arm,f,rotation_euler=(0,0,b*.28+.3))
        key(lid,f,location=(0,1.518,.296-.47*smooth((opened-.62)/.38)),
            rotation_euler=(rad(-194*opened),0,0))
        k=smooth((b-4.87)/.71)*(1-smooth((b-7.13)/.43))
        k=max(.00001,k+.14*sin(k*pi))
        key(badge,f,location=(1.934,1.213,.44+.24*(1-k)),scale=(k,k,k))
        for i,k in enumerate((lift,urgent)):
            # Raise each ticket from inside the pocket. Its lower edge stays
            # behind the diagonal folds until the next ticket covers it.
            show=smooth(k/.4)
            extra=.56*k
            key(stock[i],f,location=(0,-extra,0),scale=(1,1+extra/1.371,1))
            offset=.06 if i else -.09-.02*swap
            angle=3 if i else 4+4*swap
            key(sheets[i],f,location=(offset*k,-.62+2.51*k-(.26*swap if not i else 0),.018+i*.03),
                rotation_euler=(0,0,rad(angle*k)),scale=(1,.001+.999*show,1))
    # Make the project self-contained without embedding the installed font.
    for obj in list(s.objects):
        if obj.type=='FONT':
            bpy.context.view_layer.objects.active=obj
            bpy.ops.object.select_all(action='DESELECT')
            obj.select_set(True)
            bpy.ops.object.convert(target='MESH')
    return 539


def tools(s,arm):
    """A tabbed checklist and a branching review path, one take each."""
    s.camera.data.lens=82
    chrome=paint('Platinum',(.71,.8,1),.92,.154)
    azure=paint('Cobalt',(.014,.083,.5),.61,.21)
    midnight=paint('Midnight glass',(.006,.024,.117),.44,.17)
    milk=paint('Frosted porcelain',(.91,.95,1),.23,.26,emit=.07)
    glow=paint('Electric white',(.68,.92,1),.3,.21,emit=.71)
    green=paint('Jade',(.01,.71,.395),.41,.22,emit=.09)
    blue=paint('Sky',(.145,.39,.94),.44,.23)
    pages=group('03 | Notes')
    stack=[]
    for i,mat in enumerate((milk,blue,azure)):
        page=group('Folio '+str(i+1),pages)
        stack.append(page)
        plate('Cover',page,(3.12,3.82,.14),.36,.056,mat,(0,0,0))
    for i,w in enumerate((1.48,2.16,2.03,1.58)):
        plate('Line',stack[0],(w,.151,.041),.074,.018,azure if not i else midnight,
              (-1.07+w/2, .79-.47*i, .082))
    plate('Tab',stack[0],(1.37,.44,.17),.17,.072,chrome,(0,1.73,.102))
    plate('Tab inset',stack[0],(.78,.078,.025),.035,.009,midnight,(0,1.735,.195))
    stamp=group('Approval',pages)
    plate('Medallion',stamp,(1.67,1.67,.245),.834,.104,green,(0,0,0))
    ring(stamp,.806,.047,.016,chrome)
    points=[(-.41,.012,.15),(-.11,-.28,.15),(.417,.29,.15)]
    line('Check',stamp,points,.09,milk)
    for pos in points:
        bpy.ops.mesh.primitive_uv_sphere_add(radius=.09)
        mount(bpy.context.object,stamp,pos,milk)
    tile=group('04 | Review')
    plate('Base',tile,(4.1,4.1,.42),.98,.145,chrome,(0,0,-.16))
    plate('Core',tile,(4.04,4.04,.29),.95,.126,azure,(0,0,.044))
    plate('Glaze',tile,(3.97,3.97,.24),.925,.113,midnight,(0,0,.19))
    rim(tile,3.83,3.83,.87,.278,.014,blue)
    branch=[(.9,-.89,.385),(.9,.153,.385)]
    for j in range(1,21):
        a=pi*.5*j/20
        branch.append((.51+.39*cos(a),.153+.39*sin(a),.385))
    branch.append((-.90,.543,.385))
    for path in (branch,[(-.90,-.93,.385),(-.90,1.05,.385)]):
        line('Bus',tile,path,.116,chrome)
        line('Light guide',tile,[(x,y,z+.058) for x,y,z in path],.08,glow)
    for x,y in [(-.9,-.93),(.9,-.93),(-.9,1.06)]:
        p=group('Terminal',tile,(x,y,.445))
        plate('Socket',p,(.655,.655,.17),.326,.058,midnight,(0,0,0))
        ring(p,.293,.077,.085,chrome)
        ring(p,.287,.042,.154,glow)
    dot=group('Review confirmed',tile)
    plate('Jade inset',dot,(.45,.45,.094),.224,.039,green,(0,0,0))
    for f in range(400):
        b=(f%200)/60/BEAT*4/3
        key(arm,f,rotation_euler=(0,0,b*.5))
        k=smooth((b-.5)/1.58)
        for i,page in enumerate(stack):
            key(page,f,location=(.32-.39*i*k,.29-.17*i,-.263*i),
                rotation_euler=(0,0,rad(3+i*8*k)))
        u=smooth((b-2.03)/.92)
        z=.0001+u+.154*sin(u*pi)
        key(stamp,f,location=(1.35,-1.14,.43+.63*(1-u)),scale=(z,z,z))
        k=smooth((b-1.98)/2.44)
        x=.90-1.8*smooth((k-.29)/.54)
        y=-.93+1.473*smooth(k/.38)+.52*smooth((k-.77)/.23)
        key(dot,f,location=(x,y,.62))
        for i,obj in enumerate((pages,tile)):
            a=1-smooth((b-.81*i)/2.24)
            key(obj,f,location=(0 if i==f//200 else 30,0,0),
                rotation_euler=tuple(map(rad,(7*sin(b*.58),(1-2*i)*(14+37*a+5*cos(b*.62)),(1-2*i)*(5+20*a)))))
    return 400


def run():
    parser=argparse.ArgumentParser()
    parser.add_argument('shot',choices=PRESETS)
    parser.add_argument('--frames',type=int,nargs='+')
    parser.add_argument('--size',type=int)
    parser.add_argument('--samples',type=int)
    parser.add_argument('--test',action='store_true')
    parser.add_argument('--project-only',action='store_true')
    parser.add_argument('--from-project',action='store_true')
    args=parser.parse_args(sys.argv[sys.argv.index('--')+1:])
    size,samples=PRESETS[args.shot]
    args.size=args.size or size
    args.samples=args.samples or samples
    dest=OUT/('tests' if args.test else args.shot)
    dest.mkdir(parents=True,exist_ok=True)
    project=PROJECTS/(args.shot+'.blend')
    if args.from_project:
        bpy.ops.wm.open_mainfile(filepath=str(project))
        enable_gpu()
        s=bpy.context.scene
        n=s.frame_end+1
    else:
        s,arm=setup(args)
        if args.shot in ('letter','routes'):
            n=letter(s,arm,args.shot=='routes')
        else:
            n=logo(s,arm) if args.shot=='logo' else tools(s,arm)
        s.frame_start,s.frame_end=0,n-1
        if not args.test:
            path=project if args.project_only else OUT/project.name
            path.parent.mkdir(parents=True,exist_ok=True)
            if args.project_only and path.exists():
                raise FileExistsError(f'Keep the existing project intact: {path}')
            s.render.filepath='//'+('../output/atelier/' if args.project_only else '')+args.shot+'/'+args.shot+'-'
            for start,name in {
                'letter':[(0,'Approach'),(168,'Alert'),(251,'Open'),(323,'Hours'),(417,'Outage')],
                'logo':[(0,'Assemble'),(160,'Connect'),(551,'Explode'),(675,'End title')],
                'routes':[(0,'Reply'),(160,'Review'),(320,'Escalate')],
                'tools':[(0,'Notes'),(200,'Review')]
            }[args.shot]:
                s.timeline_markers.new(name,frame=start)
            s.frame_set({'logo':18,'letter':444,'routes':61,'tools':111}[args.shot])
            bpy.ops.object.select_all(action='DESELECT')
            for area in bpy.context.screen.areas:
                if area.type=='VIEW_3D':
                    view=area.spaces.active
                    view.overlay.show_overlays=False
                    view.shading.color_type='MATERIAL'
                    view.region_3d.view_perspective='CAMERA'
            bpy.ops.wm.save_as_mainfile(filepath=str(path),compress=True,relative_remap=False)
    if args.project_only:
        return
    for f in args.frames or range(n):
        s.frame_set(f)
        s.render.filepath=str(dest/('%s-%04d.png'%(args.shot,f)))
        bpy.ops.render.render(write_still=True)


if __name__=='__main__':
    run()
