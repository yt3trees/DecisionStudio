"""Render the Japanese walkthrough with the captured demo and the Prism brand outro."""
from pathlib import Path
from PIL import Image,ImageDraw,ImageFont
import csv,math,subprocess,sys,functools,time
import moderngl as gl
V=Path(__file__).resolve().parent
D=V/'output/guide'
W,H=1920,1080
FPS=30
T=179.5735
chap=[(0,'問い合わせの振り分け'),(8.8,'サンプルを試す'),(26.4,'判定フローを読む'),(46.2,'設問を編集する'),(63.8,'振り分け条件を決める'),(81.4,'テストで確かめる'),(99,'AI に変更を依頼する'),(121,'パイプラインを組む'),(140.8,'一括実行と出力'),(160.6,'運用と共有'),(174,'Decision Studio')]
# start, screen, crop centre and width (640 grid), pointer, caption
full=(320,180,640)
shots=[]
def q(t,n,cam,pos,cap):
    shots.append((t,n,cam,pos,cap))
q(0,'title',full,None,'')
q(5.5,'type0',full,None,'問い合わせを「即時通知」「要確認」「自動返信」に振り分けます')
q(8.8,'type0',(129,83,294),(62,130),'「Sample」→「customer-ops」から「問い合わせ振り分け」を選択')
q(13.2,'type0',(296,283,376),(154,295),'「試す」の入力欄に、問い合わせを入力します')
q(16.5,'type4',(296,283,376),(340,303),'「同じ請求書の代金が二重に引き落とされました」')
q(19.8,'type4',(295,287,368),(205,347),'「判定を実行」をクリック。Mock の判定値は模擬データです')
q(22,'result',(379,148,520),(426,133),'結果は「担当者に即時通知」。右側で判定値を確認できます')
q(26.4,'result',(297,153,364),(160,166),'フローを左から右へ。まず、入力した文章を確認します')
q(30.8,'result',(253,151,239),(249,128),'中央の設問で、引き継ぎの要否・担当チーム・緊急度を判定')
q(35.2,'result',(362,152,256),(332,164),'引き継ぎの判定値は 88%。しきい値の 75% を超えています')
q(39.6,'result',(445,154,300),(408,134),'上から順に条件を調べ、最初に一致したルートへ進みます')
q(44,'result',(240,60,318),(163,42),'「編集」を開いて、設問の書き方を見てみましょう')
q(46.2,'editor',(292,200,452),(212,245),'STEP 2 までスクロールして、設問を編集します')
q(48.4,'q0',(294,143,358),(351,123),'boolean では「はい／いいえ」で答えられる質問を書きます')
q(52.8,'edit2',(294,144,358),(208,155),'「はい」と「いいえ」、それぞれの判断基準も書いておきます')
q(56.1,'q1',(294,171,365),(167,192),'choice には、請求・技術・アカウントなどの選択肢を設定')
q(60.5,'q2',(295,169,368),(183,179),'score では、緊急度を低い順に 3 段階で定義します')
q(63.8,'route',(295,160,365),(353,132),'STEP 3 の各ルートで、分岐に使う条件を選びます')
q(68.2,'gate',(301,134,365),(245,83),'「試す」で TC-03 を選択。このテストの固定値は 67% です')
q(72.6,'gate',(360,126,348),(386,62),'75% 以上で即時通知。60% 以上、75% 未満は「要確認」です')
q(77,'failgate',(298,141,367),(191,77),'しきい値を 65% に下げると、67% のケースも即時通知に')
q(81.4,'failgate',(326,128,555),(536,13),'「テストを実行」で、ほかのケースへの影響も確認します')
q(83.6,'fail',(295,100,368),(194,41),'「テスト」を開くと、4 件のうち 1 件が FAIL')
q(86.9,'faillist',(294,265,363),(404,290),'TC-03 の期待は「要確認」。実際は「担当者に即時通知」です')
q(91.3,'failgate',(295,109,360),(391,77),'「試す」タブの「戻す」を押して、保存済みの 75% に復元')
q(94.6,'pass',(295,103,362),(158,127),'もう一度テスト。4 件すべてが期待どおりになりました')
q(99,'pass',(512,59,270),(616,13),'画面右上の「AI」または Ctrl + J でチャットを開きます')
q(102.3,'chat',(514,277,272),(498,319),'変更したい内容を、普段の言葉で入力します')
q(104.5,'ask',(516,289,258),(624,345),'「返金の依頼を、すぐに担当者に引き継ぐ条件に加えてください」')
q(108.9,'reply',(519,119,254),(546,175),'提案が届いたら「差分を見て反映」をクリック')
q(112.2,'diff',(320,180,257),(392,238),'緑の行が変更後の内容です。確認して「エディターに反映」')
q(116.6,'applied',(378,83,524),(537,13),'テスト後に保存。設問の変更は Live でも精度を確かめます')
q(121,'pipe',full,(86,32),'「パイプライン」に切り替え、作成済みの一括振り分けを開きます')
q(124.3,'input',(507,143,290),(553,169),'STEP 1　入力はフォルダを選び、対象を *.txt に絞ります')
q(128.7,'preprocess',(507,176,285),(460,130),'STEP 2　今回は前処理を使わず、本文をそのまま渡します')
q(133.1,'decision',(508,166,280),(549,144),'STEP 3　判定プロファイルに「問い合わせ振り分け」を指定')
q(137.5,'post',(507,157,288),(565,161),'STEP 4　今回は結果だけを記録し、通知や返信は送りません')
q(140.8,'preview',(294,287,379),(156,319),'入力プレビューで、対象のメールが 4 件あることを確認')
q(144.1,'post',(470,62,292),(470,14),'Mock を選び、「実行」をクリックします')
q(146.3,'batch',(372,151,534),(527,99),'4 件の判定が完了。即時通知が 2 件、要確認と自動返信が各 1 件')
q(150.7,'batch',(507,83,284),(562,65),'判定結果の「CSV」から、一覧を保存します')
q(154,'csv',full,None,'CSV を開くと、ファイルごとに判定値と振り分け先を確認できます')
q(160.6,'schedule',(258,104,224),(217,151),'「定期実行」で起動中の実行を有効にし、間隔を分単位で設定')
q(165,'portable',(320,132,356),(242,122),'同僚に渡すときは「ポータブル版を書き出す」を選びます')
q(169.4,'mcp',(319,121,395),(225,100),'「MCP / CLI 連携」から、AI エージェント用の設定も確認できます')
q(172.2,'result',full,None,'まずは Mock で試しましょう')
q(174,'end',full,None,'')

@functools.lru_cache(None)
def font(size,latin=False):
    return ImageFont.truetype('C:/Windows/Fonts/'+('segoeuib.ttf' if latin else 'meiryob.ttc'),size)
white='#f5f9ff'
blue='#78d8ff'
def label(d,x,y,s,size,color=white,anchor='lm',latin=False):
    f=font(size,latin)
    d.text((x,y),s,font=f,fill=color,anchor=anchor)
def graphics():
    subprocess.run(['ffmpeg','-loglevel','error','-ss','49.5','-i',V/'Decision-Studio-Prism.mp4','-vf','crop=420:420:750:180','-frames:v','1','-y',D/'mark.png'],check=True)
    a=Image.new('RGBA',(W,H));d=ImageDraw.Draw(a)
    icon=Image.open(D/'mark.png').convert('RGBA')
    mask=Image.new('L',icon.size)
    ImageDraw.Draw(mask).rounded_rectangle((70,73,349,353),67,fill=255)
    icon.putalpha(mask)
    a.alpha_composite(icon,(750,74))
    label(d,960,530,'Decision Studio',112,white,'mm',True)
    label(d,960,681,'3 分でわかる  問い合わせの振り分け',58,white,'mm')
    for x,txt,c in [(636,'即時通知','#ff8d8b'),(960,'要確認','#ffce63'),(1284,'自動返信','#61e1b1')]:
        d.rounded_rectangle((x-136,801,x+136,887),43,fill='#102138',outline=c,width=2)
        label(d,x,846,txt,36,c,'mm')
    a.save(D/'title.png')
    a=Image.new('RGB',(W,H),'#111b2c');d=ImageDraw.Draw(a)
    label(d,115,126,'results.csv',63,white,'lm',True)
    label(d,1800,126,'判定結果  /  主要列を抜粋',36,blue,'rm')
    xs=[120,480,925,1345]
    for x,s in zip(xs,['fileName','needsEscalation','urgency','routeLabel']):label(d,x,285,s,39,blue,'lm',True)
    for i,row in enumerate(csv.DictReader((D/'results.csv').open(encoding='utf-8-sig'))):
        y=420+143*i
        c={'auto':'#61e1b1','review':'#ffce63','escalate':'#ff8d8b'}[row['route']]
        d.rounded_rectangle((82,y-62,1838,y+62),18,'#1a2940')
        for x,s in zip(xs,['fileName','needsEscalation','urgency','routeLabel']):
            label(d,x,y,row[s],45,c if x==1345 else white,latin=x!=1345)
    a.save(D/'csv.png')
graphics()
ctx=gl.create_standalone_context()
fb=ctx.simple_framebuffer((W,H));fb.use()
prog=ctx.program(vertex_shader="""#version 330
void main(){vec2 p=vec2((gl_VertexID<<1)&2,gl_VertexID&2);gl_Position=vec4(2.*p-1.,0.,1.);}""",fragment_shader="""#version 330
out vec4 frag;
uniform sampler2D screen, overlay, arrow;
uniform vec3 cam;uniform vec4 focus;
uniform vec2 mouse;
uniform float t,age,click,fade;
uniform int intro;
float rect(vec2 p, vec2 b,float r){vec2 d=abs(p)-b+r;return min(max(d.x,d.y),0.)+length(max(d,0.))-r;}
void main(){
 vec2 p=gl_FragCoord.xy,uv=p/vec2(1920,1080),c=p-vec2(960,515);
 vec3 ice=vec3(.31,.78,1.);
 float g=exp(-3.*length((uv-vec2(.17+.1*sin(t*.37),.24))*vec2(1.,.7)));
 vec3 col=vec3(.022,.046,.095)+vec3(.035,.155,.32)*g;
 col+=vec3(.045,.072,.18)*exp(-3.*length(uv-vec2(.93,.9)));
 vec2 grid=abs(mod(p,48.)-24.);
 col+=.021*step(min(grid.x,grid.y),.6);
 if(intro==1){
   vec2 z=(uv-.5)*(1.05-.05*smoothstep(0.,2.3,t))+.5;
   float r=length(c*vec2(.85,1.));
   col+=vec3(.03,.13,.39)*exp(-r*.0025);
   col+=ice*.10*exp(-abs(r-mod(170.*t,930.))*.025);
   vec4 a=texture(screen,z);
   col=mix(col,a.rgb,a.a*smoothstep((uv.y-.3)*1.6,(uv.y-.3)*1.6+.52,t));
 }else{
   float sdf=rect(c,vec2(756.,425.25),20.);
   vec2 at=cam.xy+c*cam.z/1512.;
   vec3 ui=texture(screen,at/vec2(640,360)).rgb;
   col=mix(col,ui,1.-smoothstep(-.8,.8,sdf));
   col+=ice*.42*(1.-smoothstep(.5,1.9,abs(sdf)));
   if(focus.z>0. && sdf<0.){
      float e=rect((at-focus.xy)*1512./cam.z,focus.zw*756./cam.z,12.);
      float a=smoothstep(.25,.8,age);
      col*=1.-.19*smoothstep(0.,20.,e)*a;
      col=mix(col,ice,.83*a*(1.-smoothstep(1.,2.6,abs(e))));
   }
   vec2 m=(mouse-cam.xy)*1512./cam.z;
   vec2 d=c-m;
   float r=length(d);
   if(sdf<0.){
     col+=ice*.13*exp(-r*r/2100.);
     col=mix(col,ice,(1.-smoothstep(1.,3.,abs(r-16.-click*65.)))*(1.-smoothstep(0.,.55,click)));
     vec4 a=texture(arrow,(d+vec2(10.,10.))/80.);
     col=mix(col,a.rgb,a.a);
   }
   vec4 a=texture(overlay,uv);
   col=mix(col,a.rgb,a.a*(p.y>950.?smoothstep(0.,.18,age):1.));
   if(p.y<6.)col=mix(vec3(.12,.19,.3),ice,step(p.x,t*1920./174.));
 }
 frag=vec4(col*fade,1.);
}""")
vao=ctx.vertex_array(prog,[])
def tex(a,mip=False):
    r=ctx.texture(a.size,4,a.convert('RGBA').tobytes())
    r.repeat_x=r.repeat_y=False
    if mip:r.build_mipmaps()
    return r
for i,name in enumerate(['screen','overlay','arrow']):prog[name]=i
a=Image.new('RGBA',(240,240))
ImageDraw.Draw(a).polygon([(30,30),(39,167),(72,139),(100,196),(128,182),(100,126),(146,122)],fill=white,outline='#071328',width=8)
arrow=tex(a.resize((80,80),Image.Resampling.LANCZOS));arrow.use(2)
def hud(t,cap):
    a=Image.new('RGBA',(W,H));d=ImageDraw.Draw(a)
    j=max(i for i,(st,_) in enumerate(chap) if st<=t)
    label(d,207,45,'Decision Studio',36,white,'lm',True)
    d.line((507,30,507,62),'#537398',2)
    label(d,545,46,f'{j:02}   /   09' if j else 'GUIDE',27,blue,'lm',True)
    label(d,708,48,chap[j][1],34)
    tag='AI チャットの提案例' if j==6 else '操作ガイド   /   Mock' if j!=9 else '操作ガイド'
    label(d,1711,46,tag,26,blue,'rm')
    size=44
    while d.textlength(cap,font=font(size))>1790:size-=1
    label(d,960,1006,cap,size,white,'mm')
    return tex(a)
def smooth(x):
    x=min(1,max(0,x));return x*x*(3-2*x)
def mix(a,b,x):return tuple(u+(v-u)*x for u,v in zip(a,b))
def clip(cam):
    x,y,w=cam;h=w*9/16
    return max(w/2,min(640-w/2,x)),max(h/2,min(360-h/2,y)),w
last=plate=bar=None
def frame(t):
    global last,plate,bar
    i=max(k for k,s in enumerate(shots) if s[0]<=t)
    start,n,cam,pos,cap=shots[i]
    age=t-start
    prev=shots[max(0,i-1)]
    if n=='type0':n='type'+str(min(4,max(0,int((age-.2)*1.6))))
    if n=='q0' and age>1.35:n='edit'+str(min(2,int((age-1.35)*1.25)))
    if last!=(i,n):
        if plate:plate.release();bar.release()
        plate=tex(Image.open(D/(n+'.png')),True)
        bar=hud(start,cap)
        plate.use(0);bar.use(1);arrow.use(2)
        last=i,n
    cam=clip(cam)
    if prev[1]==n and i!=3:cam=mix(clip(prev[2]),cam,smooth(age/.85))
    elif n not in ('csv','title'):cam=clip((*cam[:2],min(640,cam[2]*(1+.055*(1-smooth(age/.8))))))
    if pos:
        x,y,w=cam
        src=prev[3] or (x+.2*w,y+.1*w)
        if abs(src[0]-x)>.46*w or abs(src[1]-y)>.245*w:src=(x-.17*w,y+.15*w)
        pos=mix(src,pos,smooth((age-.14)/.84))
    remaining=shots[i+1][0]-t
    click=age-1.03
    if i in (2,5,11,19,21,24,26,28,29,30,38,40):
        click=.52-remaining
    elif i not in (3,13,18,22,27,32,33,34,35,36):click=2.
    paths={8:(239,207),10:(425,207),14:(391,153),15:(170,156),16:(179,141),19:(380,62),23:(263,290),31:(585,13),33:(504,198),36:(554,193),39:(601,99),42:(271,154)}
    if i in paths:pos=mix(pos,paths[i],smooth((age-1.55)/1.12))
    if i==19:pos=mix((386,62),(380,62),smooth((age-3.12)/.87))
    if i==31 and age>2.7:click=age-3.1
    focus={2:(59,129,111,19),3:(297,294,336,90),6:(551,104,151,88),7:(160,160,60,64),8:(242,157,91,112),9:(326,157,65,58),10:(414,160,98,119),18:(243,83,34,17),19:(392,62,151,18),20:(415,163,97,36),23:(296,289,331,32),25:(194,126,132,78),30:(320,188,199,21),33:(531,175,199,67),35:(499,144,122,19),37:(197,286,124,26),39:(551,98,145,19),40:(562,65,25,18),42:(236,149,170,24)}.get(i,(0,0,0,0))
    for k,v in dict(cam=cam,focus=focus,mouse=pos or (-2000,-2000),intro=int(n=='title'),t=t,age=age,click=click if 0<click<.55 else 2.,fade=min(smooth(t/.4),smooth((5.5-t)/.35) if t<5.5 else smooth((t-5.5)/.35),smooth((174-t)/.36))).items():prog[k]=v
    vao.render(vertices=3)
    return fb.read(components=3)

if 'preview' in sys.argv:
    for k,(t,*_) in enumerate(shots[:-1]):
        a=Image.frombytes('RGB',(W,H),frame(t+1.4))
        a.save(D/f'view{k}.png')
    sys.exit()
meta=';FFMETADATA1\n'
for (st,name),(en,_) in zip(chap,chap[1:]+[(T,'')]):
    meta+=f'[CHAPTER]\nTIMEBASE=1/1000\nSTART={round(st*1000)}\nEND={round(en*1000)}\ntitle={name}\n'
(D/'chapters.txt').write_text(meta,'utf8')
out=V/'Decision-Studio-Guide-JA.mp4'
ff=['ffmpeg','-v','error','-y']
proc=subprocess.Popen(ff+['-f','rawvideo','-pix_fmt','rgb24','-s','1920x1080','-r','30','-i','-','-i',V/'Reveal Mode-3minute.mp3','-i',D/'chapters.txt','-map','0:v','-map','1:a','-map_chapters','2','-c:v','h264_nvenc','-preset','p5','-rc','vbr','-cq','15','-b:v','0','-pix_fmt','yuv420p','-colorspace','bt709','-color_primaries','bt709','-color_trc','bt709','-vf','scale=out_color_matrix=bt709','-c:a','aac','-b:a','256k','-movflags','+faststart',out],stdin=subprocess.PIPE)
start=time.time()
for f in range(174*FPS):
    proc.stdin.write(frame(f/FPS))
    if f%450==0:print(f//FPS,round(time.time()-start,1),flush=True)
end=subprocess.Popen(ff+['-ss','47.15','-i',V/'Decision-Studio-Prism.mp4','-vf','setpts=1.22*PTS,fps=30,fade=in:d=0.25,fade=out:st=5:d=0.56','-frames:v','167','-f','rawvideo','-pix_fmt','rgb24','-'],stdout=subprocess.PIPE)
while chunk:=end.stdout.read(1024*1024):proc.stdin.write(chunk)
proc.stdin.close()
assert end.wait()==proc.wait()==0
print(out,time.time()-start)
