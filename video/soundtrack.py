"""Local, deterministic stereo foley and synth cues for the product film."""
import subprocess
import wave
import numpy as np
from tools_video import ffmpeg, ROOT

RATE=48000
TAU=2*np.pi
# First transient of the final chord in Reveal Mode.mp3, before any edits.
FINAL_ATTACK_FRAME = round(44.402 * 60)

def extend_overview(music, flow):
    # Repeat two bars, blending the sustain just before the next kick.
    extra = flow.HOLD_FRAMES*(RATE//60)
    end = round((flow.seconds(32)-.048)*RATE)
    n = round(.096*RATE)
    a = np.linspace(0,np.pi/2,n)[:,None]
    bridge = music[end-n:end]*np.cos(a) + music[end-extra-n:end-extra]*np.sin(a)
    return np.concatenate((music[:end-n],bridge,music[end-extra:])).astype(music.dtype)

def tracks(flow=None):
    raw=subprocess.check_output([ffmpeg(),'-v','error','-i',str(ROOT/'Reveal Mode.mp3'),
        '-f','f32le','-ac','2','-ar',str(RATE),'-'])
    music=np.frombuffer(raw,dtype='<f4').reshape(-1,2)[:2840*800]
    if flow:
        music=extend_overview(music,flow)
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

    def paper(at,pan):
        # Short, uneven bands of fibre noise as a sheet slides over the flap.
        x=length(.29)
        noise=rnd.normal(size=len(x))
        s=np.convolve(noise,[.2,.45,.35,-.25,-.45,-.3],'same')
        env=np.sin(np.pi*x/.29)**2*(.65+.24*np.cos(172*x)+.11*np.sin(521*x))
        add(at-.145,s*env*.028,pan)

    return music, effects, air, note, click, impact, paper, rnd, length, add

def build(path,landings,*,refined=False,flow=None,sapphire=False):
    music, effects, air, note, click, impact, paper, rnd, length, add = tracks(flow)
    # Map picture cues only. The music, sound lengths and the exact landing
    # times supplied by the sorter are already on the output timeline.
    def cue(t):
        if not flow:
            return t
        return flow.retime(t) + (flow.HOLD if t >= flow.seconds(23.5) else 0)
    for at,span,level,pan in [
        (.55,.98,.014,-1),(4.43,.86,.039,1),(4.83,.43,.018,-1),(6.55,.46,.026,1),
        (8.89,.83,.034,-1),(11.14,.59,.03,1),(13.29,.8,.033,-1),
        (14.88,1.12,.017,-1),(15.91,1.21,.019,1),(17.84,.52,.022,-1),
        (21.14,.58,.025,-1),(23.69,.49,.016,1),(26.55,.75,.037,1),
        (31.03,.59,.035,-1),(31.84,.46,.015,1),(35.39,.88,.031,1),(39.18,.52,.019,1),
        (42.02,1.2,.034,-1),(44.22,.87,.018,1)]:
        air(cue(at),span,level,pan)

    for at in (4.52,8.95,13.38,17.81,21.13,26.67,31.10,35.53,42.16,44.37):
        impact(cue(at),.121)
    for i in range(12):
        click(.65+i*(.20 if refined else .22), .44-i*.058,.027)
    for at,pan in landings:
        click(at,pan,rnd.uniform(.014,.045))
    for i in range(4):
        click(cue(27.43+i*.338 if refined else 27.65+i*.35),.52,.054)
    for i in range(16):
        click(cue(36.6+.125*i),-.49+i*.028,.067)
    for at,pan in [(6.65,.4),(21.65,.46),(22.67,.35),(23.72,.5),(25.59,.5),(31.66,-.33),(32.22,.45)]:
        click(cue(at),pan,.095)
    for at,f,gain,dur,pan in [
        (3.13,880,.066,.7,.35),(3.265,1174.66,.059,.9,.32),
        (9.05,293.66,.07,1.18,-.38),(9.51,440,.065,.87,.11),
        (16.62,587.33,.066,.6,-.47),(17.91,698.46,.055,.6,.44),
        (22.67,440,.06,.38,.47),(28.89,880,.093,.88,-.15),
        (29.03,1174.66,.078,1.,.27),
        (39.46,880,.079,.75,.33),(39.6,1174.66,.072,.88,-.2),
        (44.37,293.66,.1,2.25,-.15),(44.4,440,.08,2.26,.19),
        (44.52,880,.041,1.78,.36)]:
        note(cue(at),f,gain,dur,pan)
    if refined:
        for at,pan in [(4.64,.47),(6.57,.52),(31.66,-.41)]:
            paper(cue(at),pan)
        for at,span,level,pan in [(2.98,.43,.012,.5),(12.63,1.09,.019,1),
                                  (18.26,.67,.019,.28),(28.59,.55,.023,-.66),
                                  (32.93,.62,.014,.51),(42.82,.96,.021,.6)]:
            if flow and at == 12.63:
                continue
            air(cue(at),span,level,pan,2450)
        for at,pan in [(4.33,.48),(9.72,-.51),(12.73,.48),(28.79,.61),
                       (32.43,-.45),(33.53,.44),(43.24,-.22),(43.36,.22)]:
            if flow and at == 12.73:
                continue
            click(cue(at),pan,.082)
        for i,f in enumerate((440.,587.33,698.46,880.)):
            note(cue(27.43+i*.338),f,.038,.48,.48)
        # Repeat the same two-note cue as the urgent letter returns.
        for at,pan in [(6.77,.48),(18.4,.63)]:
            note(cue(at),880,.051,.62,pan)
            note(cue(at)+.135,1174.66,.043,.76,pan)
        impact(cue(28.81),.086)
        impact(cue(43.38),.105)
    if flow:
        flow.sound(air,note,click,impact)
    if sapphire:
        # Short glass transients, with slightly inharmonic overtones. Echo
        # the same three pitches when the cover and four rings reassemble.
        def glass(at,freq,pan):
            x=length(.94)
            tone=sum(a*np.sin(TAU*freq*r*x)*np.exp(-d*x)
                     for a,r,d in ((1,1,7),(.25,2.72,14),(.14,4.13,19)))
            tone*=.061*(1-np.exp(-2100*x))
            add(at,tone,pan)
            add(at+.121,tone*.17,-pan)
        for start,pan in [(9.43,-.52),(cue(42.98),0)]:
            air(start-.19,.79,.019,pan-.4,3100)
            for i,freq in enumerate((587.33,880,1174.66)):
                glass(start+.132*i,freq,pan+.19*i)
                click(start+.132*i,pan+.19*i,.063)
            impact(start+.28,.115)
        for i in range(3):
            at=cue(18.28+.14*i)
            air(at,.46,.011,.64*(i-1),2350)
            click(at+.11,.69*(i-1),.048)
        paper(5.03,.37)
        air(3.94,.81,.017,-.8,1200)
        # Make room for the two logo assemblies and the final resolving chord.
        x=length(len(music)/RATE)
        for at,span in [(9.44,.63),(cue(43.07),.67),(cue(44.38),.39)]:
            music=music*(1-.22*np.exp(-((x-at)/span)**2))[:,None]
    # Keep the music at a fixed gain throughout, including under sound effects.
    mix=music*.86+effects*1.24
    frames=2840+(flow.HOLD_FRAMES if flow else 0)
    if not np.isfinite(mix).all() or len(mix)!=frames*800:
        raise ValueError('Invalid sample or unexpected duration in soundtrack')
    mix*=min(1.,.888/abs(mix).max())
    print(f'Mix {len(mix)/RATE:.3f}s, peak {20*np.log10(abs(mix).max()):.1f} dBFS')
    with wave.open(str(path),'wb') as audio:
        audio.setparams((2,2,RATE,0,'NONE','not compressed'))
        audio.writeframes((mix*32767).astype('<i2').tobytes())
