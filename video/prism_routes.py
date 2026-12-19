"""Cyclic Cycles passes for the three destinations and unclassified mail."""
from math import cos, radians, sin, tau
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parent
PERIOD = 160
NEUTRAL = 3 * PERIOD
COLORS = ((.005, .75, .44), (1, .49, .018), (.98, .026, .069), (.35, .56, .95))


def render(frames):
    import bpy
    sys.path.insert(0, str(ROOT))
    from atelier import enable_gpu, softbox

    bpy.ops.wm.open_mainfile(filepath=str(ROOT / 'blender' / 'routes.blend'))
    enable_gpu()
    scene = bpy.context.scene
    scene.render.resolution_x = scene.render.resolution_y = 920
    scene.cycles.samples = 18
    scene.render.image_settings.compression = 8
    scene.render.use_persistent_data = True
    root = bpy.data.objects['02 | Priority mail']
    rig = bpy.data.objects['Travelling highlight']
    root.animation_data_clear()
    rig.animation_data_clear()
    softbox('Fold accent', (-4.2, 1.4, 4), .42, 6.4, 135, (.84, .92, 1), rig, -21)
    layers = []
    for name, weight in [('French blue', .74), ('Indigo silk', .47), ('Periwinkle enamel', 1)]:
        tree = bpy.data.materials[name].node_tree
        tree.animation_data_clear()
        layers.append((tree.nodes['Principled BSDF'].inputs['Base Color'], weight))
    dest = ROOT / 'output' / 'prism-plates' / 'routes'
    dest.mkdir(parents=True, exist_ok=True)
    for n in frames:
        lane, frame = divmod(n, PERIOD)
        # Match the normals and reflections exactly across the two threshold crossings.
        phase = tau * frame / PERIOD
        root.rotation_euler = tuple(map(radians, (
            5 * sin(phase), 11 * sin(phase) - 2 * sin(2 * phase), 3 * sin(phase))))
        rig.rotation_euler = (0, 0, .45 + .77 * sin(phase) - .16 * cos(phase * 2))
        for socket, weight in layers:
            socket.default_value = (*(v * weight for v in COLORS[lane]), 1)
        scene.render.filepath = str(dest / f'routes-{n:04d}.png')
        bpy.ops.render.render(write_still=True)


if __name__ == '__main__':
    name, *numbers = sys.argv[sys.argv.index('--') + 1:]
    render(map(int, numbers))
