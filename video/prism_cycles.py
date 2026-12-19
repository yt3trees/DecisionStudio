"""Prism lighting and animation overrides. Source .blend files stay intact."""
from pathlib import Path
from math import radians
import sys
import bpy

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT))
from atelier import enable_gpu, softbox, smooth

def material(name, color, roughness):
    inputs = bpy.data.materials[name].node_tree.nodes['Principled BSDF'].inputs
    inputs['Base Color'].default_value = (*color, 1)
    inputs['Roughness'].default_value = roughness
    return inputs

def sapphire_logo(scene):
    scene.world.color = (.058, .085, .185)
    glass = material('Optical glass', (.64, .86, 1), .045)
    glass['Transmission Weight'].default_value = .994
    glass['Coat Weight'].default_value = .035

    tree = bpy.data.materials['Sapphire'].node_tree
    enamel = tree.nodes['Principled BSDF'].inputs
    ramp = enamel['Base Color'].links[0].from_node
    # The diagonal in logo.blend runs from -0.62 to 0.68. Map its full
    # range onto the ramp so the upper left doesn't clamp to a flat grey.
    diagonal = ramp.inputs[0].links[0].from_socket
    shift = tree.nodes.new('ShaderNodeMath')
    shift.operation = 'MULTIPLY_ADD'
    shift.inputs[1].default_value = .77
    shift.inputs[2].default_value = .474
    tree.links.new(diagonal, shift.inputs[0])
    tree.links.new(shift.outputs[0], ramp.inputs[0])
    gradient = ramp.color_ramp
    gradient.interpolation = 'B_SPLINE'
    stops = gradient.elements
    while len(stops) > 1:
        stops.remove(stops[-1])
    stops[0].position = 0
    stops[0].color = (.004, .035, .27, 1)
    stops.new(.32).color = (.002, .015, .225, 1)
    stops.new(.51).color = (.002, .023, .30, 1)
    stops.new(.72).color = (.002, .115, .94, 1)
    stops.new(.94).color = (.002, .446, 1, 1)
    tree.links.new(ramp.outputs[0], enamel['Emission Color'])
    enamel['Emission Strength'].default_value = .185
    enamel['Metallic'].default_value = .77
    enamel['Coat Weight'].default_value = .15
    enamel['Roughness'].default_value = .18

def configure(shot):
    bpy.ops.wm.open_mainfile(filepath=str(ROOT / 'blender' / (shot + '.blend')))
    enable_gpu()
    scene = bpy.context.scene
    scene.render.use_persistent_data = True
    scene.render.image_settings.compression = 7
    rig = bpy.data.objects['Travelling highlight']
    if shot == 'letter':
        material('French blue', (.66,.018,.051), .29)
        material('Indigo silk', (.46,.006,.024), .285)
        material('Periwinkle enamel', (.96,.045,.082), .225)
        material('Anodised aluminium', (.99,.37,.39), .18)
        material('Ice piping', (1,.68,.63), .16)
        softbox('Rose edge', (4,-3,1), 1.3, 6, 285, (1,.19,.15), rig, -18)
        for group in ('Ticket 1', 'Urgent marker'):
            for obj in bpy.data.objects[group].children_recursive:
                obj.hide_render = True
        paper = bpy.data.objects['Ticket 2']
        paper.animation_data_clear()
        for obj in paper.children:
            obj.animation_data_clear()
    else:
        sapphire_logo(scene)
        material('Titanium', (.42,.56,.82), .145)
        softbox('Silver strip', (3.8,-2.6,4), .23, 6.5, 165, (1,.88,.72), rig, 34)
        softbox('Glacial edge', (-5.8,1,1), .26, 6, 230, (.21,.66,1), rig, -20)
        scene.cycles.samples = 48
    return scene

def render(shot, frames):
    scene = configure(shot)
    dest = ROOT / 'output' / 'prism-plates' / shot
    dest.mkdir(parents=True, exist_ok=True)
    for n in frames:
        scene.frame_set(n)
        if shot == 'letter':
            # Lift one incident report straight out of the sleeve.
            paper = bpy.data.objects['Ticket 2']
            stock = next(ob for ob in paper.children if ob.name.startswith('Stock'))
            u = smooth((n-284)/46)
            paper.location = (.06*u,-.62+3.03*u,.048)
            paper.scale = (1,.001+.999*smooth(u/.4),1)
            paper.rotation_euler = (0,0,radians(3*u))
            stock.location = (0,-.83*u,0)
            stock.scale = (1,1+.83*u/1.371,1)
        scene.render.filepath = str(dest / f'{shot}-{n:04d}.png')
        bpy.ops.render.render(write_still=True)

if __name__ == '__main__':
    name, *frames = sys.argv[sys.argv.index('--')+1:]
    render(name, map(int, frames))
