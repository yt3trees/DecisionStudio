from pathlib import Path
from playwright.sync_api import sync_playwright
import json,shutil,subprocess,time,os,sys
V=Path(__file__).resolve().parent
R=V.parent
high_res='--remix' in sys.argv
D=V/('output/guide-remix' if high_res else 'output/guide')
D.mkdir(exist_ok=True,parents=True)
key='Sample/customer-ops/inquiry-routing-ja'
for ext in ['decision','tests']:
 f=Path('profiles')/(key+'.'+ext+'.json')
 (D/f).parent.mkdir(exist_ok=True,parents=True)
 shutil.copyfile(R/f,D/f)
cases=json.loads((D/(f'profiles/{key}.tests.json')).read_text('utf8'))['cases']
for folder in ['pipelines','inbox','runs']: (D/folder).mkdir(exist_ok=True)
for i,c in enumerate(cases): (D/'inbox'/f'mail-0{i+1}.txt').write_text(c['contextText'],'utf8')
pipe=dict(id='mail-routing',name='問い合わせメールの一括振り分け',profileKey=key,input=dict(sourceType='folder',folderPath=str(D/'inbox'),searchPattern='*.txt',maxRecords=100,maxCharsPerRecord=32000),preprocess=dict(enabled=False),contextKind='text',contextTemplate='{{content}}',postActions=[],schedule=dict(enabled=False,intervalMinutes=60,mode='mock'))
(D/'pipelines/mail-routing.pipeline.json').write_text(json.dumps(pipe),'utf8')
url='http://127.0.0.1:52189'
proc=subprocess.Popen([R/'src/Decision.Web/bin/Debug/net10.0/Decision.Web.exe','--urls',url,*[f'--{k}={D/v}' for k,v in dict(ProfilesDir='profiles',PipelinesDir='pipelines',SettingsFile='settings.json',HistoryFile='history.jsonl',PipelineRunsDir='runs',ChatDir='chat').items()]],cwd=R/'src/Decision.Web',stdout=open(D/'web.log','w'),stderr=subprocess.STDOUT)
try:
 with sync_playwright() as pw:
    b=pw.chromium.launch(channel='msedge')
    p=b.new_page(viewport=dict(width=1440,height=810),device_scale_factor=4 if high_res else 1.5,locale='ja-JP',color_scheme='dark')
    p.set_default_timeout(3500)
    p.add_init_script("localStorage.setItem('decision.tourSeen','done')")
    p.on('pageerror',lambda e:print(str(e)[:140]))
    p.route('**/*',lambda r:r.continue_() if r.request.url.startswith(url+'/') else r.abort())
    ev=p.evaluate
    def shot(n):
        p.wait_for_timeout(530); ev("document.querySelectorAll('.toast').forEach(e=>e.style.visibility='hidden')")
        if high_res:
            # Use a short example path for the camera only. Restore the real inputs before running.
            ev("""root=>{
              window.restorePaths=[]
              const tree=document.createTreeWalker(document.body,NodeFilter.SHOW_TEXT)
              function shorten(el,key) {
                const old=el[key]
                if(!old.includes(root)) return
                window.restorePaths.push(()=>el[key]=old)
                el[key]=old.replaceAll(root,'C:'+String.fromCharCode(92)+'Demo')
              }
              while(tree.nextNode()) shorten(tree.currentNode,'data')
              document.querySelectorAll('input, textarea').forEach(el=>shorten(el,'value'))
            }""",str(D))
        p.screenshot(path=D/(n+'.png'),animations='disabled')
        if high_res:
            ev("window.restorePaths.forEach(fn=>fn())")
    p.goto(url)
    p.wait_for_timeout(600)
    ev('selectProfile("'+key+'")')
    ev("switchMode('try')")
    ev("runCurrentTests()")

    def goto(s):
        ev("document.querySelector('"+s+"').scrollIntoView({block:'start',behavior:'instant'})")
    shot('home')
    p.locator('#playRunBtn').scroll_into_view_if_needed()
    for i,n in enumerate([0,9,21,29,100]):
        p.locator('#playContextText').fill(cases[0]['contextText'][:n])
        shot('type'+str(i))
    if high_res:
        for j,n in enumerate([3,6,12,15,18,24,27,32,35,100]):
            p.locator('#playContextText').fill(cases[0]['contextText'][:n])
            shot('key'+str(j))
    p.locator('#playRunBtn').click()
    shot('result')
    ev("switchMode('editor')")
    shot('editor')
    for i in range(3):
        goto('#q-card-'+str(i))
        shot('q'+str(i))
        if i==0:
            for j,txt in enumerate(['この問い合わせは、','この問い合わせは、すぐに担当者に','この問い合わせは、すぐに担当者に引き継ぐ必要がありますか？']):
                p.locator('#q-card-0 textarea').first.fill(txt)
                shot('edit'+str(j))
    goto('#r-card-0')
    shot('route')
    ev("switchMode('try');selectQuickCase(2)")
    goto('#thresholdSlider')
    ev('runCurrentTests()')
    shot('gate')
    for t,n in [(0.65,'fail'),(0.75,'pass')]:
        ev("switchMode('try');onThresholdInput("+str(t)+");document.querySelector('#thresholdSlider').value="+str(t))
        p.wait_for_timeout(500)
        shot(n+'gate')
        ev("switchMode('tests')")
        ev("runCurrentTests()")
        goto('#tab-tests')
        shot(n)
        goto('#testCasesTbody')
        shot(n+'list')
    ev("resetThresholdToSaved();switchMode('try');toggleChat(true)")
    p.wait_for_timeout(1300)
    shot('chat')
    msg='返金の依頼を、すぐに担当者に引き継ぐ条件に加えてください。'
    p.locator('#chatInput').fill(msg)
    shot('ask')
    ev("""msg=>{
     let profile=structuredClone(state.doc.profile)
     profile.questions[0].whenTrue='返金を求めている、または'+profile.questions[0].whenTrue
     let proposal={toolId:'example',profileKey:state.selectedKey,profile,text:'返金の依頼を、担当者への引き継ぎ条件に追加します。'}
     chat.proposals.set('example',proposal)
     chat.messages=[{role:'user',text:msg},{role:'assistant',segments:[{type:'text',text:'**needsEscalation** の条件を変更しました。'},{type:'proposal',proposal}]}]
     document.querySelector('#chatInput').value=''
     renderChatMessages()
    }""",msg)
    shot('reply')
    ev("reviewChatProposal('example')")
    shot('diff')
    p.locator('#confirmModalOkBtn').click()
    ev("toggleChat(false)")
    ev("runCurrentTests()")
    shot('applied')
    ev("saveCurrentProfile()")
    p.wait_for_timeout(500)
    ev("navigateTo('pipeline','mail-routing')")
    p.wait_for_timeout(800)
    shot('pipe')
    ev("openMcpModal()")
    shot('mcp')
    ev("closeModal('mcpModal')")
    for n in ['input','preprocess','decision','post']:
        ev("focusPipelineStep('"+n+"')")
        if n=='input':ev("document.getElementById('batchFolderPath').scrollLeft=2000")
        shot(n)
    ev("runPipelinePreprocessOnly()")
    goto('#pipeDrawer')
    shot('preview')
    ev("runFullPipeline()")
    goto('#pipeDrawer')
    shot('batch')
    goto('#pipeResultsTable') if p.locator('#pipeResultsTable').count() else None
    shot('table')
    if p.locator('#pipeExportCsvBtn').is_visible():
        with p.expect_download() as d:p.locator('#pipeExportCsvBtn').click()
        d.value.save_as(D/'results.csv')
    ev("openPipelineScheduleModal()")
    shot('schedule')
    p.keyboard.press("Escape")
    ev("openPortableExport()")
    shot('portable')
    b.close()
finally:
 proc.terminate()
 proc.wait()
