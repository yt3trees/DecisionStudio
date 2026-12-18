"""Use the FFmpeg bundled with the video environment."""
from pathlib import Path
import imageio_ffmpeg

ROOT = Path(__file__).resolve().parent


def ffmpeg():
    return imageio_ffmpeg.get_ffmpeg_exe()
