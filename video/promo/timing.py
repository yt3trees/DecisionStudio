"""Launch Theme (108 BPM)。原曲から8小節を抜き、最後の和音を81小節目に合わせる。"""
BAR, START = 60 / 108 * 4, .167
END = 11076 / 60

def sec(b):
    return START + b * BAR

def bar(t):
    return (t - START) / BAR
