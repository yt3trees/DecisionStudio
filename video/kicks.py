"""Rebuild the 3 kHz kick template matches for Reveal Mode."""
import json
from pathlib import Path
import subprocess
import numpy as np
from tools_video import ffmpeg, ROOT


def detect():
    pcm = subprocess.check_output([
        ffmpeg(), '-v', 'error', '-i', str(ROOT / 'Reveal Mode.mp3'),
        '-ac', '1', '-ar', '3000', '-f', 'f32le', '-',
    ])
    samples = np.frombuffer(pcm, np.float32)
    spectrum = np.fft.rfft(samples)
    hz = np.fft.rfftfreq(len(samples), 1/3000)
    bass = np.fft.irfft(spectrum * np.clip((175-hz)/65, 0, 1))
    # The first kick in this particular track starts at 4.520 seconds.
    ref = bass[13560:13560+420]
    matches = np.correlate(bass, ref, 'valid') / (ref @ ref)
    return [(round(i/3000, 5), round(float(matches[i]), 2))
            for i in range(450, len(matches)-450)
            if round(float(matches[i]), 2) >= .4
            and matches[i] == matches[i-450:i+451].max()]


if __name__ == '__main__':
    hits = detect()
    if not hits:
        raise ValueError('No kick found. Check the reference segment.')
    (ROOT / 'assets' / 'kick-track.json').write_text(json.dumps(hits), encoding='utf8')
    print(f'{len(hits)} kicks')
