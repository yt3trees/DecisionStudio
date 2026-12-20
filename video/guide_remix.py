"""Decision Studio: Japanese guide, beat-synchronised 60 fps edition.

From video/ on Windows, with the Prism logo, letter, routes and resolve plates
already rendered, the local Debug Web build, Edge, FFmpeg and NVENC available:

    python guide_capture.py --remix
    .venv/Scripts/python.exe guide_remix.py --proofs
    .venv/Scripts/python.exe guide_remix.py

The first command uses Playwright and a separate copy of the sample files.
The output/guide-remix directory contains the captures, proofs and intermediates.
Use --finish-only to remix the audio and mux both MP4s from picture.mp4.
All timing is in beats on the original Reveal Mode-3minute.mp3 timeline.
"""
import argparse
import csv
import math
import subprocess
import time
from functools import lru_cache
from pathlib import Path

import moderngl as gl
import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent
D = ROOT/'output/guide-remix'
PLATES = ROOT/'output/prism-plates'
FRAMES = 10774
FPS = 60
FINAL_HIT = 316  # Last bass attack at 175.16 s, followed by the chord tail.
# Bass attacks measured in Reveal Mode-3minute. The track speeds up slightly.
BEATS = [(0,.156),(4,2.38),(12,6.84),(20,11.30),(36,20.19),(52,29.08),
         (68,37.96),(84,46.85),(100,55.73),(116,64.62),(132,73.50),
         (148,82.37),(164,91.24),(180,100.09),(196,108.94),(212,117.78),
         (228,126.62),(244,135.45),(260,144.28),(276,153.10),(292,161.93),
         (308,170.74),(316,175.16),(324,179.57)]
def seconds(b):
    return float(np.interp(b,*zip(*BEATS)))

W = 'f6faff'
C = '58eaff'
B = '87adff'
M = '54f5be'
P = 'c6a4ff'
R = 'ff7389'
Y = 'ffcf62'
DIM = 'adc2df'
ROUTES = [(R,'即時通知'),(Y,'要確認'),(M,'自動返信')]
CH = [(0,'問い合わせを振り分ける'), (16,'プロファイルとパイプライン'), (40,'サンプルで試す'),
      (64,'判定の仕組み'),(84,'設問とルートを編集する'),(120,'しきい値とテスト'),
      (172,'AI に変更を依頼する'),(208,'パイプラインを組む'),(254,'一括判定と CSV 出力'),
      (288,'運用と共有'),(308,'まずは Mock で試す')]
# One rail for each task. Its active node points to the detail view.
RAILS = {
 'try': [('選択','振り分けルール'),('入力','二重請求のメール'),('判定','引き継ぎの必要性'),('結果','担当者に即時通知')],
 'rule':[('入力','メール本文'),('設問','何を判断する？'),('条件','何％で通知する？'),('ルート','どこに回す？')],
 'edit':[('はい／いいえ','引き継ぎは必要？'),('選択肢','どのチーム？'),('段階評価','どれくらい急ぐ？'),('ルート','振り分け先を決定')],
 'test':[('テスト用の入力','権限変更の依頼'),('固定の判定値','67%'),('しきい値','75% から 65% へ'),('テスト結果','期待と比較')],
 'ai':[('依頼','返金の条件を追加'),('提案','変更案を受け取る'),('確認','差分を読む'),('反映','テストして保存')],
 'pipe':[('入力','フォルダから読む'),('前処理','本文をそのまま渡す'),('判定','プロファイルを使う'),('後続処理','今回は記録のみ')],
 'batch':[('プレビュー','対象は 4 通'),('一括実行','Mock で判定'),('結果','3 つのルート'),('書き出し','CSV で保存')],
 'ops':[('定期実行','時間を決めて動かす'),('ポータブル版','同僚に渡す'),('MCP / CLI','外部から呼び出す')]
}
# beat, plate, diagram, active node, camera on a 640 x 360 grid, focus box, click, caption
# | marks the phrase to accent.
CUTS = [
(40,'type0','try',0,(106,82,218),(59,128,109,18),(58,130),'Sample の customer-ops で|「問い合わせ振り分け」|を選びます'),
(48,'type0','try',1,(294,283,365),(296,295,335,88),None,'|「試す」|に二重請求のメールを入力します'),
(52,'type4','try',2,(245,318,257),(156,351,51,15),(157,351),'|Mock| なら AI を呼ばずに試せます。判定を実行'),
(56,'result','try',3,(546,109,191),(550,105,151,85),None,'判定値は |88%|。このメールは|「担当者に即時通知」|に決まりました'),
(76,'result','rule',2,(297,158,368),(326,160,61,50),None,'画面でも、|入力からルートまで|を左から右へたどれます'),
(84,'editor','rule',1,(251,68,278),(163,42,34,16),None,'|「編集」|タブの STEP 2 で設問を設定します'),
(88,'q0','edit',0,(295,143,357),(376,128,156,34),None,'|引き継ぎは必要？|　はい／いいえで答える設問です'),
(100,'q1','edit',1,(295,157,352),(294,164,318,73),None,'|担当チーム|は、請求・技術・アカウントなどの選択肢から選びます'),
(106,'q2','edit',2,(295,154,352),(294,155,318,62),None,'|緊急度|は、低い順に 3 段階で定義します'),
(112,'route','edit',3,(294,132,356),(377,135,163,21),None,'STEP 3 で|振り分け条件|を設定。上から最初に合うルートを使います'),
(120,'gate','test',0,(299,128,358),(244,83,35,16),None,'「試す」で |TC-03| を選択。権限変更の依頼は「要確認」です'),
(124,'gate','test',1,(300,154,235),(242,131,89,34),None,'判定値は |67%|。通知の基準だけ変えます'),
(140,'failgate','test',2,(300,119,357),(190,77,86,16),None,'スライダーで|しきい値|を 65% に変更します'),
(144,'failgate','test',3,(525,56,198),(543,13,52,18),(535,13),'|テストを実行|して、想定どおりかを確認します'),
(148,'fail','test',3,(235,105,241),(195,130,126,62),None,'|4 件中 1 件が不合格|。どのケース？'),
(152,'faillist','test',3,(295,276,358),(296,296,334,44),None,'|TC-03| は「要確認」のはずが「即時通知」に'),
(156,'failgate','test',2,(332,65,245),(390,77,20,16),(390,77),'「試す」の|「戻す」|で、保存済みの 75% に戻します'),
(161,'passgate','test',2,(415,83,348),(543,13,52,18),(536,13),'同じ 4 件で|もう一度テスト|します'),
(164,'pass','test',3,(230,110,217),(195,130,126,62),None,'|全件合格！|　4 件とも期待したルートに戻りました'),
(172,'pass','ai',0,(553,54,184),(617,13,28,18),(615,13),'条件の変更は AI にも頼めます。右上の|「AI」|か |Ctrl + J| で開きます'),
(178,'ask','ai',0,(535,309,218),(544,332,184,44),(624,344),'|「返金の依頼を、すぐに担当者に引き継ぐ条件に加えてください」'),
(186,'reply','ai',1,(538,132,213),(544,175,174,20),(545,175),'提案が届いたら|「差分を見て反映」|で内容を確認します'),
(192,'diff','ai',2,(320,181,251),(320,193,202,10),(396,238),'|緑の行|に返金の条件が加わりました。確認してエディターに反映します'),
(200,'applied','ai',3,(519,60,229),(559,13,83,19),(584,13),'テストして|保存|。実際の AI の判定精度は |Live| でも確かめましょう'),
(220,'pipe','pipe',-1,(235,140,470),(275,159,118,205),None,'|「パイプライン」|で、作成済みの一括振り分けを開きます'),
(226,'input','pipe',0,(532,158,222),(532,169,190,57),None,'入力元は|フォルダ|。対象を |*.txt| に絞ります'),
(234,'preprocess','pipe',1,(531,158,225),(532,158,189,107),None,'前処理はオフ。|メール本文をそのまま|判定に渡します'),
(240,'decision','pipe',2,(530,164,222),(499,144,124,18),None,'ここで、先ほどの|「問い合わせ振り分け」|プロファイルを選びます'),
(248,'post','pipe',3,(531,161,220),(531,148,190,60),None,'今回は|記録のみ|。通知や返信は送信しません'),
(254,'preview','batch',0,(251,298,268),(202,301,139,57),None,'|入力プレビュー|を開き、対象が 4 通あることを確認します'),
(260,'post','batch',1,(463,54,194),(446,13,100,19),(467,13),'|Mock| を選んで「実行」'),
(264,'batch','batch',2,(493,126,292),(551,98,149,17),None,'|4 通の判定が完了！|　即時通知が 2 通、要確認と自動返信が 1 通ずつ'),
(272,'batch','batch',3,(551,64,175),(562,65,24,16),(561,65),'判定結果の|「CSV」|から一覧を保存します'),
(288,'schedule','ops',0,(320,153,361),(320,141,338,41),None,'|定期実行|では、アプリの起動中に何分おきに動かすかを設定できます'),
(296,'portable','ops',1,(320,123,351),(320,186,306,58),None,'同僚には、使うプロファイルも含めて|ポータブル版|で渡せます'),
(302,'mcp','ops',2,(315,102,349),(241,109,181,19),None,'|MCP / CLI 連携|で、外部から呼び出す方法を確認できます'),
]
ENDS = sorted([row[0] for row in CUTS]+[64,84,128,208,276,308])
KEYS = 'type0 key0 key1 type1 key2 key3 key4 type2 key5 key6 type3 key7 key8 type4'.split()

def clamp(x):
    return max(0.,min(1.,x))

def smooth(x):
    u=clamp(x)
    return u*u*(3-2*u)

def ease(x):
    return 1-(1-clamp(x))**4

@lru_cache(None)
def rgb(c):
    return tuple(v/255 for v in bytes.fromhex(c))

@lru_cache(None)
def font(size,face):
    return ImageFont.truetype('C:/Windows/Fonts/'+{
        'h':'NotoSansJP-Black.otf','b':'NotoSansJP-Bold.otf','m':'NotoSansJP-Medium.otf',
        'en':'segoeuib.ttf','num':'seguibl.ttf','mono':'consolab.ttf'}[face],size)

VERT = """#version 330
uniform vec4 box;
uniform float rot;
out vec2 uv;
void main(){
 uv=vec2(gl_VertexID&1,gl_VertexID>>1);
 vec2 p=(uv-.5)*box.zw;
 p=mat2(cos(rot),sin(rot),-sin(rot),cos(rot))*p+box.xy;
 gl_Position=vec4(p/vec2(960,540)-1.,0.,1.);
}"""
FRAG = """#version 330
in vec2 uv;
out vec4 frag;
uniform int mode;
uniform sampler2D img;
uniform vec4 box, tint, crop, focus, params;
uniform vec4 clock;
uniform vec3 accent;
float sd(vec2 p,vec2 h,float r){
 vec2 v=abs(p)-h+r;
 return length(max(v,0.))+min(max(v.x,v.y),0.)-r;
}
float hash(vec2 p){return fract(52.982*fract(dot(p,vec2(.06711056,.00583715))));}
void main(){
 vec2 p=(uv-.5)*box.zw;
 float t=clock.x,kick=clock.y,hero=clock.z;
 if(mode==0){
   vec2 q=uv;
   vec3 col=vec3(.013,.027,.079);
   vec2 v=q-vec2(.74+.16*sin(t*.7),.44+.26*cos(t*.8));
   col+=vec3(.028,.115,.34)*exp(-4.*dot(v,v))*(.68+.26*hero+.12*kick);
   col+=vec3(.07,.044,.22)*exp(-4.*length(q-vec2(.08,.91)));
   col+=accent*.105*exp(-4.5*length(q-vec2(.03,.25+.16*sin(t))));
   vec2 g=abs(mod(p+vec2(6.*t,0.),48.)-24.);
   col+=vec3(.18,.37,.6)*(1.-smoothstep(0.,1.5,length(g)))*.32;
   for(int i=0;i<9;i++){
     float j=float(i);
     float y=q.y-.5-.41*cos(q.x*3.7+t*.45+j*.052)-.12*sin(q.x*7.-t*.83+j*.13)-j*.015;
     float ray=exp(-abs(y)*300.)+.34*exp(-abs(y)*37.);
     float a=fract(.45*t-q.x*.86+j*.074);
     float highlight=pow(a,6.);
     // Feather each travelling highlight before its phase wraps behind the end title.
     highlight*=1.-clock.w*smoothstep(.91,1.,a);
     col+=mix(vec3(.08,.27,.97),accent,.44)*ray*(.028+.25*hero)*(.4+.9*highlight);
   }
   float row=floor(p.y/6.);
   float seed=hash(vec2(row,2.5));
   float u=fract(q.x-t*(.12+seed*.53)+seed*375.);
   float z=exp(-u*36.-abs(mod(p.y,6.)-3.)*1.8);
   col+=accent*z*step(.53,seed)*(.18+.5*hero+.18*kick);
   col*=1.-.34*smoothstep(.31,.72,length(q-.5));
   col+=(hash(gl_FragCoord.xy)-.5)*.011;
   frag=vec4(col,1.);return;
 }
 if(mode==1){frag=texture(img,uv)*tint;return;}
 if(mode==2){
   float r=params.x,stroke=params.y;
   float d=sd(p,box.zw*.5-2.,r);
   float a=stroke==0.?1.-smoothstep(-.7,.7,d):1.-smoothstep(stroke-.7,stroke+.7,abs(d+stroke));
   frag=vec4(tint.rgb,tint.a*a);return;
 }
 if(mode==3){
   float r=length((uv-.5)*2.);
   frag=vec4(tint.rgb,tint.a*max(0.,exp(-r*r*5.)-.007));return;
 }
 if(mode==4){
   float d=sd(p,box.zw*.5-2.,21.);
   vec2 at=crop.xy+p*crop.z/box.z;
   vec2 tc=at/vec2(640,360);
   vec3 col=texture(img,tc).rgb;
   col=col*vec3(.99,1.,1.025)+vec3(-.012,-.006,.015);
   if(focus.z>0.){
     float f=sd((at-focus.xy)*box.z/crop.z,focus.zw*.5*box.z/crop.z,11.);
     col*=1.-.33*smoothstep(1.,45.,f)*params.x;
     col+=accent*params.x*(.1*exp(-abs(f)*.064)+.035*step(f,0.));
     col=mix(col,accent,(1.-smoothstep(1.1,2.5,abs(f)))*params.x);
   }
   col+=accent*(.22+.67*params.y)*exp(-abs(d+1.4)*.72);
   frag=vec4(col,(1.-smoothstep(-1.,.5,d))*tint.a);return;
 }
 // Round both ends of the stroke. Keep the light continuous beyond the
 // endpoints and let it reach zero before the edge of the drawing quad.
 vec2 a=uv*box.zw;
 float pad=params.w, span=box.z-2.*pad;
 float x=a.x-pad, u=clamp(x/span,0.,1.);
 float y=mix(params.x,params.y,smoothstep(0.,1.,u));
 float slope=(params.y-params.x)*6.*u*(1.-u)/span;
 float ds=length(vec2(x-u*span,(a.y-y)*inversesqrt(1.+slope*slope)));
 float head=(x-params.z*span)/31.;
 float pulse=smoothstep(0.,.11,min(params.z,1.-params.z))*exp(-head*head);
 float core=1.-smoothstep(1.05,2.3,ds);
 float halo=exp(-ds*ds/102.)*(.12+.43*pulse);
 vec2 edge=min(a,box.zw-a);
 float light=core*(.78+.22*pulse)+(1.-core)*halo*smoothstep(0.,pad*.45,min(edge.x,edge.y));
 frag=vec4(mix(tint.rgb,vec3(1.),pulse*.8),tint.a*light);
}"""


class Stage:
    def __init__(self,width):
        self.wh=(width,width*9//16)
        self.ctx=gl.create_standalone_context()
        self.fb=self.ctx.simple_framebuffer(self.wh)
        self.fb.use()
        self.ctx.enable(gl.BLEND)
        self.ctx.blend_func=gl.SRC_ALPHA,gl.ONE_MINUS_SRC_ALPHA
        self.prog=self.ctx.program(vertex_shader=VERT,fragment_shader=FRAG)
        self.quad=self.ctx.vertex_array(self.prog,[])
        self.ui=None
        self.source=''
        self.frames={}
        self.rows=list(csv.DictReader((D/'results.csv').open(encoding='utf-8-sig')))
        assert [r['needsEscalation'] for r in self.rows]==['88%','9%','64%','96%']

    def tex(self,img,mip=False):
        a=img.convert('RGBA')
        tex=self.ctx.texture(a.size,4,a.tobytes())
        tex.repeat_x=tex.repeat_y=False
        if mip:
            tex.build_mipmaps()
            tex.filter=(gl.LINEAR_MIPMAP_LINEAR,gl.LINEAR)
        return tex

    def draw(self,mode,x,y,w,h,c=W,a=1,angle=0,params=None,tex=None):
        if a<=0 or w<=0 or h<=0:return
        self.prog['box']=(x,y,w,h)
        self.prog['rot']=angle
        self.prog['mode']=mode
        self.prog['tint']=(*rgb(c),clamp(a))
        if params is not None:self.prog['params']=params
        if tex is not None:tex.use()
        self.quad.render(gl.TRIANGLE_STRIP,vertices=4)

    def panel(self,x,y,w,h,c,a=1,r=0,stroke=0,angle=0):
        self.draw(2,x,y,w+4,h+4,c,a,angle,(r,stroke/2,0,0))

    def glow(self,x,y,w,h,c,a):
        self.draw(3,x,y,w,h,c,a)

    def dot(self,x,y,r,c,a=1,stroke=0):
        self.panel(x,y,2*r,2*r,c,a,r,stroke)

    def link(self,x,y,u,v,c=C,a=1,phase=None,arrow=True,scale=1):
        if phase is None:phase=(self.b/3)%1
        pad=48
        top=min(y,v)-pad
        self.draw(5,(x+u)/2,(y+v)/2,u-x+2*pad,abs(v-y)+2*pad,c,a,params=(y-top,v-top,phase,pad))
        size=.35+.65*scale
        if arrow:
            for s in (-1,1):self.panel(u-7*size,v+s*5*size,17*size,3.5*size,c,a,1.75*size,angle=-s*.66)
        f=clamp(phase)
        px=x+(u-x)*f
        py=y+(v-y)*smooth(f)
        a*=smooth(min(f,1-f)/.11)
        self.glow(px,py,98*size,98*size,c,.55*a)
        self.dot(px,py,5*size,W,a)

    @lru_cache(None)
    def glyph(self,s,size,face):
        f=font(size*2,face)
        l,t,r,b=f.getbbox(s)
        img=Image.new('RGBA',(r-l+12,b-t+12),(255,255,255,0))
        ImageDraw.Draw(img).text((6-l,6-t),s,font=f,fill='white')
        return self.tex(img),img.width/2,img.height/2

    def text(self,x,y,s,size,c=W,anchor='l',a=1,face='b',scale=1,limit=1850):
        if not s or a<=0:return
        tex,w,h=self.glyph(s,size,face)
        scale=min(scale,limit/w)
        w*=scale
        h*=scale
        x+=dict(l=w/2-3*scale,r=-w/2+3*scale,m=0)[anchor]
        self.draw(1,x,y,w,h,c,a,tex=tex)

    def caption(self,s,c=C,age=1):
        parts=s.split('|')
        widths=[font(94,'b').getlength(v)/2 for v in parts]
        scale=min(1,1740/sum(widths))
        x=960-sum(widths)*scale/2
        v=ease(age/.64)
        self.panel(960,986,1924,192,'03091a',.79)
        self.panel(960,891,1740,1,'5c8ebf',.37)
        for j,(word,w) in enumerate(zip(parts,widths)):
            self.text(x,976+26*(1-v),word,47,c if j%2 else W,a=v,scale=scale)
            x+=w*scale

    def plate(self,name,f,x,y,w,a=1,angle=0):
        if not a or w<2:return
        k=(name,f)
        if k not in self.frames:
            if len(self.frames)>100:
                self.frames.pop(next(iter(self.frames))).release()
            img=Image.open(PLATES/name/f'{name}-{f:04d}.png')
            img.thumbnail((800,800),Image.Resampling.LANCZOS)
            self.frames[k]=self.tex(img,True)
        self.draw(1,x,y,w,w,W,a,angle,tex=self.frames[k])

    def mail(self,lane,x,y,w,a=1,angle=0,animate=True):
        phase=round(self.t*36)%160 if animate else 0
        self.plate('routes',lane*160+phase if lane<3 else 480,x,y,w*1.31,a,angle)

    def logo(self,x,y,w,frame=105,a=1):
        self.plate('logo',max(0,min(round(frame),159)),x,y,w*1.73,a)

    def header(self,j,c):
        self.logo(111,72,51)
        self.text(156,70,'Decision Studio',35,face='en')
        self.panel(464,72,2,34,DIM,.45)
        self.text(499,72,f'{j:02}',33,c,face='num')
        self.text(573,71,CH[j][1],36)
        tag='Mock   /   模擬データ' if j in (2,3,5,8) else 'AI チャットの提案例' if j==6 else '操作ガイド'
        self.text(1830,72,tag,28,DIM,'r')
        for i,(b,_) in enumerate(CH[1:-1],1):
            x=88+(i-1)*195
            self.panel(x+92,124,184,4,DIM,.19,2)
            w=184*clamp((self.b-b)/(CH[i+1][0]-b))
            if w>0:self.panel(x+w/2,124,w,4,c if i==j else B,.96,2)

    def rail(self,kind,active,c,age):
        b=self.b
        rows=list(RAILS[kind])
        if kind=='test':
            if b>=156:rows[2]=('しきい値','75% に戻す')
            if 148<=b<156:rows[3]=('1 件が不合格','期待と違うのは TC-03')
            if b>=164:rows[3]=('4 件すべて合格','期待どおりのルート')
        if kind=='try' and b<56:rows[3]=('結果','振り分け先')
        dy=158 if len(rows)==4 else 194
        y0=515-(len(rows)-1)*dy/2
        x=127
        for i in range(len(rows)-1):
            y=y0+dy*i
            self.panel(x,y+dy/2,3,dy,c,.6 if i<active else .25)
            u=(b*.43-i*.18)%1
            a=.86 if active in (-1,i+1) else .28
            self.glow(x,y+dy*u,44,44,c,a)
            self.dot(x,y+dy*u,3,W,a)
            for s in (-1,1):self.panel(x+5*s,y+dy-47,15,3,c,.8,1,angle=-s*.75)
        for i,(title,sub) in enumerate(rows):
            y=y0+i*dy
            on=i==active or active<0
            t=1-ease(age/1.1) if on else 0
            accent=P if kind=='pipe' and i==2 else c
            if on:
                self.glow(280,y,725,238,accent,.21+.09*t)
                self.glow(x,y,171,163,accent,.4)
                if active>=0:self.link(520,y,624,y,accent)
            self.dot(x,y,33+6*t,accent if on else '132542')
            if not on:self.dot(x,y,33,accent,.53,2)
            self.text(x,y,f'{i+1:02}',25,'051428' if on else DIM,'m',face='num')
            self.text(188+14*t,y-23,title,41 if on else 36,W if on else DIM,face='h',limit=340)
            self.text(188+14*t,y+32,sub,30,accent if on else DIM,a=1 if on else .84,limit=335)

    def opening(self):
        b=self.b
        if b<8:
            for i in range(17):
                u=(i*.617+self.t*(.16+.013*(i%6)))%1
                x=2050-u*2410
                y=68+(i*307)%970+46*math.sin(i+self.t*2)
                self.mail(i%4,x,y,60+23*(i%5),.14+.24*(x>1010),.36*math.sin(i),False)
            self.glow(1425,517,1130,1040,R,.22+.11*self.kick)
            v=ease(b/2.1)
            hit=ease((b-4)/.94)
            self.plate('letter',min(269,141+round(self.t*34)),1460+420*(1-v)-33*hit,
                       510+34*math.sin(2*self.t),790+150*v+78*hit,v,-.1+.06*math.sin(self.t))
            self.logo(142,113,66)
            self.text(203,111,'Decision Studio',42,face='en')
            self.text(112,342,'二重請求の問い合わせ',48,R,a=ease((b-.2)/1.2))
            for i,word in enumerate(['このメール、','誰に回す？']):
                u=ease((b-[.45,3.6][i])/1.05)
                self.text(100,512+188*i+74*(1-u),word,147 if not i else 162,W if not i else C,a=u,face='h',scale=1+.09*(1-u))
            return
        u=b-8
        r=ease(u/1.9)
        self.glow(474,503,1320,1340,'227aff',.77)
        self.logo(428-60*(1-r),470,405+40*r,u*33)
        self.text(772,303,'Decision Studio',119,face='num',a=r,scale=.92+.08*r)
        self.text(778,464,'3 分でわかる、問い合わせの振り分け',51,C,a=ease((u-.65)/1.15))
        for i,(c,name) in enumerate(ROUTES):
            x=923+i*344
            p=ease((u-i-1.75)/.91)
            self.glow(x,685,381,326,c,p*.34)
            self.mail(2-i,x,671+120*(1-p),183*p,p)
            self.text(x,818,name,42,c,'m',p)

    def diagram(self,u,detail=False,bridge=False):
        # The very same pair of nodes contracts into the decision stage of the pipeline.
        z=1-.56*smooth(u/2) if bridge else 1
        x=1148 if bridge else 859
        y=516
        if bridge:x=859+(1148-859)*smooth(u/2)
        intro=1 if bridge else ease(u/1.5)
        if not bridge:
            title='なぜ「即時通知」になった？' if detail else 'プロファイル'
            self.text(960,239,title,71,P if not detail else W,'m',intro,'h')
            if not detail:self.text(960,332,'1 件ごとに、何を判断し、どこに振り分けるかを決めるルール',43,W,'m',intro)
        outer=1-smooth(u/1.4) if bridge else intro
        if outer:
            self.mail(2,228,y+30,187,outer)
            self.text(228,y+182,'二重請求',40,W,'m',outer)
            self.link(354,y+30,488,y+30,P,outer)
            for i,(c,name) in enumerate(ROUTES):
                yy=y+30+(i-1)*147
                fade=outer*(1 if i==0 or not detail else .38)
                self.link(1231,y+30,1480,yy,c,fade,(self.b*.42)%1)
                self.mail(2-i,1561,yy,99,fade,animate=False)
                self.text(1646,yy,name,39,c,a=fade)
            if detail:
                self.text(1640,286,'振り分け先',32,DIM,'m',outer)
        y+=30
        self.glow(x,y,1180*z,590*z,P,.21)
        self.panel(x,y,710*z,248*z,'17183d',1,33*z)
        self.panel(x,y,710*z,248*z,P,.9,33*z,3)
        # Balance the optical space after the question mark and before the 7.
        self.link(x-55*z,y,x+37*z,y,P,scale=z)
        for i,(label,val) in enumerate([('引き継ぎ判定値' if detail else '設問','引き継ぐ？'),('通知の条件' if detail else '条件','75% 以上？')]):
            xx=x+(-188+376*i)*z
            self.text(xx,y-45*z,label,34,P,'m',scale=z)
            if detail and i==0 and u>2:
                val='88%'
            if detail and i==1 and u>5:
                val='75% 以上'
            self.text(xx,y+34*z,val,50,W,'m',face='h',scale=z,limit=294*z)
        if detail:
            self.text(859,762,'担当チームと緊急度は、この例では参考情報です',32,DIM,'m')
            if 5<u<8:
                p=smooth((u-5)/3)
                self.glow(1250+222*p,y-147*smooth(p),153,153,R,.9)
                self.mail(2,1250+222*p,y-147*smooth(p),94,math.sin(math.pi*p)**.5,-.27,False)
        if not bridge:
            s='|AI に聞くこと|が「設問」。答えを|条件|と照らし合わせて行き先を決めます'
            if detail:s='引き継ぎの判定値が |75% 以上| なら、担当者に|即時通知|するルールです'
            self.caption(s,P,u)
        else:self.pipeline(u)

    def pipeline(self,u):
        v=ease((u-.45)/1.44)
        self.text(960,234,'パイプライン',71,C,'m',v,'h')
        self.text(960,334,'入力から判定、その後の処理までをつなぐ一連の手順',44,W,'m',v)
        for i,(x,title,sub) in enumerate([(267,'入力','フォルダ'),(671,'前処理','本文を渡す'),(1148,'判定','プロファイル'),(1654,'後続処理','結果を記録')]):
            a=ease((u-1.15-.31*i)/1.04)
            if i<3:self.link(x+[122,119,180][i],545,[551,968,1528][i],545,C,a)
            if i==0:
                for j in range(3):self.mail(2-j,227+j*37,526+j*18,135,a,-.15+j*.15,False)
            if i==1:
                self.panel(x,544,138,156,'0e2447',a,17)
                self.panel(x,544,138,156,C,a,17,4)
                for j in range(4):self.panel(x-9*(j%2),507+j*25,84-18*(j%2),6,C,a,3)
            if i==3:
                self.panel(x,544,172,153,'0d2c40',a,18)
                self.panel(x,544,172,153,M,a,18,4)
                for j in range(3):
                    self.dot(x-52,505+j*39,8,ROUTES[j][0],a)
                    self.panel(x+15,505+j*39,89,7,M,a,4)
            self.text(x,701,f'0{i+1}   '+title,37,P if i==2 else C,'m',a)
            self.text(x,783,sub,45,W,'m',a,'h')
        for i in range(3):
            p=(u-3-i*1.7)/4.8
            if 0<p<1:
                # Trace the route just above each stage, avoiding the labels.
                px=270+1384*p
                py=431-32*math.sin(math.pi*p)
                a=min(1.,p*8,(1-p)*8)
                self.glow(px,py,146,98,C,a*.63)
                self.mail(3 if px<1148 else 2-i,px,py,75,a,-.10,False)
        self.caption('フォルダ内のメールを、|同じプロファイル|で 1 通ずつ判定します' if self.b<64 else
                     '|STEP 3| に、先ほど使った|プロファイル|を組み込みます',C,u)


    def threshold(self,u):
        shift=smooth((u-4)/2.5)
        threshold=75-10*shift
        red=threshold<=67
        color=R if red else Y
        self.text(960,242,'通知の基準を下げると？',69,W,'m',face='h')
        self.text(960,348,'TC-03    /    管理者権限の変更依頼',37,DIM,'m')
        def xpos(num):return 225+14.7*num
        for lo,hi,c,name in [(0,threshold-15,M,'自動返信'),(threshold-15,threshold,Y,'要確認'),(threshold,100,R,'即時通知')]:
            self.panel((xpos(lo)+xpos(hi))/2,599,xpos(hi)-xpos(lo)-4,34,c,.98,6)
            self.text((xpos(lo)+xpos(hi))/2,668,name,34,c,'m')
        x=xpos(67)
        self.glow(x,555,369,284,color,.42)
        self.text(x,469,'判定値  67%',48,W,'m',face='h')
        self.panel(x,552,5,88,W)
        self.dot(x,599,19,W)
        self.dot(x,599,12,'10142a')
        self.panel(xpos(threshold),657,3,158,R)
        self.text(xpos(threshold-15),551,f'{round(threshold-15)}%',29,Y,'m',face='en')
        self.text(xpos(threshold),776,f'通知基準  {round(threshold)}%',42,R,'m')
        self.text(219,547,'0%',28,DIM,'m',face='en')
        self.text(1695,547,'100%',28,DIM,'m',face='en')
        self.caption('通知基準が |75%| なら、67% は「要確認」の範囲です' if not red else
                     '基準を |65%| に下げると、同じ 67% でも|「即時通知」|に変わります',color,u)

    def table(self,u):
        self.text(113,247,'results.csv',73,W,face='num')
        self.text(1815,250,'判定結果の抜粋    /    4 件',32,C,'r')
        xs=[238,674,1060,1470]
        for x,name in zip(xs,['ファイル','引き継ぎ判定値','緊急度','振り分け先']):
            self.text(x,357,name,31,DIM)
        for i,row in enumerate(self.rows):
            y=467+i*106
            a=ease((u-i*.94)/.9)
            c=dict(auto=M,review=Y,escalate=R)[row['route']]
            self.panel(960,y,1712,91,'112647',.92*a,13)
            self.panel(113,y,8,58,c,a,4)
            self.mail(dict(auto=0,review=1,escalate=2)[row['route']],179-226*(1-a),y-97*(1-a),61+98*(1-a),a,-.36*(1-a),False)
            for j,(x,key) in enumerate(zip(xs,['fileName','needsEscalation','urgency','routeLabel'])):
                self.text(x+62*(1-a),y,row[key],38,c if j==3 else W,a=a,face='b' if j==3 else 'en')
            self.panel(899,y,166,9,'2a4464',a,4)
            w=float(row['primaryProbability'])*166*a
            self.panel(816+w/2,y,w,9,c,a,4)
        if u>4:
            a=ease((u-4)/.67)
            self.panel(960,467,1712,91,R,a,13,3)
            self.link(490,467,633,467,R,a)
        self.caption('最初の|二重請求のメール|は 1 行目。|88%| で「担当者に即時通知」です',R,u)

    def ending(self,u):
        v=smooth((u-6.4)/1.6)
        if v<1:
            self.text(960,224,'まずは Mock で試そう。',83,W,'m',1-v,'h')
            self.text(960,358,'プロファイルで、1 件の判定ルールを決める',49,P,'m',1-v)
            self.text(960,435,'パイプラインで、複数のメールに適用する',49,C,'m',1-v)
            for i in range(3):
                self.mail(2-i,358+780*v,610+i*82,101,1-v,.12*(i-1),False)
                self.link(439+510*v,610+i*82,810+140*v,692,ROUTES[i][0],1-v)
                self.link(1110-140*v,692,1440-190*v,571+i*121,ROUTES[i][0],1-v)
                self.text(1495-510*v,571+i*121,ROUTES[i][1],42,ROUTES[i][0],a=1-v)
        self.glow(960,692-300*v,1200,1060,'266fff',.52+.18*v)
        f=min(2916,2796+round(120*clamp((u-4.55)/3.45)))
        self.plate('resolve',f,960,692-313*v,405+194*v)
        self.text(960,694,'Decision Studio',119,W,'m',v,'num')
        self.text(960,846,'問い合わせの振り分けを、あなたの基準で。',43,C,'m',v)
        self.glow(934,215,790,121,C,.54*math.exp(-((u-8)/.28)**2))
        self.panel(960,540,1930,1090,'020615',smooth((self.t-179)/.56))

    def screen(self,row):
        start,n,rail,active,cam,foc,hit,msg=row
        age=self.b-start
        left=next(x for x in ENDS if x>start)-self.b
        accent=self.color
        if start==48:n=KEYS[min(len(KEYS)-1,max(0,int((age-.42)*4.6)))]
        if start==88 and age>2:n='edit'+str(min(2,int((age-2)*1.15)))
        if start==178 and age<1.1:n='chat'
        if start==120 and age>1.8:foc=(414,169,99,36)
        if start==76:active=min(3,int(age/2))
        if start==76:foc=[(160,160,59,60),(242,124,88,34),(326,160,64,51),(414,124,97,36)][active]
        if start==84 and age>1.9:
            n='q0'
            cam=(295,131,356)
            foc=(295,63,339,20)
        if start==88 and age>5:foc=(296,171,328,42)
        if start==220 and age<1.9:foc=(86,31,55,19)
        if start==200 and age<3:foc=(545,13,53,17)
        if start==140 and age>1.85:foc=(413,165,97,34)
        if start==56 and age>3.9:foc=(511,84,65,18)
        if self.source!=n:
            if self.ui:self.ui.release()
            self.source=n
            with Image.open(D/(n+'.png')) as img:
                self.ui=self.tex(img,True)
        self.rail(rail,active,accent,age)
        x,y,w=cam
        entry=1-ease(age/.96)
        if start in (52,124,144,152,161,272):
            old=CUTS[CUTS.index(row)-1][4]
            x,y,w=(target+(src-target)*entry for target,src in zip(cam,old))
        else:
            w*=1+.11*entry
        w*=1-.026*smooth(age/(age+left))
        cx=max(w/2,min(640-w/2,x))
        cy=max(w*.295,min(360-w*.295,y))
        sx=1231+34*entry
        sy=516
        width=1210
        self.glow(sx,sy,1970,1320,accent,.18+.13*entry)
        self.panel(sx,sy+20,1214,711,'010418',.6,25)
        self.prog['focus']=foc
        self.prog['crop']=(cx,cy,w,0.)
        self.draw(4,sx,sy,width,714,params=(smooth((age-.12)/.71),entry,0,0),tex=self.ui)
        if hit and age>.65:
            px=sx+(hit[0]-cx)*width/w
            py=sy+(hit[1]-cy)*width/w
            arrival=smooth((age-.32)/(age+left-1.16))
            px+=(-169 if px>1150 else 166)*(1-arrival)
            py+=(95 if py<520 else -95)*(1-arrival)+34*math.sin(math.pi*arrival)
            self.glow(px,py,128,128,C,.26)
            pulse=clamp((.57-left)/.57)
            self.dot(px,py,12+56*pulse,C,.96*(1-pulse) if pulse>0 else 0,4)
            s=1-.2*math.sin(pulse*math.pi)
            self.draw(1,px+20*s,py+24*s,57*s,66*s,a=smooth((age-.65)/.32),tex=self.pointer())
        if start==88 and age>=5:msg='「はい」と「いいえ」の|判断基準|をそれぞれ書いておきます'
        self.caption(msg,accent,age)

    @lru_cache(None)
    def pointer(self):
        a=Image.new('RGBA',(228,264))
        d=ImageDraw.Draw(a)
        d.polygon([(16,14),(37,208),(82,166),(130,251),(172,229),(125,145),(210,141)],
                  fill='#f1fcff',outline='#071e37',width=12)
        return self.tex(a.resize((114,132),Image.Resampling.LANCZOS))

    def render(self,t):
        self.t=t
        beats,times=zip(*BEATS)
        self.b=b=float(np.interp(t,times,beats))
        # Let the final attack decay once, without rolling over to a new beat.
        self.kick=math.exp(-6*(b%1 if b<FINAL_HIT else b-FINAL_HIT))
        j=max(i for i,(st,_) in enumerate(CH) if st<=b)
        c=P if j in (3,4,6) else C
        if 56<=b<64 or 140<=b<156:c=R
        if 120<=b<128:c=Y
        if 164<=b<172 or 264<=b<276:c=M
        if 240<=b<248:c=P
        self.color=c
        self.prog['accent']=rgb(c)
        # Ribbon motion follows elapsed time even after the last kick has decayed.
        self.prog['clock']=(t,self.kick,float(b<16 or b>=308),float(b>=308))
        self.draw(0,960,540,1920,1080)
        if 0<j<10:self.header(j,c)
        if b<16:self.opening()
        elif b<28:self.diagram(b-16)
        elif b<40:self.diagram(b-28,bridge=True)
        elif 64<=b<76:self.diagram(b-64,detail=True)
        elif 128<=b<140:self.threshold(b-128)
        elif 208<=b<220:self.diagram(b-208,bridge=True)
        elif 276<=b<288:self.table(b-276)
        elif b>=308:self.ending(b-308)
        else:self.screen(next(row for row in reversed(CUTS) if row[0]<=b))
        for cut in (8,16,40,64,84,128,148,164,172,208,220,276,288,308):
            u=(b-cut)/.68
            if abs(u)<1:
                x=960+u*1720
                self.glow(x,540,1100,4600,c,.36*(1-u*u))
                for d in range(3):self.panel(x-40*d,540,56/(d+1),2700,c,.22*(1-u*u),angle=.32)
        return self.fb.read(components=3)

def proofs(width):
    stage=Stage(width)
    beats=[3,6,13,22,35,43,51,55,61,72,80,85,87,96,104,109,118,122,126,130,137,
           143,147,151,154,159,163,169,175,182,190,198,206,216,224,230,237,245,251,
           258,262,269,274,284,291,299,305,312,318]
    for i,b in enumerate(beats):
        a=Image.frombytes('RGB',stage.wh,stage.render(seconds(b)))
        a.save(D/f'proof-{b}.png')
        if i%6==0:sheet=Image.new('RGB',(1440,1215))
        sheet.paste(a.resize((720,405),Image.Resampling.LANCZOS),(i%2*720,i%6//2*405))
        if i%6==5 or i==len(beats)-1:sheet.save(D/f'sheet-{i//6}.jpg',quality=94)


def encode(width):
    stage=Stage(width)
    start=time.monotonic()
    cmd=['ffmpeg','-v','error','-y','-f','rawvideo','-pix_fmt','rgb24','-s',f'{width}x{stage.wh[1]}',
         '-r',str(FPS),'-i','-','-vf','scale=out_color_matrix=bt709','-colorspace','bt709',
         '-color_trc','bt709','-color_primaries','bt709','-pix_fmt','yuv420p','-c:v','h264_nvenc',
         '-preset','p6','-tune','hq','-rc','vbr','-cq','17','-b:v','0','-g','120','-bf','3',
         '-profile:v','high',D/'picture.mp4']
    with subprocess.Popen(cmd,stdin=subprocess.PIPE) as child:
        for f in range(FRAMES):
            child.stdin.write(stage.render(f/FPS))
            if f%600==0:print(f,round(time.monotonic()-start,1),'s',flush=True)
        child.stdin.close()
        if child.wait():raise RuntimeError('Video encoder failed')
    print('Video complete',round(time.monotonic()-start,1),flush=True)


def soundtrack():
    rate=48000
    count=FRAMES*rate//FPS
    raw=subprocess.check_output(['ffmpeg','-v','error','-i',ROOT/'Reveal Mode-3minute.mp3',
                                 '-ar',str(rate),'-ac','2','-f','f32le','-'])
    music=np.frombuffer(raw,dtype='<f4').reshape(-1,2)[:count]
    fx=np.zeros_like(music)
    random=np.random.default_rng(81)
    tau=2*np.pi

    def axis(span):
        return np.arange(round(span*rate))/rate

    def add(at,mono,pan):
        k=round(at*rate)
        assert 0<=k and k+len(mono)<=count
        fx[k:k+len(mono),0]+=mono*np.sqrt(1-.68*pan)
        fx[k:k+len(mono),1]+=mono*np.sqrt(1+.68*pan)

    def glass(b,freq,pan,gain=.076):
        x=axis(.94)
        s=sum(v*np.sin(tau*x*freq*r)*np.exp(-x*d) for v,r,d in [(1,1,6.4),(.27,2.01,15),(.14,3.72,22)])
        s*=gain*(1-np.exp(-1300*x))
        add(seconds(b),s,pan)
        add(seconds(b+.25),s*.19,-pan)

    def click(b,pan,gain):
        x=axis(.073)
        s=.45*random.normal(size=len(x))+np.sin(tau*random.uniform(870,1420)*x)
        s+=np.sin(tau*375*x)*.72
        add(seconds(b),gain*s*np.exp(-x*132),pan)

    def sweep(b,span,gain,pan):
        x=axis(span)
        f=np.fft.rfftfreq(len(x),1/rate)
        filt=np.minimum(1,f/260)*np.exp(-f/1720)
        s=np.fft.irfft(np.fft.rfft(random.normal(size=len(x)))*filt,n=len(x))
        s*=gain/s.std()*np.sin(np.pi*x/span)**3
        add(seconds(b)-span*.56,s,(2*x/span-1)*pan)

    def thump(b,gain):
        x=axis(.59)
        s=np.sin(tau*(52*x+4*(1-np.exp(-x*29))))*np.exp(-x*10)
        add(seconds(b),s*gain,0.)

    for i,b in enumerate([1,4,8,16,28,40,56,64,76,84,100,112,120,128,140,148,156,
                          164,172,186,192,208,220,240,264,276,288,308,315.6]):
        big=b in (4,8,16,28,40,64,128,164,208,276,308,315.6)
        sweep(b,.71 if big else .42,.036 if big else .019,(-1)**i)
        thump(b,.126 if big else .073)
    for b in (4,10,11,12,18,19,20,56,59.9,66,69,78,80,82,85.9,121.8,141.85,152,179.1,203,222,280):
        click(b,.31,.09)
    for b in (28,208):
        sweep(b+1.65,.61,.024,1)
        for i in range(4):click(b+1.57+i*.31,-.71+i*.47,.069)
        for i in range(3):sweep(b+5+i*1.7,.56,.013,1)
    for i in range(1,len(KEYS)):click(48.42+i/4.6,-.14+i*.025,.071)
    for i in range(3):click(90+i/1.15,.18,.080)
    for i in range(11):click(132+2.5*i/10,.56-.055*i,.052)
    for b,_,_,_,_,_,hit,_ in CUTS:
        if hit:
            release=next(n for n in ENDS if n>b)
            click(release-.57,.36,.126)
            click(release-.45,.36,.064)
    for b,tones in [(8.52,[587,880,1175]),(10,[440,587,880]),(56,[880,1175]),
                    (69,[587,880]),(134,[587,440]),(148,[440,294]),
                    (164,[587,880,1175]),(200,[587,880]),(240,[440,587]),
                    (264,[587,880,1175]),(276,[440,587,880,1175]),(316,[294,440,880])]:
        for i,f in enumerate(tones):
            offset=1 if b==10 else .94 if b==276 else .25
            glass(b+i*offset,f,-.42+.32*i,.082 if b in (8.52,56,164,264,316) else .054)
    assert len(music)==count and np.isfinite(fx).all()
    # Do not duck the music between cues. Round only isolated sample peaks.
    mix=.916*music+fx
    a=np.abs(mix)
    hot=a>.76
    mix[hot]=np.sign(mix[hot])*(.76+.103*np.tanh((a[hot]-.76)/.103))
    mix[-960:]*=np.linspace(1,0,960)[:,None]
    mix.astype('<f4').tofile(D/'mix.f32')
    print('Mix',len(mix),'samples per channel, peak',20*np.log10(abs(mix).max()))

def finish():
    metadata=';FFMETADATA1\ntitle=Decision Studio  |  3 分でわかる問い合わせの振り分け\n'
    for j,(b,name) in enumerate(CH):
        st=round(seconds(b)*1000) if j else 0
        end=round(seconds(CH[j+1][0])*1000) if j<len(CH)-1 else round(1000*FRAMES/FPS)
        metadata+=f'[CHAPTER]\nTIMEBASE=1/1000\nSTART={st}\nEND={end}\ntitle={name}\n'
    (D/'chapters.ffmeta').write_text(metadata,'utf8')
    name='Decision-Studio-Guide-JA-Remix'
    master=ROOT/(name+'.mp4')
    cmd=['ffmpeg','-v','error','-y']
    subprocess.run(cmd+['-i',D/'picture.mp4','-f','f32le','-ar','48000','-ac','2','-i',D/'mix.f32',
                   '-i',D/'chapters.ffmeta','-map','0:v','-map','1:a','-map_chapters','2','-map_metadata','2',
                   '-metadata:s:v:0','language=jpn','-c:v','copy','-c:a','aac','-b:a','288k',
                   '-movflags','+faststart',master],check=True)
    share(master)

def share(master):
    # Allocate more bits to the moving intro and diagrams while keeping the
    # checked-in 1080p copy below 100 MiB, including stereo audio and chapters.
    dest=master.with_name(master.stem+'-1080p.mp4')
    temp=D/dest.name
    common=['ffmpeg','-v','error','-y','-i',master,'-map','0:v','-vf','scale=1920:1080:flags=lanczos',
            '-c:v','libx264','-preset','fast','-profile:v','high','-b:v','3950k','-g','120',
            '-passlogfile',D/'share-stats']
    subprocess.run(common+['-pass','1','-an','-f','null','-'],check=True)
    print('1080p pass 1 complete',flush=True)
    subprocess.run(common+['-pass','2','-map','0:a','-map_chapters','0','-c:a','copy',
                           '-movflags','+faststart',temp],check=True)
    if temp.stat().st_size>=100*1024**2:
        raise ValueError('1080p export exceeds the repository file size budget')
    temp.replace(dest)

if __name__=='__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('--proofs',action='store_true')
    parser.add_argument('--finish-only',action='store_true')
    args=parser.parse_args()
    if args.proofs:
        proofs(1920)
    else:
        if not args.finish_only:encode(2560)
        soundtrack()
        finish()
