"""A single, assembled logo for the transition from the terminal to the end card."""
from pathlib import Path
from math import radians, sin, pi
import sys

ROOT = Path(__file__).resolve().parent
FIRST, LAST = 2796, 2916


def render(frames):
    import bpy
    sys.path.insert(0,str(ROOT))
    from atelier import smooth
    from prism_cycles import configure
    scene = configure('logo')
    dest = ROOT/'output'/'prism-plates'/'resolve'
    dest.mkdir(parents=True,exist_ok=True)

    # Match the outgoing pose, then ease to face the viewer. Keep the case,
    # glass, lines and rings together, including during Blender's re-evaluation.
    scene.frame_set(510)
    root = bpy.data.objects['01 | Sapphire assembly']
    arm = bpy.data.objects['Travelling highlight']
    entry = root.rotation_euler.copy()
    angle = arm.rotation_euler.z
    for obj in (root,arm,*root.children):
        obj.animation_data_clear()
    for f in frames:
        u = (f-FIRST)/(LAST-FIRST)
        pose = smooth((u-.14)/.86)
        turn = sin(pi*smooth((u-.26)/.74))**2
        root.rotation_euler = tuple(a*(1-pose)+radians(b)*turn
                                    for a,b in zip(entry,(5,-29,8)))
        arm.rotation_euler.z = angle+.54*(1-(1-u)**3)+.25*turn
        scene.render.filepath = str(dest/f'resolve-{f:04d}.png')
        bpy.ops.render.render(write_still=True)


if __name__=='__main__':
    render(map(int,sys.argv[sys.argv.index('--')+2:]))
