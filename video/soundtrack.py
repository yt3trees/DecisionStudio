"""Local, deterministic stereo foley and synth cues for the product film."""
import subprocess
import wave
import numpy as np
from tools_video import ffmpeg, ROOT

RATE=48000
TAU=2*np.pi

def build(path,landings):
    raw=subprocess.check_output([ffmpeg(),'-v','error','-i',str(ROOT/'Reveal Mode.mp3'),
        '-f','f32le','-ac','2','-ar',str(RATE),'-'])
    music=np.frombuffer(raw,dtype='<f4').reshape(-1,2)[:2840*800]
    effects=np.zeros_like(music)
    rnd=np.random.default_rng(416)

    def add(at,s,pan=0.):
        pos=int(at*RATE)
        n=min(len(s),len(music)-pos)
        a=np.clip(np.asarray(pan)*.65,-1,1)
        effects[pos:pos+n,0]+=s[:n]*np.sqrt(1-a)
        effects[pos:pos+n,1]+=s[:n]*np.sqrt(1+a)

    def length(sec):
        return np.arange(round(sec*RATE))/RATE

    def air(peak,span,gain,pan,high=1700):
        x=length(span)
        u=x/span
        noise=rnd.normal(size=len(x))
        f=np.fft.rfftfreq(len(x),1/RATE)
        # Bandpass the rush. Centre travels across the stereo image.
        mag=np.minimum(f/150,1)*np.exp(-f/high)
        s=np.fft.irfft(np.fft.rfft(noise)*mag,n=len(x))
        s*=gain/np.std(s)*np.sin(np.pi*u)**3
        add(peak-span*.5,s,(2*u-1)*pan*1.43)

    def note(at,freq,gain,duration,pan=0.):
        x=length(duration)
        s=np.sin(TAU*x*freq)+.26*np.sin(TAU*x*freq*2.005)*np.exp(-x*14)
        s+=.14*np.sin(TAU*x*freq*3.01)*np.exp(-x*25)
        s*=gain*(1-np.exp(-1150*x))*np.exp(-6*x/duration)
        add(at,s,pan)
        add(at+.14,s*.14,-pan)

    def click(at,pan,gain):
        x=length(.061)
        s=rnd.normal(size=len(x))*.42+np.sin(TAU*rnd.uniform(780,1450)*x)
        add(at,s*np.exp(-x*148)*gain,pan)

    def impact(at,gain):
        x=length(.68)
        s=np.sin(TAU*(53*x+4.2*(1-np.exp(-x*26))))
        add(at,gain*s*np.exp(-x*9))

    for at,span,level,pan in [
        (.55,.98,.014,-1),(4.43,.86,.039,1),(4.83,.43,.018,-1),(6.55,.46,.026,1),
        (8.89,.83,.034,-1),(11.14,.59,.03,1),(13.29,.8,.033,-1),
        (14.88,1.12,.017,-1),(15.91,1.21,.019,1),(17.84,.52,.022,-1),
        (21.14,.58,.025,-1),(23.69,.49,.016,1),(26.55,.75,.037,1),
        (31.03,.59,.035,-1),(31.84,.46,.015,1),(35.39,.88,.031,1),(39.18,.52,.019,1),
        (42.02,1.2,.034,-1),(44.22,.87,.018,1)]:
        air(at,span,level,pan)

    for at in (4.52,8.95,13.38,17.81,21.13,26.67,31.10,35.53,42.16,44.37):
        impact(at,.121)
    for i in range(12):
        click(.65+i*.22, .44-i*.058,.027)
    for at,pan in landings:
        click(at,pan,rnd.uniform(.014,.045))
    for i in range(4):
        click(27.65+i*.35,.52,.054)
    for i in range(16):
        click(36.6+.125*i,-.49+i*.028,.067)
    for at,pan in [(6.65,.4),(21.65,.46),(22.67,.35),(23.72,.5),(25.59,.5),(31.66,-.33),(32.22,.45)]:
        click(at,pan,.095)
    for at,f,gain,dur,pan in [
        (3.13,880,.066,.7,.35),(3.265,1174.66,.059,.9,.32),
        (9.05,293.66,.07,1.18,-.38),(9.51,440,.065,.87,.11),
        (16.62,587.33,.066,.6,-.47),(17.91,698.46,.055,.6,.44),
        (22.67,440,.06,.38,.47),(28.89,880,.093,.88,-.15),
        (29.03,1174.66,.078,1.,.27),
        (39.46,880,.079,.75,.33),(39.6,1174.66,.072,.88,-.2),
        (44.37,293.66,.1,2.25,-.15),(44.4,440,.08,2.26,.19),
        (44.52,880,.041,1.78,.36)]:
        note(at,f,gain,dur,pan)
    # Make space for the mail arrivals and the agent response.
    mix=music*.86
    for at,span,depth in [(16.7,1.69,.65),(39.45,.66,.46)]:
        end=int(at*RATE)
        n=int(span*RATE)
        segment=mix[end-n:end]
        kernel=np.hanning(91)
        u=np.linspace(0,1,n)
        fade=np.minimum(np.sin(u*np.pi*.5)**2,(1-u)*21)*depth
        for ch in range(2):
            dry=segment[:,ch]
            soft=np.convolve(dry,kernel/kernel.sum(),'same')
            dry+=fade*(soft*.59-dry)
    mix+=effects*1.24
    if not np.isfinite(mix).all() or len(mix)!=2840*800:
        raise ValueError('Invalid sample or unexpected duration in soundtrack')
    mix*=min(1.,.888/abs(mix).max())
    print(f'Mix {len(mix)/RATE:.3f}s, peak {20*np.log10(abs(mix).max()):.1f} dBFS')
    with wave.open(str(path),'wb') as audio:
        audio.setparams((2,2,RATE,0,'NONE','not compressed'))
        audio.writeframes((mix*32767).astype('<i2').tobytes())
