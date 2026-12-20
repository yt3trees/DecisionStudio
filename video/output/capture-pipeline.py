"""Offline capture of Decision Studio's pipeline chat, nodes and results."""
import json
from pathlib import Path
from playwright.sync_api import sync_playwright

VIDEO = Path(__file__).resolve().parents[1]
WEB = VIDEO.parent / 'src/Decision.Web/wwwroot'
SAMPLE = VIDEO.parent / 'pipelines/Sample/multi-branch-triage-sample.pipeline.json'
ORIGIN = 'http://localhost/'


def read(name):
    return (WEB / name).read_text(encoding='utf-8')


def local(route):
    url = route.request.url
    if url == ORIGIN:
        route.fulfill(content_type='text/html; charset=utf-8',
                      body=read('index.html').split('<script src=')[0])
    elif url.startswith(ORIGIN):
        path = (WEB / url[len(ORIGIN):].split('?')[0]).resolve()
        if path.is_relative_to(WEB) and path.suffix in ('.css', '.woff2', '.svg') and path.is_file():
            route.fulfill(path=str(path))
            return
        route.abort()
    else:
        route.abort()


def capture_chat(page, sample):
    page.add_script_tag(content=read('chat.js'))
    page.evaluate("""p => {
      document.documentElement.style.setProperty('--chat-width', '546px');
      document.querySelector('#chatDrawer').classList.remove('hidden');
      applyI18n();
      p.branches = p.branches.slice(0, 3);
      p.branches[2].postActions = [{actionType:'llm', trigger:'route', routeId:'review',
        executionMode:'per-item', llm:{engine:'claude',outputField:'reviewComment'}}];
      chat.messages = [
        {role:'user', text:'経費を仕分けて、要確認の申請にコメントを付けて。'},
        {role:'assistant', modelName:'Claude Code', segments:[
          {type:'text',text:'**3つの経路**に分け、確認コメントと集計を自動化します。'},
          {type:'proposal',proposal:{toolId:'demo',pipelineKey:'expenses',pipeline:p,
            text:'重複は差し戻し、少額は自動承認。残りは AI で判定します。'}}
        ]}
      ];
      renderChatMessages();
    }""", sample)
    page.evaluate('document.fonts.ready')
    box = page.locator('#chatMessages').bounding_box()
    card = page.locator('.chat-proposal').bounding_box()
    button = page.locator('.chat-proposal-accept').bounding_box()
    box['height'] = round(card['y']+card['height']-box['y']+14)
    print('chat', box, 'button centre',
          [button[k]-box[k]+button[dim]/2 for k,dim in (('x','width'),('y','height'))])
    page.screenshot(clip=box, path=VIDEO / 'assets/chat-pipeline.png', animations='disabled')
    page.evaluate("document.querySelector('#chatDrawer').classList.add('hidden')")


# Keep the application's node and table renderers. Arrange the three expense
# branches horizontally for the camera. No changes to the on-disk sample.
LAYOUT = """([p, profile]) => {
  applyI18n();
  const {pState, renderPipelineCanvas, renderPipelineResultsTableCore, actionNodeHtml} = film;
  const [reject, small, ai] = p.branches;
  p.branches = [reject, small, ai];
  p.stepNotes = {};
  p.postActions = [];
  [reject.label, small.label, ai.label] = ['機械差し戻し','少額自動承認','経費精算チェック'];
  reject.description = '重複申請・必須項目の欠落';
  small.description = '3,000円未満・領収書あり';
  ai.color = 'purple';
  ai.postActions = [{id:'review', actionType:'llm', trigger:'route', routeId:'review',
    executionMode:'per-item', llm:{engine:'claude',outputField:'reviewComment',prompt:'確認点を要約'},
    description:'確認コメントを生成'}];
  reject.postActions[0].description = '差し戻し一覧を出力';
  small.postActions[0].description = '承認済みリストを出力';
  p.branches.forEach(b => delete b.note);
  pState.pipeline = p;
  pState.profileCache.set(ai.profileKey,profile);
  renderPipelineCanvas();
  const canvas = document.createElement('section');
  canvas.id = 'graph';
  document.body.prepend(canvas);
  function place(button,x,y,width,title,sub,kicker) {
    canvas.append(button);
    Object.assign(button.style, {left:x-width/2+'px',top:y-53+'px',width:width+'px'});
    if (title) button.querySelector('.pc-node-title').textContent = title;
    if (sub) button.querySelector('.pc-node-sub').textContent = sub;
    if (kicker) button.querySelector('.pc-node-kicker').textContent = kicker;
    button.querySelector('.pc-node-meta')?.remove();
    button.querySelector('.pc-node-kicker')?.style.setProperty('color','var(--lane)');
  }
  const node = key => document.querySelector('#pipeCanvas [data-node="'+key+'"]');
  place(node('step:input'),129,260,192,'経費申請','申請データを読み込む','STEP 1   入力');
  place(node('step:preprocess'),405,260,242,'前処理スクリプト','重複・必須項目・金額を検算','STEP 2   PowerShell');
  const ctx = {issues:new Map(), uses:new Map(), ancestors:new Set()};
  [reject,ai,small].forEach((b,i) => {
    const y = 100+160*i, path = 'b'+p.branches.indexOf(b);
    const lane = ['#ff818d','#c7a5ff','#57e6bc'][i];
    const branch = node('branch:'+path);
    branch.style.setProperty('--lane',lane);
    place(branch,745,y,256,b.label,i===1?'日曜夜の高額会食費':b.description,
      i===1?'STEP 3   AI 判定':'STEP 3   AI なし');
    const div = document.createElement('div');
    div.innerHTML = actionNodeHtml(b.postActions[0],path+'.0',ctx);
    const action = div.querySelector('.pc-node');
    action.style.setProperty('--lane',lane);
    const tag = document.createElement('span');
    tag.className = 'pc-node-kicker';
    tag.textContent = 'STEP 4   後続処理';
    action.prepend(tag);
    place(action,1064,y,236,b.postActions[0].description,i===1?'LLM  →  reviewComment':'PowerShell  /  一括処理');
    const d = 'M526 260 C571.5 260 571.5 '+y+' 617 '+y+' M873 '+y+' H946';
    canvas.insertAdjacentHTML('afterbegin','<svg width="1216" height="520"><path fill="none" stroke="'+lane+'" stroke-width="2" d="'+d+'"/></svg>');
  });
  canvas.insertAdjacentHTML('afterbegin','<svg width="1216" height="520"><path stroke="#8ac4ff" stroke-width="2" d="M225 260H284"/></svg>');

  const rows = [[reject,'重複した経費申請','4,500'],[small,'領収書ありの交通費','1,800'],
    [ai,'日曜夜の高額会食費','48,000','review','日曜夜の利用・参加者名簿の記載なし。同席者の内訳を確認してください。'],
    [ai,'出張時の宿泊費','12,800','approve'],[ai,'私用の飲食費','36,000','hold'],
    [small,'資料の印刷費','980'],[ai,'取引先との昼食費','6,400','approve']];
  const records = rows.map(([branch,title,amount,id,reviewComment],i) => {
    const route = profile.routes.find(r=>r.id===id);
    return {recordId:String(i+1), index:i+1, source:'REQ-00'+[2,1,4,5,6,7,8][i],status:'ok',
      branchId:branch.id,branchLabel:branch.label,branchColor:branch.color,skippedAi:!id,
      execution:id?{route:id,routeLabel:route.label,routeColor:route.color}:null,
      fields:{申請内容:title,金額:'¥'+amount,reviewComment}};
  });
  pState.runResult = {records,columns:['申請内容','金額','reviewComment'],hasBranches:true,
    mode:'Mock',totalRecords:100,processedCount:100,routeCounts:{approve:24,review:14,hold:6}};
  pState.selectedRecordIndex = 2;
  renderPipelineResultsTableCore();
  document.querySelectorAll('#batchResultsTbody tr').forEach((row,i) => {
    if (records[i].skippedAi) row.cells[3].querySelector('.badge').textContent = 'AI スキップ';
  });
  const table = document.getElementById('batchResultsWrap');
  document.body.replaceChildren(canvas,table);
}"""

CSS = """
body {display:block; margin:0}
#graph {position:relative; width:1216px; height:520px; background-color:#0b1221;
 background-image:radial-gradient(#273448 0.8px,transparent 1px);background-size:16px 16px}
#graph svg, #graph .pc-node {position:absolute}
#graph .pc-node {height:106px; justify-content:center; gap:5px; padding:12px 14px;
 --node-c:var(--lane,#78bafa);border-width:2px; background-color:#142036}
#graph .is-ai {background-color:#281e44}
#graph .pc-node-kicker {font:bold 14px 'Segoe UI',sans-serif; color:#92caff;white-space:pre}
#graph .pc-node-title {font-size:20px; color:#f6faff}
#graph .pc-node-sub {font-size:14px; color:#cedaf0}
#batchResultsWrap {width:1216px;max-height:none;overflow:hidden;background:var(--bg-default);border:0}
#batchResultsWrap :is(th,td) {font-size:15px;height:56px;padding:6px 9px;white-space:nowrap;color:var(--fg-default)}
#batchResultsWrap .badge {font-size:14px}
#batchResultsWrap :is(th,td):is(:first-child,:last-child,:nth-child(5)) {display:none}
#batchResultsWrap td:nth-last-child(2) {white-space:normal;width:365px}
"""


with sync_playwright() as pw:
    browser = pw.chromium.launch(channel='msedge', headless=True)
    page = browser.new_page(viewport={'width': 1400, 'height': 1100}, device_scale_factor=4,
                            locale='ja-JP', color_scheme='dark')
    page.route('**/*', local)
    page.on('pageerror', lambda err: print(err))
    page.goto(ORIGIN)
    for file in ('i18n.js', 'chat-i18n.js', 'app.js'):
        page.add_script_tag(content=read(file))
    js = read('pipeline.js').rsplit('})();', 1)[0]
    page.add_script_tag(content=js + '''
      window.film = {pState,renderPipelineCanvas,renderPipelineResultsTableCore,actionNodeHtml};
    })();''')
    sample = json.loads(SAMPLE.read_text(encoding='utf-8'))
    capture_chat(page, sample)
    profile = VIDEO.parent / 'profiles' / (sample['branches'][2]['profileKey']+'.decision.json')
    page.add_style_tag(content=CSS)
    page.evaluate(LAYOUT, [sample, json.loads(profile.read_text(encoding='utf-8'))])
    page.evaluate('document.fonts.ready')
    for selector, name in [('#graph', 'canvas'), ('#batchResultsWrap', 'results')]:
        block = page.locator(selector)
        print(name, block.bounding_box())
        block.screenshot(path=VIDEO / 'assets' / f'pipeline-{name}.png', animations='disabled')
    print(page.locator('.batch-row-selected').bounding_box())
    browser.close()
