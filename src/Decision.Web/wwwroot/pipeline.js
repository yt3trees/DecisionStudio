/* Decision Studio — Pipeline Workspace */
(function () {
  // Records judged at the same time. Mirrors PipelineConcurrency on the server.
  const PIPE_CONCURRENCY_DEFAULT = 4;
  const PIPE_CONCURRENCY_MAX = 64;
  const isMacPlatform = () => typeof IS_MAC !== 'undefined' && IS_MAC;
  const sampleOutPath = name => (isMacPlatform() ? `/tmp/${name}` : `C:\\temp\\${name}`);
  const sampleDataRoot = () => (isMacPlatform() ? '/Users/you/data' : 'C:\\data');
  const sampleDataInput = () => (isMacPlatform() ? '/Users/you/data/input' : 'C:\\data\\input');
  const sampleJoin = (dir, name) => (isMacPlatform() || dir.includes('/') ? `${dir.replace(/[\\\/]+$/, '')}/${name}` : `${dir.replace(/[\\\/]+$/, '')}\\${name}`);
  const hideWindowsOnlyTemplates = () => {
    const mac = isMacPlatform();
    ['pipePreTemplateSelect', 'pipeCodeEditorPreTpl'].forEach(id => {
      const opt = document.getElementById(id)?.querySelector('option[value="excel-com"]');
      if (!opt) return;
      opt.hidden = mac;
      opt.disabled = mac;
    });
  };
  const PIPELINE_SCRIPT_TEMPLATES = {
    'excel-importexcel': {
      engine: 'powershell',
      template: '以下の機能設計について品質を判定してください。\n\n設計書   : {{source}}\n機能ID   : {{id}}\n機能名   : {{name}}\n処理概要 : {{summary}}\n例外処理 : {{error}}',
      script: `# Requires ImportExcel module (Install-Module ImportExcel -Scope CurrentUser)
Get-ChildItem $InputFolder -Filter *.xlsx | ForEach-Object {
    $file = $_
    Import-Excel $file.FullName -WorksheetName "機能一覧" |
        ForEach-Object {
            [PSCustomObject]@{
                source  = $file.Name
                id      = $_.機能ID
                name    = $_.機能名
                summary = $_.処理概要
                error   = $_.例外処理
            }
        }
}`
    },
    'excel-com': {
      engine: 'powershell',
      template: '設計書   : {{source}}\nシート   : {{sheet}}\n行番号   : {{row}}\n内容     : {{summary}}',
      script: `$excel = New-Object -ComObject Excel.Application
$excel.Visible = $false
$excel.DisplayAlerts = $false
try {
    Get-ChildItem $InputFolder -Filter *.xlsx | ForEach-Object {
        $wb = $excel.Workbooks.Open($_.FullName, $null, $true)
        try {
            $ws = $wb.Worksheets.Item(1)
            $used = $ws.UsedRange
            $rows = $used.Rows.Count
            for ($r = 2; $r -le $rows; $r++) {
                $id = [string]$ws.Cells.Item($r, 1).Text
                $name = [string]$ws.Cells.Item($r, 2).Text
                $summary = [string]$ws.Cells.Item($r, 3).Text
                if ($id -or $name) {
                    [PSCustomObject]@{
                        source  = $_.Name
                        sheet   = $ws.Name
                        row     = $r
                        id      = $id
                        name    = $name
                        summary = $summary
                    }
                }
            }
        } finally {
            $wb.Close($false)
        }
    }
} finally {
    $excel.Quit()
    [System.Runtime.Interopservices.Marshal]::ReleaseComObject($excel) | Out-Null
}`
    },
    'csv-ps': {
      engine: 'powershell',
      template: '{{_json}}',
      script: `Get-ChildItem $InputFolder -Filter *.csv | ForEach-Object {
    $file = $_
    Import-Csv -Path $file.FullName -Encoding UTF8 | ForEach-Object {
        $_ | Add-Member -NotePropertyName source -NotePropertyValue $file.Name -PassThru -Force
    }
}`
    },
    'markdown-sections': {
      engine: 'powershell',
      template: 'Document: {{source}}\nSection: {{heading}}\n\n{{body}}',
      script: `Get-ChildItem $InputFolder -Filter *.md | ForEach-Object {
    $file = $_
    $text = Get-Content -Path $file.FullName -Raw -Encoding UTF8
    $sections = $text -split '(?m)^(?=##\s+)'
    $idx = 0
    foreach ($sec in $sections) {
        $trimmed = $sec.Trim()
        if (-not $trimmed) { continue }
        $idx++
        $lines = $trimmed -split "\r?\n", 2
        [PSCustomObject]@{
            source  = $file.Name
            id      = "$($file.BaseName)-$idx"
            heading = ($lines[0] -replace '^#+\s*', '')
            body    = if ($lines.Count -gt 1) { $lines[1].Trim() } else { $trimmed }
        }
    }
}`
    },
    'log-blocks': {
      engine: 'powershell',
      template: 'File: {{source}}\nSeverity: {{level}}\nLine: {{line}}\n\n{{message}}',
      script: `Get-ChildItem $InputFolder -Filter *.log | ForEach-Object {
    $file = $_
    $lineNo = 0
    Get-Content -Path $file.FullName -Encoding UTF8 | ForEach-Object {
        $lineNo++
        if ($_ -match '(ERROR|WARN|CRITICAL|Exception)') {
            [PSCustomObject]@{
                source  = $file.Name
                id      = "$($file.BaseName)-L$lineNo"
                level   = $Matches[1]
                line    = $lineNo
                message = $_
            }
        }
    }
}`
    },
    'python-csv': {
      engine: 'python',
      template: 'Source: {{source}}\nTitle: {{title}}\nDetail: {{detail}}',
      script: `import csv, glob, os
rows = []
for path in sorted(glob.glob(os.path.join(InputFolder, "*.csv"))):
    with open(path, "r", encoding="utf-8-sig", newline="") as f:
        for i, row in enumerate(csv.DictReader(f), start=1):
            row["source"] = os.path.basename(path)
            row.setdefault("id", f"R{i:03d}")
            rows.append(row)
output_records = rows`
    }
  };

  const LAST_PIPELINE_KEY_STORAGE = 'ds.pipeLastKey';

  const pState = {
    // > 0 while pState.pipeline has been replaced but the form still shows the previous pipeline.
    formSyncSuspended: 0,
    // Re-entrancy guard: syncPipelineFromForm() updates dirty UI and desktop window state, which must not re-enter sync.
    syncingForm: false,
    // True while no pipeline is open: the editor is hidden and nothing can be saved or run.
    emptyState: false,
    pipelines: [],
    currentKey: '',
    pipeline: createBlankPipeline(),
    savedSecretNames: new Set(),
    unreadableSecretNames: new Set(),
    pendingSecrets: {},
    runs: [],
    currentRunId: '',
    ownRuns: [],
    ownRunsLoaded: false,
    sessionRun: null,
    sessionRunIds: new Set(),
    previewResult: null,
    inputCheck: null, // the records of the last preview or run, for input-match.js
    runResult: null,
    inlineFiles: [],
    selectedRecordIds: new Set(),
    hiddenColumns: new Set(),
    pinnedColumns: [],
    columnFilters: {},
    tableSort: null,
    resultBranchFilter: '',
    handedRecords: null, // { ids, label }: only these, as the Use side listed them
    previewBranchesStale: false,
    activeSubTab: 'setup',
    selectedRecordIndex: -1,
    flowVisible: true,
    pendingScriptConfirm: null,
    scriptFileTarget: null,
    abortController: null,
    initialized: false,
    starting: false, // the first load: the blank pipeline held until then is not a draft of the user's
    listLoaded: false,
    profileCache: new Map(),
    openSteps: new Set(['input', 'decision', 'post']),
    expandedPostActions: new Set(),
    folders: [],
    expandedFolders: loadExpandedPipelineFolders(),
    expandedPipelines: loadExpandedPipelines(),
    openedPipeline: '', // the open pipeline shows its profiles without being expanded by hand
    newDraftFolder: '',
    runScope: localStorage.getItem('ds.pipeRunScope') || 'post',
    view: localStorage.getItem('ds.pipeView') === 'outline' ? 'outline' : 'canvas',
    flowDir: localStorage.getItem('ds.pipeFlowDir') === 'lr' ? 'lr' : 'tb',
    canvasDetail: localStorage.getItem('ds.pipeDetail') === '1',
    sel: { kind: 'step', step: 'decision' },
    canvasRoot: '',
    canvasOpen: new Set(),
    canvasClosed: new Set(),
    drawerOpen: false,
    trail: null,
    dragPath: null,
    minimapScale: 0,
    lastIssues: [],
    tplSuggest: null,
    tplAssistInstalled: false,
    centerPending: true,
    listSettledKey: '', // key|root|dir whose too-wide flow is settled: forced to the list once, or the diagram was chosen
    zoom: 1,
    canvasCompact: false, // nodes folded to two lines so text stays readable instead of shrinking below 90%
    hoveredVar: '',
    pinnedVar: '',
    fullscreen: false,
    pan: null,
    editorInspectorOpen: localStorage.getItem('ds.pipeEditorInspector') !== '0',
    editorInspectorView: 'tree',
    editorInspectorIndex: 0,
    editorFind: { open: false, query: '', caseSensitive: false, matches: [], index: -1 },
    editorErrorLines: new Set()
  };

  function loadExpandedPipelineFolders() {
    try {
      const raw = JSON.parse(localStorage.getItem('ds.pipeExpandedFolders') || 'null');
      return Array.isArray(raw) ? new Set(raw) : null;
    } catch {
      return null;
    }
  }

  function saveExpandedPipelineFolders() {
    try {
      localStorage.setItem('ds.pipeExpandedFolders', JSON.stringify([...(pState.expandedFolders || [])]));
    } catch { /* ignore */ }
  }

  function loadExpandedPipelines() {
    try {
      const raw = JSON.parse(localStorage.getItem('ds.pipeExpandedPipelines') || '[]');
      return new Set(Array.isArray(raw) ? raw : []);
    } catch {
      return new Set();
    }
  }

  function saveExpandedPipelines() {
    try {
      localStorage.setItem('ds.pipeExpandedPipelines', JSON.stringify([...(pState.expandedPipelines || [])]));
    } catch { /* ignore */ }
  }

  function createBlankPipeline() {
    return {
      id: 'new-pipeline',
      name: 'New Pipeline',
      description: '',
      profileKey: '',
      input: {
        sourceType: 'folder',
        folderPath: '',
        filePaths: [],
        previousRunId: '',
        previousRouteFilter: '',
        searchPattern: '*.txt;*.md;*.json;*.log;*.csv',
        excludePattern: '*.bak;*.tmp;node_modules;bin;obj;.git',
        includeSubdirectories: false,
        expandStructuredFiles: true,
        minSizeBytes: null,
        maxSizeBytes: 5 * 1024 * 1024,
        modifiedWithinHours: null,
        contentContains: null,
        maxRecords: 500,
        maxCharsPerRecord: 32000
      },
      preprocess: {
        enabled: false,
        engine: 'powershell',
        script: '',
        scriptFile: null,
        timeoutSec: 60,
        contextKind: 'text',
        contextTemplate: ''
      },
      postActions: [],
      tableConfig: { hiddenColumns: [], columnOrder: [], pinnedColumns: [] },
      schedule: { enabled: false, intervalMinutes: 60, mode: 'mock', allowAutoScripts: false },
      concurrency: PIPE_CONCURRENCY_DEFAULT
    };
  }

  // Records judged at the same time. Mirrors PipelineConcurrency.Resolve on the server.
  function pipelineConcurrency(p = pState.pipeline) {
    const n = Number(p?.concurrency);
    if (!Number.isFinite(n) || n <= 0) return PIPE_CONCURRENCY_DEFAULT;
    return Math.min(PIPE_CONCURRENCY_MAX, Math.max(1, Math.round(n)));
  }

  function cloneJson(obj) {
    return JSON.parse(JSON.stringify(obj));
  }

  async function initPipelineWorkspace(preferredKey = '') {
    if (pState.initialized) {
      refreshProfileSelects();
      await ensurePipelineProfilesLoaded();
      return;
    }
    pState.initialized = true;
    pState.starting = true;
    applyRunScopeUi();
    installTemplateAssist();
    installCanvasViewport();
    installConnectorSecretRefresh();
    await Promise.all([loadPipelinesList(), loadPipelineRunsList()]);
    const preferred = preferredKey && pState.pipelines.find(d => d.pipelineKey === preferredKey);
    if (preferred) {
      loadPipelineIntoForm(preferred);
    } else if (!pState.currentKey) {
      openLastPipelineOrEmpty();
      await ensurePipelineProfilesLoaded();
    } else {
      renderPipelineForm();
      await ensurePipelineProfilesLoaded();
    }
    setPipelineView(localStorage.getItem('ds.pipeView') || 'list', { restore: true });
  }

  async function loadPipelinesList() {
    const [pipelines, folders] = await Promise.all([
      api('/api/pipelines').catch(() => null),
      api('/api/pipeline-folders').catch(() => [])
    ]);
    pState.pipelines = pipelines || [];
    pState.folders = folders || [];
    pState.listLoaded = pipelines !== null;
    pState.listTried = true;
    renderPipelineSelect();
  }

  /* Home saved this pipeline: refresh the list and the open copy, unless it holds unsaved edits. */
  async function refreshSavedPipeline(key) {
    await loadPipelinesList();
    renderPipelineTree();
    const doc = pState.pipelines.find(d => d.pipelineKey === key);
    if (doc && pState.currentKey === key && !window.chatPipelineBridge.getContext()?.dirty) loadPipelineIntoForm(doc);
  }

  /* The sidebar list and the profile header need the list before the pipeline view is opened. */
  async function ensurePipelineList() {
    if (!pState.listLoaded) await loadPipelinesList();
    return pState.pipelines;
  }

  async function reloadPipelineList() {
    await loadPipelinesList();
  }

  /* Opens the pipeline view on the given key (or keeps the current one when no key is given). */
  async function openPipelineView(key = '') {
    await initPipelineWorkspace(key);
    if (!key && pState.emptyState) {
      openLastPipelineOrEmpty();
      return true;
    }
    if (!key || key === pState.currentKey) {
      requestAnimationFrame(() => {
        const s = document.getElementById('pipelineFlowSvg');
        if (s && typeof fitFlowTexts === 'function') fitFlowTexts(s);
      });
      return true;
    }
    if (!(await confirmLeavePipeline())) return false;
    if (!pState.listLoaded) await loadPipelinesList();
    const found = pState.pipelines.find(d => d.pipelineKey === key);
    if (found) loadPipelineIntoForm(found);
    else showToast(t('pipe.notFound', { key }), true);
    requestAnimationFrame(() => {
      const s = document.getElementById('pipelineFlowSvg');
      if (s && typeof fitFlowTexts === 'function') fitFlowTexts(s);
    });
    return true;
  }

  async function newPipelineFromSidebar(folder = '') {
    if (state?.view !== 'pipeline' && typeof navigateTo === 'function' && !(await navigateTo('pipeline'))) return;
    if (!(await confirmLeavePipeline())) return;
    pState.newDraftFolder = typeof folder === 'string' ? folder : '';
    createNewPipelineDraft();
    window.showPipelineSide?.('edit');
  }

  /* From a profile no pipeline uses yet: a new draft that already judges with it. */
  async function newPipelineForProfile(profileKey) {
    if (!(await navigateTo('pipeline')) || !(await confirmLeavePipeline())) return;
    pState.newDraftProfile = profileKey || '';
    createNewPipelineDraft();
    window.showPipelineSide?.('edit');
  }

  function openPipelineProfile(explicitKey = '') {
    const key = explicitKey || document.getElementById('pipeProfileSelect')?.value || pState.pipeline.profileKey;
    if (!key) return;
    if (pState.currentKey) {
      openProfileFromPipeline(key, pState.currentKey);
    } else if (typeof navigateTo === 'function') {
      navigateTo('profile', key);
    }
  }

  function walkAllPostActions(actions, fn, parent = null) {
    for (const act of actions || []) {
      fn(act, parent);
      if (act?.postActions?.length) {
        walkAllPostActions(act.postActions, fn, act);
      }
    }
  }

  /** needsProfile marks an AI branch whose profile is not chosen yet. It lives in the editor only: saving is refused
      until a profile is chosen, because a saved branch without a profile skips AI. */
  function branchSkipsAi(b) {
    return !!b && !b.profileKey && !b.needsProfile;
  }

  function branchDestText(b) {
    if (branchSkipsAi(b)) return t('pipe.branchSkipBadge');
    return b.profileKey ? profileDisplayName(b.profileKey) : t('pipe.chkNoProfile');
  }

  /** The default branch is evaluated last wherever it stands, so it is shown last too. */
  function defaultBranchesLast(branches) {
    return [...branches.filter(b => !b.condition?.isDefault), ...branches.filter(b => b.condition?.isDefault)];
  }

  function canMoveBranch(idx, delta) {
    const branches = pState.pipeline.branches || [];
    const [from, to] = [branches[idx], branches[idx + delta]];
    return !!from && !!to && !from.condition?.isDefault && !to.condition?.isDefault;
  }

  function branchMoveButtonsHtml(idx, cls) {
    if (pState.pipeline.branches?.[idx]?.condition?.isDefault) return '';
    const btn = (delta, label, mark) => `<button type="button" class="${cls}" title="${esc(t(label))}" aria-label="${esc(t(label))}" ${canMoveBranch(idx, delta) ? '' : 'disabled'} onclick="movePipelineBranch(${idx}, ${delta})">${mark}</button>`;
    return btn(-1, 'pipe.branchMoveUp', '▲') + btn(1, 'pipe.branchMoveDown', '▼');
  }

  function isBranchedPipeline(p = pState.pipeline) {
    return Array.isArray(p?.branches) && p.branches.length > 0;
  }

  function parseBranchPath(path) {
    const s = String(path ?? '');
    const m = /^b(\d+)(?:\.(.*))?$/.exec(s);
    if (!m) return null;
    return { branchIdx: Number(m[1]), rest: m[2] || '' };
  }

  function isBranchNodePath(path) {
    return /^b\d+$/.test(String(path ?? ''));
  }

  function getBranchByPath(path) {
    const parsed = parseBranchPath(path);
    if (!parsed) return null;
    return pState.pipeline?.branches?.[parsed.branchIdx] || null;
  }

  function branchIdForPath(path) {
    return getBranchByPath(path)?.id || null;
  }

  function findPostActionById(actions, id, parent = null) {
    for (const act of actions || []) {
      if (act.id === id) return { action: act, parent };
      if (act.postActions?.length) {
        const hit = findPostActionById(act.postActions, id, act);
        if (hit) return hit;
      }
    }
    return null;
  }

  function findPipelinePostActionById(id) {
    const p = pState.pipeline || {};
    if (isBranchedPipeline(p)) {
      for (let bi = 0; bi < p.branches.length; bi++) {
        const b = p.branches[bi];
        const hit = findPostActionById(b.postActions || [], id, null);
        if (hit) return { ...hit, branch: b, branchIdx: bi };
      }
    }
    const top = findPostActionById(p.postActions || [], id, null);
    return top ? { ...top, branch: null, branchIdx: -1 } : null;
  }

  function getActionListAndIndex(path) {
    const parsed = parseBranchPath(path);
    let list;
    let parts;
    if (parsed) {
      const branch = pState.pipeline?.branches?.[parsed.branchIdx];
      if (!branch || !parsed.rest) return { list: null, idx: -1, parent: null };
      branch.postActions = branch.postActions || [];
      list = branch.postActions;
      parts = parsed.rest.split('.').filter(Boolean).map(Number);
    } else {
      list = pState.pipeline.postActions || [];
      parts = String(path ?? '').split('.').filter(Boolean).map(Number);
    }
    if (!parts.length || parts.some(Number.isNaN)) return { list: null, idx: -1, parent: null };
    let parent = null;
    for (let i = 0; i < parts.length - 1; i++) {
      parent = list[parts[i]];
      if (!parent) return { list: null, idx: -1, parent: null };
      parent.postActions = parent.postActions || [];
      list = parent.postActions;
    }
    const idx = parts[parts.length - 1];
    return { list, idx, parent };
  }

  function getActionByPath(path) {
    const { list, idx } = getActionListAndIndex(path);
    return list && idx >= 0 ? list[idx] || null : null;
  }

  function extractPipelineProfiles(doc) {
    const p = doc?.pipeline || {};
    const byKey = new Map();
    const add = (key, role, detail = '') => {
      if (!key) return;
      const resolved = profileNodes.get(key.toLowerCase())?.path || key;
      if (!byKey.has(resolved)) byKey.set(resolved, { key: resolved, role, detail });
    };
    const hasBranches = Array.isArray(p.branches) && p.branches.length > 0;
    if (hasBranches) {
      for (const b of p.branches) {
        if (b?.profileKey) add(b.profileKey, 'branch', b.label || b.id || '');
        walkAllPostActions(b?.postActions || [], a => {
          if (a?.actionType?.toLowerCase() === 'profile' && a.targetProfileKey) add(a.targetProfileKey, 'chain', a.label || a.id || '');
        });
      }
    } else if (p.profileKey) {
      add(p.profileKey, 'main', '');
    }
    walkAllPostActions(p.postActions || [], a => {
      if (a?.actionType?.toLowerCase() === 'profile' && a.targetProfileKey) add(a.targetProfileKey, 'chain', a.label || a.id || '');
    });
    return [...byKey.values()];
  }

  // API updates replace the array. Build both directions once per saved snapshot.
  let indexedPipelines, indexedTree;
  const profileNodes = new Map();
  const profileUsers = new Map();
  const pipelineProfiles = new Map();
  function indexReferences() {
    if (indexedPipelines === pState.pipelines && indexedTree === state.tree) return;
    indexedTree = state.tree;
    profileNodes.clear();
    const aliases = new Map();
    function visit(nodes) {
      for (const node of nodes) {
        if (node.kind === 'folder') visit(node.children || []);
        else {
          profileNodes.set(node.path.toLowerCase(), node);
          // The engine also accepts a short profile id or file name.
          for (const id of [node.profileId, node.path.split('/').pop()]) {
            if (id && !aliases.has(id.toLowerCase())) aliases.set(id.toLowerCase(), node);
          }
        }
      }
    }
    visit(indexedTree);
    for (const [id, node] of aliases) if (!profileNodes.has(id)) profileNodes.set(id, node);
    indexedPipelines = pState.pipelines;
    profileUsers.clear();
    pipelineProfiles.clear();
    for (const doc of indexedPipelines) {
      const refs = extractPipelineProfiles(doc);
      pipelineProfiles.set(doc, refs);
      for (const { key } of refs) {
        if (!profileUsers.has(key)) profileUsers.set(key, []);
        profileUsers.get(key).push(doc);
      }
    }
  }

  function pipelinesUsingProfile(profileKey) {
    indexReferences();
    return profileUsers.get(profileKey) || [];
  }

  function profileRefMatches(ref, filter) {
    if (!filter) return true;
    if (ref.key.toLowerCase().includes(filter)) return true;
    const prof = profileNodes.get(ref.key.toLowerCase());
    return !!(prof?.name && prof.name.toLowerCase().includes(filter));
  }

  function isPipelineExpanded(path) {
    return pState.expandedPipelines.has(path) || pState.openedPipeline === path;
  }

  function togglePipelineProfiles(path) {
    if (isPipelineExpanded(path)) {
      pState.expandedPipelines.delete(path);
      if (pState.openedPipeline === path) pState.openedPipeline = '';
    } else pState.expandedPipelines.add(path);
    saveExpandedPipelines();
    renderPipelineTree();
  }

  /* Sidebar tree: folders (including empty ones) + pipelines, same look as the profile tree. */
  function buildPipelineTreeNodes() {
    const root = { children: [] };
    const folderNodes = new Map([['', root]]);
    const ensureFolder = path => {
      if (folderNodes.has(path)) return folderNodes.get(path);
      const idx = path.lastIndexOf('/');
      const parent = ensureFolder(idx >= 0 ? path.slice(0, idx) : '');
      const node = { kind: 'folder', name: idx >= 0 ? path.slice(idx + 1) : path, path, children: [] };
      parent.children.push(node);
      folderNodes.set(path, node);
      return node;
    };
    for (const f of pState.folders || []) ensureFolder(f);
    for (const doc of pState.pipelines) {
      const folder = doc.folderPath || '';
      ensureFolder(folder).children.push({ kind: 'pipeline', name: doc.pipeline?.name || doc.pipelineKey, path: doc.pipelineKey, doc });
    }
    const sortNodes = nodes => {
      nodes.sort((a, b) => (a.kind === b.kind ? 0 : a.kind === 'folder' ? -1 : 1) || a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }));
      nodes.forEach(n => n.children && sortNodes(n.children));
    };
    sortNodes(root.children);
    return root.children;
  }

  function pipelineNodeMatches(node, filter) {
    if (!filter) return true;
    if (node.name.toLowerCase().includes(filter) || node.path.toLowerCase().includes(filter)) return true;
    if (node.kind === 'folder') return node.children.some(c => pipelineNodeMatches(c, filter));
    return pipelineProfiles.get(node.doc).some(r => profileRefMatches(r, filter));
  }

  function isPipelineFolderExpanded(path) {
    // First visit (nothing saved yet): every folder starts open.
    return pState.expandedFolders ? pState.expandedFolders.has(path) : true;
  }

  function togglePipelineFolder(path) {
    if (!pState.expandedFolders) pState.expandedFolders = new Set(pState.folders || []);
    if (pState.expandedFolders.has(path)) pState.expandedFolders.delete(path);
    else pState.expandedFolders.add(path);
    saveExpandedPipelineFolders();
    renderPipelineTree();
  }

  function expandPipelineFolderPath(path) {
    if (!path) return;
    if (!pState.expandedFolders) pState.expandedFolders = new Set(pState.folders || []);
    const parts = path.split('/');
    for (let i = 1; i <= parts.length; i++) pState.expandedFolders.add(parts.slice(0, i).join('/'));
    saveExpandedPipelineFolders();
  }

  function renderPipelineTreeNodes(nodes, depth, filter, onView) {
    const icons = typeof TREE_ICONS !== 'undefined' ? TREE_ICONS : {};
    let html = '';
    for (const node of nodes) {
      if (!pipelineNodeMatches(node, filter)) continue;
      const indent = depth * 14 + 8;
      const safePath = esc(node.path);
      if (node.kind === 'folder') {
        const expanded = filter ? true : isPipelineFolderExpanded(node.path);
        html += `<div class="tree-item tree-folder" style="padding-left:${indent}px;" role="treeitem" tabindex="0" aria-expanded="${expanded}" data-tree-kind="folder" data-tree-path="${safePath}" onclick="togglePipelineFolder('${jsAttr(safePath)}')">
            <span class="tree-caret ${expanded ? 'is-open' : ''}" aria-hidden="true">${icons.chevron || ''}</span>
            <span class="tree-label" title="${esc(node.name)}">${esc(node.name)}</span>
            <span class="tree-row-actions" onclick="event.stopPropagation()">
              <button class="tree-mini-btn" title="${esc(t('pipe.newInFolder'))}" aria-label="${esc(t('pipe.newInFolder'))}" onclick="newPipelineFromSidebar('${jsAttr(safePath)}')">${icons.plus || '+'}</button>
              <button class="tree-mini-btn" title="${esc(t('tree.newSubfolder'))}" aria-label="${esc(t('tree.newSubfolder'))}" onclick="openCreateFolderModal('${jsAttr(safePath)}', 'pipeline')">${icons.folderPlus || ''}</button>
              <button class="tree-mini-btn" title="${esc(t('tree.renameFolder'))}" aria-label="${esc(t('tree.renameFolder'))}" onclick="openRenameFolderModal('${jsAttr(safePath)}', 'pipeline')">${icons.pencil || ''}</button>
              <button class="tree-mini-btn" title="${esc(t('tree.deleteFolder'))}" aria-label="${esc(t('tree.deleteFolder'))}" onclick="confirmDeleteFolder('${jsAttr(safePath)}', 'pipeline')">${icons.trash || ''}</button>
            </span>
          </div>`;
        if (expanded && node.children.length) html += renderPipelineTreeNodes(node.children, depth + 1, filter, onView);
      } else {
        const selected = onView && node.path === pState.currentKey;
        const sched = node.doc?.pipeline?.schedule?.enabled;
        const refs = pipelineProfiles.get(node.doc);
        const hasRefs = refs.length > 0;
        const refFilterHit = filter && refs.some(r => profileRefMatches(r, filter));
        const expanded = hasRefs && (refFilterHit || isPipelineExpanded(node.path));
        const toggleLabel = t('pipe.toggleProfiles', { count: refs.length });
        const caretHtml = hasRefs
          ? `<button type="button" class="tree-caret tree-caret-btn ${expanded ? 'is-open' : ''}" title="${esc(toggleLabel)}" aria-label="${esc(toggleLabel)}" aria-expanded="${expanded}" onclick="event.stopPropagation(); togglePipelineProfiles('${jsAttr(safePath)}')">${icons.chevron || ''}</button>`
          : '';
        html += `<div class="tree-item ${selected ? 'selected' : ''}" role="treeitem" tabindex="0" aria-selected="${selected}" data-tree-kind="pipeline" data-tree-path="${safePath}" style="padding-left:${indent}px;" onclick="navigateTo('pipeline', '${jsAttr(safePath)}')">
            <span class="tree-icon tree-icon-pipeline" aria-hidden="true">${icons.pipeline || ''}</span>
            <span class="tree-label" title="${esc(node.name)}&#10;${safePath}">${esc(node.name)}</span>
            ${sched ? `<span class="tree-meta" title="${esc(t('pipe.schedOnTitle'))}">⏱</span>` : ''}
            <span class="tree-row-actions" onclick="event.stopPropagation()">
              <button class="tree-mini-btn" title="${esc(t('common.duplicate'))}" aria-label="${esc(t('common.duplicate'))}" onclick="openTransferProfileModal('duplicate', '${jsAttr(safePath)}', 'pipeline')">${icons.copy || ''}</button>
              <button class="tree-mini-btn" title="${esc(t('tree.move'))}" aria-label="${esc(t('tree.move'))}" onclick="openTransferProfileModal('move', '${jsAttr(safePath)}', 'pipeline')">${icons.move || ''}</button>
              <button class="tree-mini-btn" title="${esc(t('common.delete'))}" aria-label="${esc(t('common.delete'))}" onclick="confirmDeletePipelineKey('${jsAttr(safePath)}')">${icons.trash || ''}</button>
            </span>
            ${caretHtml}
          </div>`;
        if (expanded) {
          const childIndent = indent + 27; // Lines up with the pipeline's name; the guide line sits under its icon.
          for (const ref of refs) {
            if (refFilterHit && !profileRefMatches(ref, filter)) continue;
            const profNode = profileNodes.get(ref.key.toLowerCase());
            const profName = profNode?.name || ref.key;
            const missing = !profNode;
            const profSelected = state?.view === 'profile' && state?.selectedKey === ref.key && state?.pipelineOrigin?.key === node.path;
            const roleKey = ref.role === 'branch' ? 'pipe.roleBranch' : ref.role === 'chain' ? 'pipe.roleChain' : 'pipe.roleMain';
            const showRole = refs.length > 1 || ref.role !== 'main';
            const roleTag = missing
              ? `<span class="tree-meta tree-ref-missing">${esc(t('pipe.profileMissing'))}</span>`
              : (showRole ? `<span class="tree-meta tree-ref-role">${esc(t(roleKey))}</span>` : '');
            const users = missing ? 0 : pipelinesUsingProfile(profNode.path || ref.key).length;
            const sharedTag = users > 1
              ? `<span class="tree-meta tree-ref-shared" title="${esc(t('pipe.sharedTitle', { count: users }))}">${esc(t('pipe.shared', { count: users }))}</span>` : '';
            const safeProfKey = esc(ref.key);
            const clickAttr = missing
              ? ''
              : `onclick="openProfileFromPipeline('${jsAttr(safeProfKey)}', '${jsAttr(safePath)}')"`;
            const titleText = missing
              ? `${ref.key}\n${t('pipe.profileMissing')}`
              : `${profName}\n${ref.key}${ref.detail ? `\n(${ref.detail})` : ''}`;
            html += `<div class="tree-item tree-child-profile ${profSelected ? 'selected' : ''} ${missing ? 'is-missing' : ''}" role="treeitem" tabindex="0" aria-selected="${profSelected}"${missing ? ' aria-disabled="true"' : ''} data-tree-kind="child-profile" data-tree-path="${safePath}::${safeProfKey}" style="padding-left:${childIndent}px; --tree-guide:${indent + 10}px;" ${clickAttr}>
                <span class="tree-icon tree-icon-profile" aria-hidden="true">${icons.profile || ''}</span>
                <span class="tree-label" title="${esc(titleText)}">${esc(profName)}</span>
                ${roleTag}${sharedTag}
              </div>`;
          }
        }
      }
    }
    return html;
  }

  function renderPipelineTree() {
    indexReferences();
    const el = document.getElementById('pipelineTree');
    if (!el) return;
    const filter = (document.getElementById('treeFilterInput')?.value || '').trim().toLowerCase();
    const onView = state?.view === 'pipeline';
    let html = '';
    if (pState.initialized && !pState.starting && !pState.currentKey && !pState.emptyState) {
      html += `<div class="tree-item ${onView ? 'selected' : ''}" role="treeitem" tabindex="0" aria-selected="${onView}" data-tree-kind="pipeline-draft" style="padding-left:8px;">
          <span class="tree-icon tree-icon-pipeline" aria-hidden="true">${typeof TREE_ICONS !== 'undefined' ? TREE_ICONS.pipeline : ''}</span>
          <span class="tree-label">${esc(pState.pipeline.name || t('pipe.draftOption'))}</span>
          <span class="tree-meta">${esc(t('pipe.draftBadge'))}</span>
        </div>`;
    }
    html += renderPipelineTreeNodes(buildPipelineTreeNodes(), 0, filter, onView);
    // Still loading is not the same as having none.
    el.innerHTML = html || (pState.listTried ? `<div class="muted small" style="padding:14px;">${esc(t(filter ? 'tree.noMatch' : 'pipe.noneYet'))}</div>` : '');
    window.updateSidebarSearchVisibility?.();
  }

  function collectPipelineFolderPaths() {
    const set = new Set(pState.folders || []);
    for (const doc of pState.pipelines) if (doc.folderPath) set.add(doc.folderPath);
    return [...set].sort((a, b) => a.localeCompare(b));
  }

  /* Called from the shared folder / transfer modals in app.js (scope "pipeline"). */
  async function submitPipelineFolderChange(mode, sourcePath, value) {
    if (mode === 'create') {
      const res = await api('/api/pipeline-folders', { method: 'POST', body: JSON.stringify({ path: value }) });
      pState.folders = res.folders || [];
      expandPipelineFolderPath(res.path);
      renderPipelineTree();
      return res.path;
    }
    // Unsaved edits stay unsaved: the rename moves the saved file, not the draft in the form.
    const wasDirty = isPipelineDirty();
    const res = await api('/api/pipeline-folders/rename', {
      method: 'POST',
      body: JSON.stringify({ sourcePath, targetPath: value })
    });
    pState.folders = res.folders || [];
    pState.pipelines = res.pipelines || pState.pipelines;
    notifyWindowsTaskCleanup(res);
    if (pState.currentKey && pState.currentKey.startsWith(sourcePath + '/')) {
      changePipelineKey(res.path + pState.currentKey.slice(sourcePath.length));
      // The file moved on disk: undo must not bring back the old folder in the key.
      rebasePipelineHistory(() => {
        setVal('pipelineKeyInput', pState.currentKey);
        if (wasDirty) updatePipelineDirtyUi();
        else markPipelineClean();
      });
      renamePipelineHistoryKeys(sourcePath, res.path);
    }
    expandPipelineFolderPath(res.path);
    renderPipelineSelect();
    return res.path;
  }

  async function deletePipelineFolder(path) {
    const res = await api(`/api/pipeline-folders?path=${encodeURIComponent(path)}&recursive=true`, { method: 'DELETE' });
    pState.folders = res.folders || [];
    pState.pipelines = res.pipelines || [];
    if (pState.currentKey && pState.currentKey.startsWith(path + '/')) {
      enterPipelineEmptyState();
    } else {
      renderPipelineSelect();
    }
    notifyWindowsTaskCleanup(res);
  }

  /* Deleting, moving or renaming a pipeline removes the Windows task this app registered for its old key. */
  function notifyWindowsTaskCleanup(res) {
    if (res?.windowsTaskWarning) showToast(t('pipe.winCleanupFailed', { msg: res.windowsTaskWarning }), true);
    else if (res?.windowsTaskRemoved) showToast(t('pipe.winCleanupDone'));
  }

  async function submitPipelineTransfer(mode, sourceKey, targetKey) {
    const endpoint = mode === 'duplicate' ? '/api/pipelines/duplicate' : '/api/pipelines/move';
    // A copy opens in the editor, so unsaved edits need the same question as opening another pipeline.
    if ((mode === 'duplicate' || sourceKey === pState.currentKey) && !(await confirmLeavePipeline())) return null;
    const res = await api(endpoint, { method: 'POST', body: JSON.stringify({ sourceKey, targetKey }) });
    pState.pipelines = res.pipelines || pState.pipelines;
    if (res.folders) pState.folders = res.folders;
    expandPipelineFolderPath(res.document.folderPath || '');
    if (mode === 'duplicate' || sourceKey === pState.currentKey) {
      loadPipelineIntoForm(res.document);
      if (typeof navigateTo === 'function' && state?.view !== 'pipeline') await navigateTo('pipeline', res.document.pipelineKey);
    } else {
      renderPipelineSelect();
    }
    notifyWindowsTaskCleanup(res);
    return res.document.pipelineKey;
  }

  function confirmDeletePipelineKey(key) {
    openConfirmModal(t('pipe.deleteTitle', { key }), t('pipe.deleteConfirm'), async () => {
      const res = await api(`/api/pipelines/${encodeURIComponent(key)}`, { method: 'DELETE' });
      pState.pipelines = res.pipelines || [];
      if (key === pState.currentKey) enterPipelineEmptyState();
      else renderPipelineSelect();
      showToast(t('pipe.toastDeleted', { key }));
      notifyWindowsTaskCleanup(res);
    }, { destructive: true });
  }

  async function loadPipelineRunsList() {
    try {
      pState.runs = await api('/api/pipeline-runs?limit=50');
    } catch {
      pState.runs = [];
    }
    renderPipelineRunsSelects();
    await loadOwnPipelineRuns();
  }

  /** The Runs list of the results screen: only runs of the open pipeline. */
  async function loadOwnPipelineRuns() {
    const key = pState.currentKey;
    let runs = [];
    if (key) {
      try {
        runs = await api(`/api/pipeline-runs?limit=50&pipeline=${encodeURIComponent(key)}`);
      } catch { /* the list stays empty */ }
    }
    if (key !== pState.currentKey) return;
    pState.ownRuns = runs || [];
    pState.ownRunsLoaded = true;
    renderPipelineRunsSelects();
    window.renderUse?.();
  }

  /* The results of each pipeline looked at since the app started, so that they are still there on coming back. */
  const keptRuns = new Map();
  const KEPT_RUNS = 12;
  function keepRun() {
    const key = pState.currentKey;
    keptRuns.delete(key);
    // Not while it is still running, and not for a pipeline that was just deleted or renamed.
    if (!key || !pState.runResult || pState.abortController || isForeignRun() || !pState.pipelines.some(d => d.pipelineKey === key)) return;
    keptRuns.set(key, { run: pState.runResult, session: pState.sessionRun, ids: pState.sessionRunIds, tab: pState.drawerOpen ? pState.activeSubTab : '' });
    if (keptRuns.size > KEPT_RUNS) keptRuns.delete(keptRuns.keys().next().value);
  }
  function bringBackRun() {
    const kept = keptRuns.get(pState.currentKey);
    if (!kept) return;
    Object.assign(pState, { runResult: kept.run, currentRunId: kept.run.runId || '', sessionRun: kept.session, sessionRunIds: kept.ids });
    if (kept.tab) switchPipelineSubTab(kept.tab);
  }

  /** Another pipeline was opened: nothing of the previous one's runs may stay selected. */
  function resetPipelineRuns() {
    pState.currentRunId = '';
    pState.ownRuns = [];
    pState.ownRunsLoaded = false;
    pState.sessionRun = null;
    pState.sessionRunIds = new Set();
    renderPipelineRunsSelects();
    loadOwnPipelineRuns();
  }

  /** The open pipeline got a new key (saved under it, or its folder was renamed): the results on screen stay its own. */
  function changePipelineKey(key) {
    if (key === pState.currentKey) return;
    if (pState.runResult?.runId && !isForeignRun()) pState.sessionRunIds.add(pState.runResult.runId);
    pState.currentKey = key;
    pState.ownRuns = [];
    loadOwnPipelineRuns();
  }

  /** True when the results on screen came from another pipeline (opened from the run history of one that is gone).
      Runs made here count as this pipeline's even if it was saved under a new key afterwards. */
  function isForeignRun() {
    const run = pState.runResult;
    if (!run?.pipelineKey || pState.sessionRunIds.has(run.runId)) return false;
    return run.pipelineKey.toLowerCase() !== String(pState.currentKey || pState.pipeline.id || '').toLowerCase();
  }

  /** The run to show on the flow and act on: never another pipeline's, whose action IDs may match by chance. */
  function flowRun() {
    return isForeignRun() ? null : pState.runResult;
  }

  function foreignRunText() {
    const run = pState.runResult;
    return t('pipe.foreignRun', { name: run?.pipelineName || run?.pipelineKey || '' });
  }

  function blockForeignRun() {
    if (!isForeignRun()) return false;
    showToast(foreignRunText(), true);
    return true;
  }

  function renderPipelineSelect() {
    renderPipelineTree();
    if (pState.starting && !pState.currentKey) return; // Nothing is open yet, so there is no name to show.
    const headName = pState.emptyState ? t('pipe.emptyHeading') : (pState.pipeline?.name || t('pipe.draftOption'));
    const title = document.getElementById('pipelineTitle');
    if (title) {
      title.textContent = headName;
      title.title = headName;
    }
    const desc = document.getElementById('pipelineHeadDesc');
    if (desc) desc.textContent = pState.pipeline?.description || '';
    if (state?.view === 'pipeline') {
      document.title = `${headName} — Decision Studio`;
      window.syncDesktopWindowState?.();
    }
    window.renderUse?.();
    window.onPipelineSelectionChanged?.();
    const sel = document.getElementById('pipelineSelect');
    if (!sel) return;
    const opts = [
      `<option value="">${esc(t('pipe.draftOption'))}</option>`,
      ...pState.pipelines.map(doc =>
        `<option value="${esc(doc.pipelineKey)}">${esc(doc.pipeline.name || doc.pipeline.id)} (${esc(doc.pipelineKey)})</option>`)
    ];
    sel.innerHTML = opts.join('');
    sel.value = pState.currentKey || '';
  }

  function renderPipelineRunsSelects() {
    const histSel = document.getElementById('pipelineRunHistorySelect');
    if (histSel) {
      histSel.innerHTML = `<option value="">${esc(t('pipe.latestSession'))}</option>` +
        pState.ownRuns.map(r => `<option value="${esc(r.runId)}">${esc(formatShortTime(r.timestamp))} · ${esc(r.mode || 'mock')} · ${esc(t('pipe.recordsCountUnit', { n: r.processedCount }))}${r.oneOff ? ` · ${esc(t('history.oneOff'))}` : ''}</option>`).join('');
      const cur = pState.currentRunId;
      if (cur && !pState.ownRuns.some(r => r.runId === cur)) {
        const run = pState.runResult?.runId === cur ? pState.runResult : null;
        const name = isForeignRun() ? ` · ${run.pipelineName || run.pipelineKey}` : '';
        histSel.add(new Option(`${run?.timestamp ? formatShortTime(run.timestamp) : cur}${name}`, cur));
      }
      histSel.value = cur || '';
    }

    const prevSel = document.getElementById('pipePrevRunId');
    if (prevSel) {
      // Loading must never change previousRunId: keep the saved id as an option even if the fetched list lacks it,
      // and never auto-assign a run. Only the user changing the select may change it.
      const savedRunId = pState.pipeline.input?.previousRunId || '';
      let html = `<option value="">${esc(t(pState.runs.length ? 'pipe.prevRunUnset' : 'pipe.noPrevRuns'))}</option>` +
        pState.runs.map(r => {
          const ts = formatShortTime(r.timestamp);
          return `<option value="${esc(r.runId)}">${esc(ts)} · ${esc(r.pipelineName || r.runId)} (${r.processedCount})${r.oneOff ? ` · ${esc(t('history.oneOff'))}` : ''}</option>`;
        }).join('');
      if (savedRunId && !pState.runs.some(r => r.runId === savedRunId)) {
        html += `<option value="${esc(savedRunId)}">${esc(savedRunId)}</option>`;
      }
      prevSel.innerHTML = html;
      prevSel.value = savedRunId;
    }
  }

  function formatShortTime(iso) {
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return String(iso || '');
    const p = n => String(n).padStart(2, '0');
    return `${p(d.getMonth() + 1)}/${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}`;
  }

  function getAllProfileItems() {
    const list = [];
    const walk = nodes => {
      for (const n of nodes || []) {
        if (n.kind === 'profile') list.push({ key: n.path, name: n.name });
        else walk(n.children);
      }
    };
    walk(state?.tree || []);
    // A paired chat proposal may reference a profile which has not been saved yet.
    if (state?.dirty && state.doc?.profileKey && !list.some(item => item.key === state.doc.profileKey))
      list.push({ key: state.doc.profileKey, name: state.doc.profile.name || state.doc.profileKey });
    return list;
  }

  function refreshProfileSelects() {
    const profiles = getAllProfileItems();
    const pipeSel = document.getElementById('pipeProfileSelect');
    if (pipeSel) {
      // Never pick one for the user: a wrong profile looks like a finished setting.
      const cur = pState.pipeline.profileKey || '';
      pipeSel.innerHTML = `<option value="" disabled>${esc(t('pipe.pickProfile'))}</option>` + profiles.map(p => `<option value="${esc(p.key)}">${esc(p.name)} (${esc(p.key)})</option>`).join('');
      if (cur && !profiles.some(item => item.key === cur)) pipeSel.add(new Option(cur, cur));
      pipeSel.value = cur;
    }

    const chainSel = document.getElementById('chainModalProfileSelect');
    if (chainSel) {
      chainSel.innerHTML = profiles.map(p => `<option value="${esc(p.key)}">${esc(p.name)} (${esc(p.key)})</option>`).join('');
    }

    updateProfileSummaryLabel();
    const modeBadge = document.getElementById('pipeModeBadge');
    if (modeBadge) {
      const mode = state?.mode || 'mock';
      modeBadge.textContent = mode;
      modeBadge.className = `badge ${mode === 'live' ? 'badge-info' : ''}`;
    }
  }

  function getProfileByKey(key) {
    if (!key) return null;
    if (state?.doc && state.doc.profileKey === key && state.doc.profile) {
      return state.doc.profile;
    }
    return pState.profileCache.get(key) || null;
  }

  async function ensureProfileLoaded(key) {
    if (!key) return null;
    const cached = getProfileByKey(key);
    if (cached) return cached;
    try {
      const doc = await api(`/api/profiles/${encodeKeyPath(key)}`);
      if (doc?.profile) {
        pState.profileCache.set(key, doc.profile);
        return doc.profile;
      }
    } catch {
      // ignore missing/deleted profile
    }
    return null;
  }

  async function ensurePipelineProfilesLoaded() {
    const p = pState.pipeline;
    const keys = new Set();
    if (p?.profileKey) keys.add(p.profileKey);
    for (const b of p?.branches || []) {
      if (b?.profileKey) keys.add(b.profileKey);
      walkAllPostActions(b?.postActions || [], act => {
        if (act?.actionType === 'profile' && act.targetProfileKey) {
          keys.add(act.targetProfileKey);
        }
      });
    }
    walkAllPostActions(p?.postActions || [], act => {
      if (act?.actionType === 'profile' && act.targetProfileKey) {
        keys.add(act.targetProfileKey);
      }
    });
    if (!keys.size) return;
    const loadedForPipe = p;
    await Promise.all(Array.from(keys).map(k => ensureProfileLoaded(k)));
    if (pState.pipeline !== loadedForPipe) return;
    updateProfileSummaryLabel();
    renderStep3DecisionUi();
    renderPostActionsEditor();
    renderPipelineFlowDiagram();
    updateStepSummaries();
  }

  /** Reads these profiles again. The known ones stay in use until the new ones are here, so nothing on screen goes blank. */
  async function reloadProfiles(keys) {
    await Promise.all(keys.map(async key => {
      try {
        const doc = await api(`/api/profiles/${encodeKeyPath(key)}`);
        if (doc?.profile) pState.profileCache.set(key, doc.profile);
      } catch {
        pState.profileCache.delete(key); // Deleted or unreadable by now.
      }
    }));
    await ensurePipelineProfilesLoaded();
  }

  function onPipelineProfileSelectChanged(val) {
    pState.pipeline.profileKey = val || '';
    syncPipelineFromForm();
    renderPostActionsEditor();
    renderPipelineFlowDiagram();
    ensurePipelineProfilesLoaded();
  }

  function updateProfileSummaryLabel() {
    const el = document.getElementById('pipeProfileSummary');
    if (!el) return;
    const key = pState.pipeline.profileKey || '';
    document.getElementById('pipeProfileOpenBtn').disabled = !key;
    if (!key) {
      el.textContent = t('pipe.pickProfileHint');
      return;
    }
    const prof = getProfileByKey(key);
    if (!prof) {
      el.innerHTML = `<span class="muted small">${esc(t('pipe.profileLoading'))} <code class="mono">${esc(key)}</code></span>`;
      return;
    }
    const qHtml = (prof.questions || []).map(q =>
      `<span class="pipe-prof-q-chip"><span class="muted">${esc(q.kind)}</span> <code>${esc(q.name)}</code></span>`
    ).join('');
    const rHtml = (prof.routes || []).map(r =>
      `<span class="badge badge-${esc(r.color || 'info')}">${esc(r.label || r.id)}</span>`
    ).join('');
    el.innerHTML = `
      ${prof.description ? `<div class="pipe-prof-desc">${esc(prof.description)}</div>` : ''}
      <div class="pipe-prof-meta-row">
        <span class="pipe-prof-meta-label">${esc(t('pipe.profileQuestions'))}</span>
        <div class="pipe-prof-meta-chips">${qHtml || '<span class="muted">-</span>'}</div>
      </div>
      <div class="pipe-prof-meta-row">
        <span class="pipe-prof-meta-label">${esc(t('pipe.profileRoutes'))}</span>
        <div class="pipe-prof-meta-chips">${rHtml || '<span class="muted">-</span>'}</div>
      </div>
    `;
  }

  function onPipelineSelectChanged(key) {
    if (!key) {
      createNewPipelineDraft();
      return;
    }
    const found = pState.pipelines.find(d => d.pipelineKey === key);
    if (found) loadPipelineIntoForm(found);
  }

  /* The pipeline view opens the last pipeline the user had open (if it still exists), otherwise the empty state. */
  function rememberLastPipelineKey(key) {
    try {
      if (key) localStorage.setItem(LAST_PIPELINE_KEY_STORAGE, key);
    } catch { /* ignore */ }
  }

  function openLastPipelineOrEmpty() {
    let last = '';
    try { last = localStorage.getItem(LAST_PIPELINE_KEY_STORAGE) || ''; } catch { /* ignore */ }
    const found = last && pState.pipelines.find(d => d.pipelineKey === last);
    if (found) loadPipelineIntoForm(found);
    else enterPipelineEmptyState();
  }

  /* No pipeline open: no draft, no tree entry, no validation. Explicit "new" or "open" leaves this state. */
  function enterPipelineEmptyState() {
    setPipelineEmpty(true);
    withFormSyncSuspended(fillNewPipelineDraftState);
    renderPreviewTable();
    renderPipelineResultsTable();
    renderPostResults();
    renderPipelineLogs();
    applyPipelineSelection();
    markPipelineClean();
    resetPipelineHistory();
    window.renderChatContext?.();
  }

  function setPipelineEmpty(on) {
    pState.emptyState = !!on;
    pState.starting = false;
    const empty = document.getElementById('pipelineEmptyState');
    const shell = document.querySelector('#pipelineWorkspace .pipeline-shell');
    empty?.classList.toggle('hidden', !on);
    shell?.classList.toggle('hidden', on);
    // Header actions that only make sense for an open pipeline: hidden, and the ones that act on it are disabled too.
    for (const sel of ['#pipelineWorkspace .page-actions .split-btn', '#pipelineWorkspace .page-actions .head-mode-switch', '#pipelineWorkspace .pipe-more']) {
      document.querySelectorAll(sel).forEach(el => el.classList.toggle('hidden', !!on));
    }
    for (const id of ['pipelineSaveBtn', 'pipelineDupBtn', 'pipelineDelBtn']) {
      const el = document.getElementById(id);
      if (el) el.disabled = !!on;
    }
    updateScheduleButton();
    if (on) {
      const portable = document.getElementById('pipelinePortableBtn');
      if (portable) portable.disabled = true;
    } else {
      updatePortableButton();
    }
  }

  function createNewPipelineDraft() {
    setPipelineEmpty(false);
    fetchConnectors(true);
    withFormSyncSuspended(fillNewPipelineDraftState);
    if (pState.newDraftFolder) {
      setVal('pipelineKeyInput', `${pState.newDraftFolder}/${pState.pipeline.id}`);
      expandPipelineFolderPath(pState.newDraftFolder);
      pState.newDraftFolder = '';
    }
    renderPreviewTable();
    renderPipelineResultsTable();
    renderPostResults();
    renderPipelineLogs();
    applyPipelineSelection();
    markPipelineClean();
    resetPipelineHistory();
    ensurePipelineProfilesLoaded();
    document.querySelector('#pipelineWorkspace .pipe-more')?.setAttribute('open', '');
    document.getElementById('pipelineMetaMenu')?.setAttribute('open', '');
    window.renderChatContext?.();
  }

  function fillNewPipelineDraftState() {
    keepRun();
    pState.inlineFiles = [];
    pState.currentKey = '';
    pState.pipeline = createBlankPipeline();
    pState.pipeline.profileKey = pState.newDraftProfile || '';
    pState.newDraftProfile = '';
    const folder = pState.newDraftFolder ? `${pState.newDraftFolder}/` : '';
    pState.pipeline.id = freePipelineKey(folder + pState.pipeline.id).slice(folder.length);
    pState.savedSecretNames = new Set();
    pState.unreadableSecretNames = new Set();
    pState.pendingSecrets = {};
    pState.previewResult = null;
    pState.inputCheck = null;
    pState.runResult = null;
    resetPipelineRuns();
    pState.selectedRecordIds.clear();
    pState.hiddenColumns = new Set();
    pState.pinnedColumns = [];
    pState.handedRecords = null;
    pState.columnFilters = {};
    pState.tableSort = null;
    pState.openSteps = new Set(['input', 'decision', 'post']);
    pState.expandedPostActions.clear();
    pState.canvasRoot = '';
    pState.canvasOpen.clear();
    pState.canvasClosed.clear();
    pState.trail = null;
    pState.selectedRecordIndex = -1;
    pState.centerPending = true;
    pState.listSettledKey = '';
    pState.zoom = 1;
    pState.canvasCompact = false;
    pState.sel = { kind: 'step', step: 'input' };
    applyOpenStepsToDom();
    switchPipelineSubTab('setup');
    renderPipelineSelect();
    renderPipelineForm();
  }

  function loadPipelineIntoForm(doc) {
    setPipelineEmpty(false);
    // Only on a change of pipeline: reloading the same one must not undo a collapse.
    if (doc.pipelineKey !== pState.currentKey) pState.openedPipeline = doc.pipelineKey;
    rememberLastPipelineKey(doc.pipelineKey);
    withFormSyncSuspended(() => fillPipelineState(doc));
    renderPreviewTable();
    renderPipelineResultsTable();
    renderPostResults();
    renderPipelineLogs();
    applyPipelineSelection();
    markPipelineClean();
    resetPipelineHistory();
    ensurePipelineProfilesLoaded();
    fetchConnectors(true);
    window.renderChatContext?.();
  }

  /* Swapping in another pipeline: until renderPipelineForm() has filled the form, its inputs still hold the
     previous pipeline. A sync in that window (for example the chat context refresh fired by renderPipelineSelect)
     would copy those stale values over the pipeline just loaded, so form-to-state sync is paused until then. */
  function withFormSyncSuspended(fn) {
    pState.formSyncSuspended++;
    try {
      fn();
    } finally {
      pState.formSyncSuspended--;
    }
  }

  function fillPipelineState(doc) {
    keepRun();
    if (doc.pipelineKey !== pState.currentKey) pState.inlineFiles = []; // They were picked for the other pipeline.
    pState.currentKey = doc.pipelineKey;
    pState.pipeline = cloneJson(doc.pipeline);
    if (isBranchedPipeline()) pState.pipeline.branches = defaultBranchesLast(pState.pipeline.branches);
    pState.pipeline.input = pState.pipeline.input || createBlankPipeline().input;
    pState.pipeline.preprocess = pState.pipeline.preprocess || createBlankPipeline().preprocess;
    pState.pipeline.postActions = pState.pipeline.postActions || [];
    pState.pipeline.tableConfig = pState.pipeline.tableConfig || { hiddenColumns: [], columnOrder: [] };
    pState.pipeline.schedule = pState.pipeline.schedule || { enabled: false, intervalMinutes: 60, mode: 'mock', allowAutoScripts: false };
    pState.savedSecretNames = new Set();
    pState.unreadableSecretNames = new Set();
    pState.pendingSecrets = {};
    fetchPipelineSecrets(doc.pipelineKey);
    pState.hiddenColumns = new Set(pState.pipeline.tableConfig.hiddenColumns || []);
    pState.pinnedColumns = [...(pState.pipeline.tableConfig.pinnedColumns || [])];
    pState.handedRecords = null;
    pState.columnFilters = {};
    pState.tableSort = null;
    pState.previewResult = null;
    pState.inputCheck = null;
    pState.runResult = null;
    resetPipelineRuns();
    pState.selectedRecordIds.clear();
    pState.openSteps = new Set(['input', 'decision', 'post']);
    pState.expandedPostActions.clear();
    pState.canvasRoot = '';
    pState.canvasOpen.clear();
    pState.canvasClosed.clear();
    pState.trail = null;
    pState.selectedRecordIndex = -1;
    pState.centerPending = true;
    pState.listSettledKey = '';
    pState.zoom = 1;
    pState.canvasCompact = false;
    pState.sel = { kind: 'step', step: 'decision' };
    applyOpenStepsToDom();
    switchPipelineSubTab('setup');
    bringBackRun();
    document.getElementById('pipelineMetaMenu')?.removeAttribute('open');
    document.querySelector('#pipelineWorkspace .pipe-more')?.removeAttribute('open');
    renderPipelineSelect();
    renderPipelineForm();
  }

  /* Unsaved-change guard: compare the form against the snapshot taken when it was loaded or saved. */
  function buildRawSnapshot() {
    return JSON.stringify({ key: document.getElementById('pipelineKeyInput')?.value.trim() || '', pipeline: pState.pipeline });
  }
  function pipelineSnapshot() {
    syncPipelineFromForm();
    return buildRawSnapshot();
  }
  function hasPendingSecretChanges() {
    return Object.keys(pState.pendingSecrets || {}).length > 0;
  }
  function isPipelineDirtyRaw() {
    return (pState.savedSnapshot != null && buildRawSnapshot() !== pState.savedSnapshot) || hasPendingSecretChanges();
  }
  function updatePipelineDirtyUi() {
    const dirty = isPipelineDirtyRaw();
    document.getElementById('pipelineDirtyBadge')?.classList.toggle('hidden', !dirty);
    window.renderUse?.();
    const saveBtn = document.getElementById('pipelineSaveBtn');
    if (saveBtn) {
      saveBtn.classList.toggle('is-dirty', dirty);
    }
    updatePortableButton();
    recordPipelineHistory();
    window.syncDesktopWindowState?.();
  }
  function markPipelineClean() {
    pState.savedSnapshot = pipelineSnapshot();
    updatePipelineDirtyUi();
  }

  /* Undo / redo: every edit ends in updatePipelineDirtyUi(), so that is where the history records a snapshot.
     Typing in one text field folds into a single step while the pauses stay short; every other edit is a step
     of its own. Saving keeps the history; loading another pipeline or starting a new draft clears it. */
  const HISTORY_LIMIT = 100;
  const HISTORY_MERGE_MS = 1000;
  const pHistory = { undo: [], redo: [], current: null, lastAt: 0, lastField: null, restoring: false };

  function isTextEditTarget(el) {
    if (!el || el.nodeType !== 1) return false;
    if (el.tagName === 'TEXTAREA') return true;
    if (el.tagName === 'INPUT') return !['checkbox', 'radio', 'button', 'submit', 'reset', 'file', 'color', 'range'].includes(el.type);
    return !!el.closest?.('[contenteditable=""], [contenteditable="true"]');
  }
  function focusedTextField() {
    const el = document.activeElement;
    return isTextEditTarget(el) ? el : null;
  }

  function historySnapshot() {
    return JSON.stringify({ key: document.getElementById('pipelineKeyInput')?.value.trim() || '', pipeline: pState.pipeline });
  }
  function resetPipelineHistory() {
    pHistory.undo = [];
    pHistory.redo = [];
    pHistory.current = historySnapshot();
    pHistory.lastAt = 0;
    pHistory.lastField = null;
    updateHistoryButtons();
  }
  /* Runs fn without recording it, then takes the result as the current state: for changes that only reshape
     the same content (the saved copy coming back from the server). */
  function rebasePipelineHistory(fn) {
    const wasRestoring = pHistory.restoring;
    pHistory.restoring = true;
    try {
      fn();
    } finally {
      pHistory.restoring = wasRestoring;
    }
    if (pHistory.current != null) pHistory.current = historySnapshot();
    pHistory.lastField = null;
  }
  function renamePipelineHistoryKeys(fromFolder, toFolder) {
    const move = snap => {
      const data = JSON.parse(snap);
      if (!data.key.startsWith(fromFolder + '/')) return snap;
      data.key = toFolder + data.key.slice(fromFolder.length);
      return JSON.stringify(data);
    };
    pHistory.undo = pHistory.undo.map(move);
    pHistory.redo = pHistory.redo.map(move);
    // The saved baseline moved with the file too; otherwise undoing every edit would still read as unsaved.
    if (pState.savedSnapshot) pState.savedSnapshot = move(pState.savedSnapshot);
    updatePipelineDirtyUi();
  }
  function recordPipelineHistory() {
    if (pHistory.restoring || pHistory.current == null) return;
    const snap = historySnapshot();
    if (snap === pHistory.current) return;
    const now = Date.now();
    const field = focusedTextField();
    const merge = field && field === pHistory.lastField && now - pHistory.lastAt <= HISTORY_MERGE_MS && pHistory.undo.length;
    if (!merge) {
      pHistory.undo.push(pHistory.current);
      if (pHistory.undo.length > HISTORY_LIMIT) pHistory.undo.shift();
    }
    pHistory.current = snap;
    pHistory.lastAt = now;
    pHistory.lastField = field;
    pHistory.redo = [];
    updateHistoryButtons();
  }
  function restorePipelineSnapshot(snap) {
    const data = JSON.parse(snap);
    pHistory.restoring = true;
    try {
      pState.pipeline = data.pipeline;
      pState.hiddenColumns = new Set(data.pipeline.tableConfig?.hiddenColumns || []);
      pState.pinnedColumns = [...(data.pipeline.tableConfig?.pinnedColumns || [])];
      withFormSyncSuspended(() => {
        renderPipelineForm();
        setVal('pipelineKeyInput', data.key);
      });
      const titleEl = document.getElementById('pipelineTitle');
      if (titleEl) {
        titleEl.textContent = pState.pipeline.name || t('pipe.draftOption');
        titleEl.title = titleEl.textContent;
      }
      applyPipelineSelection();
      renderPipelineFlowDiagram();
      renderPipelineResultsTable();
      updatePipelineDirtyUi();
      window.renderChatContext?.();
    } finally {
      pHistory.restoring = false;
    }
    // Re-read rather than reuse snap: re-rendering the form can normalise values (sizes in KB, for example),
    // and a stale baseline would make the next sync look like a new edit and wipe the redo stack.
    pHistory.current = historySnapshot();
    pHistory.lastAt = 0;
    pHistory.lastField = null;
    updateHistoryButtons();
  }
  function undoPipelineEdit() {
    recordPipelineHistory();
    if (!pHistory.undo.length) return;
    pHistory.redo.push(pHistory.current);
    restorePipelineSnapshot(pHistory.undo.pop());
  }
  function redoPipelineEdit() {
    if (!pHistory.redo.length) return;
    pHistory.undo.push(pHistory.current);
    restorePipelineSnapshot(pHistory.redo.pop());
  }
  function updateHistoryButtons() {
    const u = document.getElementById('pipeUndoBtn');
    const r = document.getElementById('pipeRedoBtn');
    if (u) u.disabled = !pHistory.undo.length;
    if (r) r.disabled = !pHistory.redo.length;
  }
  function isPipelineStudioActive() {
    if (document.getElementById('pipelineWorkspace')?.classList.contains('hidden')) return false;
    const studio = document.getElementById('pipeStudio');
    if (!studio || !studio.getClientRects().length) return false;
    if (document.querySelector('.modal-backdrop:not(.hidden)')) return false;
    return true;
  }
  document.addEventListener('keydown', ev => {
    if (ev.isComposing || ev.altKey || (ev.ctrlKey === ev.metaKey)) return;
    const key = ev.key.toLowerCase();
    const isUndo = key === 'z' && !ev.shiftKey;
    const isRedo = key === 'y' || (key === 'z' && ev.shiftKey);
    if (!isUndo && !isRedo) return;
    // Not offsetParent: the full-screen canvas is position: fixed, which makes offsetParent null.
    if (!isPipelineStudioActive()) return;
    // Text fields keep their own native undo while they have focus. Checkboxes, selects and buttons have none,
    // so the pipeline history handles Ctrl+Z right after toggling one in the inspector.
    if (isTextEditTarget(ev.target)) return;
    ev.preventDefault();
    if (isUndo) undoPipelineEdit(); else redoPipelineEdit();
  });
  window.decisionUndoPipeline = () => {
    if (!isPipelineStudioActive()) return false;
    undoPipelineEdit();
    return true;
  };
  window.decisionRedoPipeline = () => {
    if (!isPipelineStudioActive()) return false;
    redoPipelineEdit();
    return true;
  };
  window.decisionPipelineUpdateState = () => ({ dirty: isPipelineDirty(), running: !!pState.abortController });
  function isPipelineDirty() {
    return (pState.savedSnapshot != null && pipelineSnapshot() !== pState.savedSnapshot) || hasPendingSecretChanges();
  }
  // Reload or close with unsaved pipeline edits, whichever screen is showing (app.js covers the profile editor).
  window.addEventListener('beforeunload', e => {
    if (isPipelineDirty()) {
      e.preventDefault();
      e.returnValue = '';
    }
  });
  function confirmLeavePipeline() {
    if (!isPipelineDirty()) return Promise.resolve(true);
    return new Promise(resolve => {
      openConfirmModal(
        t('unsaved.title'),
        t('unsaved.message', { name: pState.pipeline.name || pState.currentKey || t('pipe.newTitle') }),
        async () => resolve(await saveCurrentPipeline()),
        {
          okLabel: t('unsaved.save'),
          okVariant: 'primary',
          altLabel: t('unsaved.discard'),
          altCallback: () => {
            // Discard means going back to the saved definition, not keeping the edits in the hidden form.
            const saved = pState.pipelines.find(d => d.pipelineKey === pState.currentKey);
            if (saved) loadPipelineIntoForm(saved); else createNewPipelineDraft();
            resolve(true);
          },
          onCancel: () => resolve(false)
        }
      );
    });
  }

  function renderPipelineForm() {
    const p = pState.pipeline;
    renderInlineFilesHint();
    setVal('pipelineNameInput', p.name || '');
    setVal('pipelineKeyInput', pState.currentKey || p.id || '');
    setVal('pipelineDescInput', p.description || '');

    const inp = p.input || {};
    setPipelineSourceType(inp.sourceType || 'folder', false);
    setVal('batchFolderPath', inp.folderPath || '');
    setVal('batchPattern', inp.searchPattern || '*.txt;*.md;*.json;*.log;*.csv');
    setVal('batchExclude', inp.excludePattern ?? '*.bak;*.tmp;node_modules;bin;obj;.git');
    setVal('batchContains', inp.contentContains || '');
    setVal('batchModifiedHours', inp.modifiedWithinHours != null ? String(inp.modifiedWithinHours) : '');
    setVal('batchMinSizeKb', inp.minSizeBytes != null ? String(Math.round(inp.minSizeBytes / 1024)) : '');
    setVal('batchMaxSizeKb', inp.maxSizeBytes != null ? String(Math.round(inp.maxSizeBytes / 1024)) : '5120');
    setVal('batchMaxFiles', String(inp.maxRecords || 500));
    setVal('batchMaxChars', String(inp.maxCharsPerRecord || 32000));
    setChecked('batchRecursive', !!inp.includeSubdirectories);
    setChecked('pipeExpandStructured', inp.expandStructuredFiles !== false);
    setChecked('pipeSplitLong', !!inp.splitLong);
    setVal('pipeFilePathsInput', (inp.filePaths || []).join('\n'));
    setVal('pipePrevRouteFilter', inp.previousRouteFilter || '');
    setVal('pipeConcurrency', String(pipelineConcurrency(p)));
    setVal('pipeImageReadMode', inp.imageReadMode || 'local');
    setVal('pipeImageAiEngine', inp.imageAiEngine || 'claude');
    renderPipelineImageModeUi();

    const pre = p.preprocess || {};
    setChecked('pipePreEnabled', !!pre.enabled);
    setVal('pipePreEngine', pre.engine || 'powershell');
    setVal('pipePreScript', pre.script || '');
    setVal('pipePreTimeout', String(pre.timeoutSec ?? 60));
    setVal('pipeContextKind', pre.contextKind || 'text');
    setVal('pipeContextTemplate', pre.contextTemplate || '');
    onPreprocessEnabledChanged(false);

    const preLlm = pre.llm || {};
    setChecked('pipePreLlmEnabled', !!preLlm.enabled);
    setVal('pipePreLlmEngine', preLlm.engine || 'claude');
    setVal('pipePreLlmModel', preLlm.model || '');
    setVal('pipePreLlmConcurrency', String(preLlm.concurrency ?? 2));
    setVal('pipePreLlmTimeout', String(preLlm.timeoutSec ?? 90));
    setVal('pipePreLlmPrompt', preLlm.prompt || '');
    setVal('pipePreLlmOutputSchema', preLlm.outputSchema ? JSON.stringify(preLlm.outputSchema, null, 2) : '');
    setVal('pipePreLlmOutputField', preLlm.outputField || '');
    setVal('pipePreLlmSystemPrompt', preLlm.systemPrompt || '');
    setVal('pipePreLlmMockOutput', preLlm.mockOutput || '');
    setVal('pipePreLlmNote', preLlm.note || '');
    const schemaErrEl = document.getElementById('pipePreLlmSchemaErr');
    if (schemaErrEl) { schemaErrEl.textContent = ''; schemaErrEl.classList.add('hidden'); }
    onPreprocessLlmEnabledChanged(false);

    const sched = p.schedule || {};
    setChecked('pipeSchedEnabled', !!sched.enabled);
    setChecked('pipeSchedAllowScripts', !!sched.allowAutoScripts);
    setVal('pipeSchedInterval', String(sched.intervalMinutes || 60));
    setVal('pipeSchedMode', sched.mode || 'mock');
    setChecked('pipeNewOnly', !!inp.newOnly?.enabled);
    setVal('pipeNewOnlyKey', inp.newOnly?.keyField || '');
    renderNewOnlyPanel();
    updateScheduleButton();
    updateEnvButton();

    refreshProfileSelects();
    renderStep3DecisionUi();
    renderPipelineRunsSelects();
    renderPreprocessVarChips();
    fetchConnectors();
    renderPostActionsEditor();
    enhanceAllScriptEditors();
    hideWindowsOnlyTemplates();
    if (typeof renderBatchFilterChips === 'function') renderBatchFilterChips();
    updateStepperBadges();
  }

  /* ---- Only what is new (input.newOnly) ---- */

  function renderPipelineImageModeUi() {
    const mode = document.getElementById('pipeImageReadMode')?.value || 'local';
    const srcType = pState.pipeline?.input?.sourceType || 'folder';
    document.getElementById('pipeImageReadSection')?.classList.toggle('hidden', !['folder', 'files'].includes(srcType));
    document.getElementById('pipeImageAiEngineWrap')?.classList.toggle('hidden', mode !== 'ai');
    const warnHost = document.getElementById('pipeOcrWarnHost');
    if (!warnHost) return;
    if (mode !== 'local' || !window.imageUi) { warnHost.innerHTML = ''; return; }
    if (typeof IS_MAC !== 'undefined' && IS_MAC) {
      warnHost.innerHTML = window.imageUi.warningBannerHtml('ocr_unavailable', {
        fallbackAttr: 'onclick="switchPipelineImageModeToAi()"',
        fallbackLabel: t('ocr.switchAi')
      });
      return;
    }
    window.imageUi.getOcrStatus().then(st => {
      if (!st || (document.getElementById('pipeImageReadMode')?.value || 'local') !== 'local') { warnHost.innerHTML = ''; return; }
      if (st.available === false) {
        warnHost.innerHTML = window.imageUi.warningBannerHtml('ocr_unavailable', {
          fallbackAttr: 'onclick="switchPipelineImageModeToAi()"',
          fallbackLabel: t('ocr.switchAi')
        });
      } else if (!st.hasJapanese && getLang() === 'ja') {
        warnHost.innerHTML = window.imageUi.warningBannerHtml('ocr_no_japanese_pack', {
          fallbackAttr: 'onclick="switchPipelineImageModeToAi()"',
          fallbackLabel: t('ocr.switchAi')
        });
      } else {
        warnHost.innerHTML = '';
      }
    });
  }

  function onPipelineImageModeChanged() {
    renderPipelineImageModeUi();
    syncPipelineFromForm();
  }

  function switchPipelineImageModeToAi() {
    setVal('pipeImageReadMode', 'ai');
    onPipelineImageModeChanged();
  }

  window.onPipelineImageModeChanged = onPipelineImageModeChanged;
  window.switchPipelineImageModeToAi = switchPipelineImageModeToAi;

  function syncNewOnlyFromForm(input) {
    const box = document.getElementById('pipeNewOnly');
    if (!box) return;
    const keyField = document.getElementById('pipeNewOnlyKey')?.value.trim() || '';
    if (box.checked) input.newOnly = { enabled: true, ...(keyField ? { keyField } : {}) };
    // Unchecking a saved setting keeps its field; a box that was only tried leaves no trace, so nothing looks unsaved.
    else if (input.newOnly?.enabled) input.newOnly = keyField ? { enabled: false, keyField } : undefined;
  }

  function onNewOnlyChanged() {
    syncPipelineFromForm();
    renderNewOnlyPanel();
    renderPipelineFlowDiagram();
  }

  function newOnlyPath() {
    return `/api/pipelines/new-only/${pState.currentKey.split('/').map(encodeURIComponent).join('/')}`;
  }

  let newOnlyAsked = 0;

  async function renderNewOnlyPanel() {
    const on = !!document.getElementById('pipeNewOnly')?.checked;
    document.getElementById('pipeNewOnlyMore')?.classList.toggle('hidden', !on);
    document.getElementById('pipeSchedRecheck')?.classList.toggle('hidden', on);
    const known = pState.previewResult?.columns || pState.runResult?.columns
      || (pState.pipeline?.preprocess?.enabled ? [] : window.connectorForm?.inputFields() || []);
    const fields = [...new Set([...preLlmFields(), ...known])].filter(c => !c.startsWith('_'));
    const list = document.getElementById('pipeNewOnlyKeyList');
    if (list) list.innerHTML = fields.map(c => `<option value="${esc(c)}"></option>`).join('');

    const text = document.getElementById('pipeNewOnlyMemory');
    const forget = document.getElementById('pipeNewOnlyForget');
    if (!text || !forget) return;
    const show = (message, canForget) => {
      text.textContent = message;
      forget.classList.toggle('hidden', !canForget);
    };
    const asked = ++newOnlyAsked;
    if (!on) return show('', false);
    if (!pState.currentKey) return show(t('pipe.newOnlyUnsaved'), false);
    try {
      const status = await api(newOnlyPath());
      if (asked !== newOnlyAsked) return;
      show(status.remembered ? t('pipe.newOnlyRemembered', { n: status.remembered.toLocaleString() }) : t('pipe.newOnlyEmpty'), status.remembered > 0);
    } catch (e) {
      if (asked === newOnlyAsked) show(t('pipe.newOnlyMemoryError', { msg: e.message }), false);
    }
  }

  function forgetNewOnlyMemory() {
    openConfirmModal(t('pipe.newOnlyForgetTitle'), t('pipe.newOnlyForgetConfirm'), async () => {
      try {
        await api(newOnlyPath(), { method: 'DELETE' });
        showToast(t('pipe.newOnlyForgotten'));
      } catch (e) {
        showToast(t('pipe.newOnlyMemoryError', { msg: e.message }), true);
      }
      renderNewOnlyPanel();
    }, { okLabel: t('pipe.newOnlyForget'), okVariant: 'danger', destructive: true });
  }

  function enableNewOnlyFromSchedule() {
    setChecked('pipeNewOnly', true);
    onNewOnlyChanged();
    showToast(t('pipe.newOnlyTurnedOn'));
  }

  function setVal(id, v) {
    const el = document.getElementById(id);
    if (el) el.value = v;
  }

  function setChecked(id, v) {
    const el = document.getElementById(id);
    if (el) el.checked = !!v;
  }

  function syncPipelineFromForm() {
    if (pState.formSyncSuspended > 0 || pState.syncingForm) return;
    pState.syncingForm = true;
    try {
    const p = pState.pipeline;
    p.name = document.getElementById('pipelineNameInput')?.value.trim() || p.name;
    const rawKey = document.getElementById('pipelineKeyInput')?.value.trim() || '';
    if (rawKey) {
      p.id = rawKey.split('/').pop();
    }
    p.description = document.getElementById('pipelineDescInput')?.value || '';
    const titleEl = document.getElementById('pipelineTitle');
    if (titleEl) {
      // The empty state keeps its own heading; the blank draft behind it is not a pipeline the user opened.
      titleEl.textContent = pState.emptyState ? t('pipe.emptyHeading') : (p.name || t('pipe.draftOption'));
      titleEl.title = titleEl.textContent;
    }
    const headDesc = document.getElementById('pipelineHeadDesc');
    if (headDesc) headDesc.textContent = pState.emptyState ? '' : (p.description || '');
    const profSel = document.getElementById('pipeProfileSelect');
    if (!isBranchedPipeline() && profSel && profSel.value) p.profileKey = profSel.value;

    const minKb = document.getElementById('batchMinSizeKb')?.value;
    const maxKb = document.getElementById('batchMaxSizeKb')?.value;
    const modH = document.getElementById('batchModifiedHours')?.value;
    p.input = p.input || {};
    p.input.folderPath = document.getElementById('batchFolderPath')?.value.trim() || '';
    p.input.searchPattern = document.getElementById('batchPattern')?.value.trim() || '*';
    p.input.excludePattern = document.getElementById('batchExclude')?.value.trim() || '';
    p.input.contentContains = document.getElementById('batchContains')?.value.trim() || null;
    p.input.modifiedWithinHours = modH ? Number(modH) : null;
    p.input.minSizeBytes = minKb && Number(minKb) > 0 ? Math.round(Number(minKb) * 1024) : null;
    p.input.maxSizeBytes = maxKb && Number(maxKb) > 0 ? Math.round(Number(maxKb) * 1024) : 5 * 1024 * 1024;
    p.input.includeSubdirectories = !!document.getElementById('batchRecursive')?.checked;
    p.input.expandStructuredFiles = !!document.getElementById('pipeExpandStructured')?.checked;
    p.input.splitLong = document.getElementById('pipeSplitLong')?.checked || undefined; // Off is not written.
    p.input.maxRecords = Math.min(5000, Math.max(1, Number(document.getElementById('batchMaxFiles')?.value || 500)));
    p.input.maxCharsPerRecord = Math.min(200000, Math.max(500, Number(document.getElementById('batchMaxChars')?.value || 32000)));
    const fileLines = (document.getElementById('pipeFilePathsInput')?.value || '')
      .split(/\r?\n/).map(s => s.trim()).filter(Boolean);
    p.input.filePaths = fileLines;
    p.input.previousRunId = document.getElementById('pipePrevRunId')?.value || '';
    p.input.previousRouteFilter = document.getElementById('pipePrevRouteFilter')?.value.trim() || '';
    const imgMode = document.getElementById('pipeImageReadMode')?.value || 'local';
    p.input.imageReadMode = imgMode === 'local' ? undefined : imgMode;
    p.input.imageAiEngine = imgMode === 'ai' ? (document.getElementById('pipeImageAiEngine')?.value || 'claude') : undefined;
    syncNewOnlyFromForm(p.input);
    const concEl = document.getElementById('pipeConcurrency');
    if (concEl) p.concurrency = pipelineConcurrency({ concurrency: concEl.value });

    p.preprocess = p.preprocess || {};
    p.preprocess.enabled = !!document.getElementById('pipePreEnabled')?.checked;
    p.preprocess.engine = document.getElementById('pipePreEngine')?.value || 'powershell';
    p.preprocess.script = document.getElementById('pipePreScript')?.value || '';
    p.preprocess.timeoutSec = Math.min(3600, Math.max(5, Math.round(Number(document.getElementById('pipePreTimeout')?.value || 60))));
    p.preprocess.contextKind = document.getElementById('pipeContextKind')?.value || 'text';
    p.preprocess.contextTemplate = document.getElementById('pipeContextTemplate')?.value || '';

    const preLlmEnabled = !!document.getElementById('pipePreLlmEnabled')?.checked;
    const preLlmPrompt = document.getElementById('pipePreLlmPrompt')?.value || '';
    const preLlmSchemaRaw = (document.getElementById('pipePreLlmOutputSchema')?.value || '').trim();
    const preLlmErrEl = document.getElementById('pipePreLlmSchemaErr');
    let preLlmSchema = null;
    let preLlmSchemaInvalid = false;
    if (preLlmSchemaRaw) {
      try {
        const parsed = JSON.parse(preLlmSchemaRaw);
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          preLlmSchema = parsed;
        } else {
          preLlmSchemaInvalid = true;
        }
      } catch {
        preLlmSchemaInvalid = true;
      }
    }
    pState.preLlmSchemaInvalid = preLlmEnabled && preLlmSchemaInvalid;
    if (preLlmErrEl) {
      preLlmErrEl.textContent = preLlmSchemaInvalid ? t('pipe.chkBadPreLlmSchema') : '';
      preLlmErrEl.classList.toggle('hidden', !preLlmSchemaInvalid);
    }
    {
      // Start from the stored object so fields without a form control (effort, future fields) survive a sync.
      const base = p.preprocess.llm && typeof p.preprocess.llm === 'object' && !Array.isArray(p.preprocess.llm) ? p.preprocess.llm : null;
      const formTouched = preLlmEnabled || preLlmPrompt.trim() || preLlmSchemaRaw;
      if (base || formTouched) {
        // Copy: history snapshots and the saved snapshot must not share this object.
        const nextLlm = { ...(base || {}) };
        nextLlm.enabled = preLlmEnabled;
        nextLlm.engine = document.getElementById('pipePreLlmEngine')?.value || 'claude';
        nextLlm.prompt = preLlmPrompt;
        nextLlm.timeoutSec = Math.min(1800, Math.max(5, Number(document.getElementById('pipePreLlmTimeout')?.value || 90)));
        const setOrDelete = (key, value) => { if (value) nextLlm[key] = value; else delete nextLlm[key]; };
        setOrDelete('model', (document.getElementById('pipePreLlmModel')?.value || '').trim());
        const concEl2 = document.getElementById('pipePreLlmConcurrency');
        const concRaw = Number(concEl2?.value || 2);
        const conc = Number.isFinite(concRaw) ? Math.min(8, Math.max(1, Math.round(concRaw))) : 2;
        nextLlm.concurrency = conc;
        if (concEl2 && concEl2.value !== '' && String(conc) !== concEl2.value) concEl2.value = String(conc);
        setOrDelete('outputField', (document.getElementById('pipePreLlmOutputField')?.value || '').trim());
        setOrDelete('systemPrompt', (document.getElementById('pipePreLlmSystemPrompt')?.value || '').trim());
        setOrDelete('mockOutput', (document.getElementById('pipePreLlmMockOutput')?.value || '').trim());
        setOrDelete('note', (document.getElementById('pipePreLlmNote')?.value || '').trim());
        if (preLlmSchema) nextLlm.outputSchema = preLlmSchema;
        else if (!preLlmSchemaInvalid) delete nextLlm.outputSchema;
        // else: invalid schema text in the form: keep the last valid stored schema
        const defaults = ['enabled', 'engine', 'prompt', 'timeoutSec', 'concurrency'];
        const hasContent = nextLlm.enabled || Object.entries(nextLlm).some(([k, v]) =>
          !defaults.includes(k) && v != null && v !== '' && !(typeof v === 'object' && !Object.keys(v).length)) ||
          String(nextLlm.prompt || '').trim();
        if (hasContent) p.preprocess.llm = nextLlm;
        else delete p.preprocess.llm;
      }
    }

    p.tableConfig = p.tableConfig || {};
    p.tableConfig.hiddenColumns = Array.from(pState.hiddenColumns);
    p.tableConfig.pinnedColumns = [...pState.pinnedColumns];

    p.schedule = p.schedule || {};
    p.schedule.enabled = !!document.getElementById('pipeSchedEnabled')?.checked;
    p.schedule.allowAutoScripts = !!document.getElementById('pipeSchedAllowScripts')?.checked;
    const intervalEl = document.getElementById('pipeSchedInterval');
    const intervalRaw = intervalEl ? String(intervalEl.value).trim() : '';
    const intervalNum = Number(intervalRaw);
    const intervalOk = !intervalEl || (intervalRaw !== '' && Number.isInteger(intervalNum) && intervalNum >= 1 && intervalNum <= 10080);
    if (intervalEl) {
      intervalEl.classList.toggle('is-invalid', !intervalOk);
      intervalEl.setAttribute('aria-invalid', intervalOk ? 'false' : 'true');
    }
    // An invalid value is never saved: keep the last valid interval and flag the field.
    if (intervalEl && intervalOk) p.schedule.intervalMinutes = intervalNum;
    else if (!Number.isInteger(p.schedule.intervalMinutes) || p.schedule.intervalMinutes < 1) p.schedule.intervalMinutes = 60;
    p.schedule.mode = document.getElementById('pipeSchedMode')?.value || 'mock';
    updateScheduleButton();
    updateEnvButton();

    updateProfileSummaryLabel();
    updateStepperBadges();
    renderPreprocessVarChips();
    syncCodeHighlight(document.getElementById('pipePreScript'));
    renderPipelineFlowDiagram();
    updatePipelineDirtyUi();
    } finally {
      pState.syncingForm = false;
    }
  }

  function setPipelineSourceType(srcType, sync = true) {
    pState.pipeline.input = pState.pipeline.input || {};
    pState.pipeline.input.sourceType = srcType;
    // Only a click picks a default: loading a saved pipeline must not change it.
    if (srcType === 'connector' && sync) pState.pipeline.input.connector = pState.pipeline.input.connector || { id: 'excel', settings: {} };
    document.querySelectorAll('.pipe-src-btn').forEach(b => {
      b.classList.toggle('active', b.dataset.src === srcType);
    });
    document.querySelectorAll('.pipe-src-panel').forEach(panel => {
      panel.classList.toggle('hidden', panel.id !== `pipeSrcPanel-${srcType}`);
    });
    renderPipelineImageModeUi();
    renderConnectorInputPanel();
    if (srcType === 'script') {
      const preChk = document.getElementById('pipePreEnabled');
      if (preChk && !preChk.checked) {
        preChk.checked = true;
        onPreprocessEnabledChanged(false);
      }
    }
    if (sync) {
      syncPipelineFromForm();
      renderPipelineFlowDiagram();
    }
  }

  function onPreprocessEnabledChanged(sync = true) {
    const enabled = !!document.getElementById('pipePreEnabled')?.checked || pState.pipeline.input?.sourceType === 'script';
    document.getElementById('pipePreScriptBox')?.classList.toggle('hidden', !enabled);
    if (sync) {
      syncPipelineFromForm();
      renderPipelineFlowDiagram();
    }
  }

  function onPreprocessLlmEnabledChanged(sync = true) {
    const enabled = !!document.getElementById('pipePreLlmEnabled')?.checked;
    document.getElementById('pipePreLlmBox')?.classList.toggle('hidden', !enabled);
    if (sync) {
      syncPipelineFromForm();
      renderPipelineFlowDiagram();
    }
  }

  function applyPreprocessScriptTemplate(tplId) {
    const tpl = PIPELINE_SCRIPT_TEMPLATES[tplId];
    if (!tpl) return;
    setChecked('pipePreEnabled', true);
    setVal('pipePreEngine', tpl.engine);
    setVal('pipePreScript', tpl.script);
    if (tpl.template) setVal('pipeContextTemplate', tpl.template);
    onPreprocessEnabledChanged(true);
    syncCodeEditorModalFromState();
  }

  function insertTemplateField(fieldName) {
    const ta = document.getElementById('pipeContextTemplate');
    if (!ta) return;
    insertTextAtCursor(ta, `{{${fieldName}}}`);
    syncPipelineFromForm();
  }

  /** Record fields the Step 2 LLM extraction adds, known from its settings before any run. */
  function preLlmFields() {
    const llm = pState.pipeline?.preprocess?.llm;
    if (!llm?.enabled) return [];
    const out = Object.keys(llm.outputSchema?.properties || {});
    const field = (llm.outputField || '').trim() || (llm.outputSchema ? '' : 'llmOutput');
    if (field && !out.includes(field)) out.push(field);
    return out;
  }

  /** Extracted fields the template leaves out. A blank template and {{_json}} already pass every field. */
  function unusedPreLlmFields() {
    const tpl = pState.pipeline?.preprocess?.contextTemplate || '';
    if (!tpl.trim()) return [];
    const used = new Set();
    for (const m of tpl.matchAll(/\{\{\s*([^{}]+?)\s*\}\}/g)) {
      used.add(m[1].toLowerCase());
      used.add(m[1].split('.')[0].toLowerCase());
    }
    const llm = pState.pipeline.preprocess.llm;
    const whole = (llm?.outputField || '').trim().toLowerCase();
    if (used.has('_json') || (whole && used.has(whole))) return [];
    return preLlmFields().filter(f => f.toLowerCase() !== whole && !used.has(f.toLowerCase()));
  }

  function renderTemplateFieldChips() {
    const box = document.getElementById('pipeFieldChips');
    if (!box) return;
    const extracted = preLlmFields();
    const token = f => `<code>{{${esc(f)}}}</code>`;
    const known = pState.previewResult?.columns || pState.runResult?.columns || (pState.pipeline?.preprocess?.enabled ? [] : window.connectorForm.inputFields());
    const cols = [...new Set([...extracted, ...known, '_source'])];
    box.innerHTML = cols.map(c => {
      const fromLlm = extracted.includes(c);
      return `<button type="button" class="pipe-field-chip${fromLlm ? ' is-upstream' : ''}"${fromLlm ? ` title="${esc(t('pipe.preLlmFieldTip'))}"` : ''} onclick="insertTemplateField('${jsAttr(esc(c))}')">{{${esc(c)}}}</button>`;
    }).join('');

    const list = document.getElementById('pipePreLlmFields');
    if (list) {
      list.classList.toggle('hidden', !extracted.length);
      list.innerHTML = extracted.length ? `${esc(t('pipe.preLlmFieldsHint'))} ${extracted.map(token).join(' ')}` : '';
    }
    const unused = unusedPreLlmFields();
    const note = document.getElementById('pipeTplUnused');
    if (note) {
      note.classList.toggle('hidden', !unused.length);
      note.innerHTML = unused.length ? `${esc(t('pipe.tplUnusedLlm'))} ${unused.map(token).join(' ')}` : '';
    }
  }

  function renderDetectedFieldChips() {
    renderTemplateFieldChips();
    renderPostActionsEditor();
  }

  function pipelineSaveKey() {
    const keyInput = document.getElementById('pipelineKeyInput')?.value.trim();
    return keyInput || pState.currentKey || pState.pipeline.id || 'my-pipeline';
  }

  const normPipelineKey = key => String(key || '').trim().replace(/\\/g, '/').replace(/^\/+|\/+$/g, '').toLowerCase();

  /** The key, or the key with -2, -3 ... when a saved pipeline already has it. */
  function freePipelineKey(key) {
    const used = new Set((pState.pipelines || []).map(d => normPipelineKey(d.pipelineKey)));
    let free = key;
    for (let n = 2; used.has(normPipelineKey(free)); n++) free = `${key}-${n}`;
    return free;
  }

  /** Saving under the key of another saved pipeline replaces it, so ask first. */
  async function confirmPipelineOverwrite(targetKey) {
    const target = normPipelineKey(targetKey);
    if (target === normPipelineKey(pState.currentKey)) {
      // An AI proposal can hold a new key that is not saved yet, but then no other pipeline had it either.
      return true;
    }
    try {
      // The AI, MCP or another window may have added pipelines since the list was read.
      pState.pipelines = await api('/api/pipelines') || pState.pipelines;
    } catch { /* fall back to the list on screen */ }
    const existing = pState.pipelines.find(d => normPipelineKey(d.pipelineKey) === target);
    if (!existing) return true;
    return new Promise(resolve => openConfirmModal(
      t('pipe.overwriteTitle'),
      t('pipe.overwriteMessage', { key: existing.pipelineKey, name: existing.pipeline?.name || existing.pipelineKey }),
      () => resolve(true),
      { okLabel: t('pipe.overwriteOk'), onCancel: () => resolve(false) }
    ));
  }

  async function saveCurrentPipeline() {
    if (pState.emptyState) return false;
    syncPipelineFromForm();
    // Saved without a profile, a branch means "no AI": never turn an unfinished choice into that.
    const unpicked = (pState.pipeline.branches || []).findIndex(b => b.needsProfile && !b.profileKey);
    if (unpicked >= 0) {
      const b = pState.pipeline.branches[unpicked];
      showToast(t('pipe.chkBranchNoProfile', { name: b.label || b.id || `#${unpicked + 1}` }), true);
      selectPipelineNode('branch', `b${unpicked}`);
      return false;
    }
    const targetKey = pipelineSaveKey();
    if (!(await confirmPipelineOverwrite(targetKey))) return false;
    pState.pipeline.id = targetKey.split('/').pop();
    if (Array.isArray(pState.pipeline.env)) {
      const cleaned = pState.pipeline.env
        .map(v => ({
          name: String(v?.name || '').trim(),
          ...(v?.secret ? { secret: true } : { value: v?.value ?? '' }),
          ...(String(v?.note || '').trim() ? { note: String(v.note).trim() } : {})
        }))
        .filter(v => v.name || (!v.secret && v.value));
      pState.pipeline.env = cleaned.length ? cleaned : null;
    }
    try {
      const res = await api(`/api/pipelines/${encodeURIComponent(targetKey)}`, {
        method: 'PUT',
        body: JSON.stringify(pState.pipeline)
      });
      const savedKey = res.document.pipelineKey;
      const secretNamesInDef = (res.document.pipeline?.env || [])
        .filter(v => v && v.secret && v.name)
        .map(v => v.name);
      if (hasPendingSecretChanges() || pState.savedSecretNames.size > 0 || pState.unreadableSecretNames.size > 0 || secretNamesInDef.length > 0) {
        const secRes = await api(`/api/pipelines/secrets/${encodeURIComponent(savedKey)}`, {
          method: 'PUT',
          body: JSON.stringify({
            updates: hasPendingSecretChanges() ? pState.pendingSecrets : {},
            keepSecretNames: secretNamesInDef
          })
        });
        pState.savedSecretNames = new Set(secRes?.secretNames || []);
        pState.unreadableSecretNames = new Set(secRes?.unreadableSecretNames || []);
        pState.pendingSecrets = {};
      }
      pState.pipelines = res.pipelines || [];
      changePipelineKey(savedKey);
      pState.pipeline = res.document.pipeline;
      // The server sends back its normalised copy: that is the same edit state, not a new step to undo.
      rebasePipelineHistory(() => {
        renderPipelineSelect();
        renderPipelineForm();
        markPipelineClean();
      });
      if (document.getElementById('pipelineEnvModal')?.classList.contains('hidden') === false) {
        renderPipelineEnvModal();
      }
      showToast(t('pipe.toastSaved', { key: pState.currentKey }));
      if (res.warnings?.length) {
        showToast(res.warnings[0], true);
      }
      return true;
    } catch (e) {
      showToast(e.message, true);
      return false;
    }
  }

  async function duplicateCurrentPipeline() {
    if (!pState.currentKey) {
      await saveCurrentPipeline();
      return;
    }
    if (!(await confirmLeavePipeline())) return;
    const targetKey = freePipelineKey(`${pState.currentKey}-copy`);
    try {
      const res = await api('/api/pipelines/duplicate', {
        method: 'POST',
        body: JSON.stringify({ sourceKey: pState.currentKey, targetKey })
      });
      pState.pipelines = res.pipelines || [];
      loadPipelineIntoForm(res.document);
      showToast(t('pipe.toastSaved', { key: res.document.pipelineKey }));
    } catch (e) {
      showToast(e.message, true);
    }
  }

  async function deleteCurrentPipeline() {
    if (!pState.currentKey) {
      // An unsaved draft: deleting it just discards it.
      if (!pState.emptyState) enterPipelineEmptyState();
      return;
    }
    const key = pState.currentKey;
    openConfirmModal(t('pipe.deleteTitle', { key }), t('pipe.deleteConfirm'), async () => {
      const res = await api(`/api/pipelines/${encodeURIComponent(key)}`, { method: 'DELETE' });
      pState.pipelines = res.pipelines || [];
      enterPipelineEmptyState();
      showToast(t('pipe.toastDeleted', { key }));
      notifyWindowsTaskCleanup(res);
    }, { destructive: true });
  }

  /* File / Folder pickers */
  async function browsePipelineFolder() {
    if (typeof browseBatchFolder === 'function') {
      await browseBatchFolder();
      syncPipelineFromForm();
    }
  }

  function pickPipelineBrowserFolder() {
    document.getElementById('batchDirInput')?.click();
  }

  function pickPipelineBrowserFiles() {
    if (typeof isDesktop !== 'undefined' && isDesktop && typeof desktopRequest === 'function') {
      desktopRequest('openFiles', { multiple: true }).then(items => {
        if (!items?.length) return;
        pState.inlineFiles = items.map(it => ({
          name: it.name,
          relativePath: it.name,
          text: it.text || '',
          data: it.data ?? undefined,
          sizeBytes: it.size ?? (it.text || '').length,
          lastModifiedMs: it.lastModified || null
        }));
        updateInlineFilesHint();
      }).catch(e => showToast(e.message, true));
      return;
    }
    document.getElementById('batchFilesInput')?.click();
  }

  async function onPipelineBrowserFilesPicked(fileList, inputEl) {
    if (!fileList?.length) return;
    const files = Array.from(fileList);
    if (inputEl) inputEl.value = '';
    const loaded = [];
    for (const f of files) {
      try {
        const bytes = new Uint8Array(await f.arrayBuffer());
        const text = new TextDecoder().decode(bytes);
        let binary = '';
        for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
        loaded.push({
          data: btoa(binary),
          name: f.name,
          relativePath: (f.webkitRelativePath || f.name).replace(/\\/g, '/'),
          text,
          sizeBytes: f.size,
          lastModifiedMs: f.lastModified || null
        });
      } catch {
        // ignore unreadable file
      }
    }
    pState.inlineFiles = loaded;
    updateInlineFilesHint();
    showToast(`${loaded.length} file(s) staged for preprocess.`);
  }

  function clearPipelineBrowserFiles() {
    pState.inlineFiles = [];
    updateInlineFilesHint();
  }

  /* Picked files stand in for the folder, or add to the file list. Other sources never read them. A folder is sent
     as bytes, because scripts and Shift_JIS or Excel files need them; the file list goes to scripts as text. */
  function inlineFilesToSend() {
    const type = pState.pipeline.input?.sourceType || 'folder';
    if (!pState.inlineFiles.length || !['folder', 'files'].includes(type)) return null;
    // Word, PDF and image files are read on the server, so they keep their bytes in the file list too. So do workbooks read as documents.
    const kept = pState.pipeline.input?.expandStructuredFiles === false
      ? /\.(pdf|docx|docm|xlsx|xlsm|png|jpe?g|webp|bmp|gif|tiff?)$/i
      : /\.(pdf|docx|docm|png|jpe?g|webp|bmp|gif|tiff?)$/i;
    return pState.inlineFiles.map(({ data, text, ...f }) => (type === 'folder' || kept.test(f.name)) && data != null ? { ...f, data } : { ...f, text });
  }

  function updateInlineFilesHint() {
    renderInlineFilesHint();
    updateStepperBadges();
    renderPipelineFlowDiagram();
  }

  function renderInlineFilesHint() {
    const count = pState.inlineFiles.length;
    const el = document.getElementById('pipeBrowserFilesHint');
    if (el) {
      el.textContent = count ? t('pipe.stagedFiles', { n: count }) : '';
    }
    const badge = document.getElementById('pipeFolderStagedBadge');
    const txt = document.getElementById('pipeFolderStagedText');
    if (badge && txt) {
      badge.classList.toggle('hidden', count === 0);
      txt.textContent = count ? t('pipe.stagedInstead', { n: count }) : '';
    }
  }

  function pickScriptFile(target, actionPath = '') {
    pState.scriptFileTarget = { target, actionPath: String(actionPath ?? '') };
    document.getElementById('pipeScriptFilePicker')?.click();
  }

  async function onScriptFileLoaded(inputEl) {
    const file = inputEl?.files?.[0];
    if (!file) return;
    inputEl.value = '';
    const text = await file.text();
    const ext = file.name.toLowerCase().endsWith('.py') ? 'python' : 'powershell';
    if (pState.scriptFileTarget?.target === 'post') {
      const act = getActionByPath(pState.scriptFileTarget.actionPath);
      if (act) {
        act.script = text;
        act.scriptEngine = ext;
        renderPostActionsEditor();
        updatePipelineDirtyUi();
      }
    } else {
      setChecked('pipePreEnabled', true);
      setVal('pipePreEngine', ext);
      setVal('pipePreScript', text);
      onPreprocessEnabledChanged(true);
    }
    syncCodeEditorModalFromState();
  }

  /* What a preview's records were built from. A run reuses the preview only while this still matches,
     so an edit to the input or the preprocess script (by hand or applied from the AI chat) is never
     run against records the old script produced. */
  function previewFingerprint() {
    const p = pState.pipeline || {};
    return JSON.stringify({
      input: p.input ?? null,
      preprocess: p.preprocess ?? null,
      inline: (pState.inlineFiles || []).map(f => [f.relativePath || f.name || '', f.sizeBytes ?? 0, f.lastModifiedMs ?? 0])
    });
  }

  /* Preprocess & Run */
  async function runPipelinePreprocessOnly() {
    syncPipelineFromForm();
    if (!guardPipelineRun('input')) return;
    const btn = document.getElementById('pipelinePreprocessBtn');
    const headBtn = document.getElementById('pipelineRunBtn');
    const cancelBtn = document.getElementById('pipelineCancelBtn');
    setBusy(btn, true);
    setBusy(headBtn, true);
    cancelBtn?.classList.remove('hidden');
    pState.abortController = new AbortController();
    try {
      switchPipelineSubTab('logs');
      renderPipelineLogs({ logs: [] });
      const preMode = state?.mode || 'mock';
      const fingerprint = previewFingerprint();
      const matchSig = window.inputMatch.signature();
      const res = await api('/api/pipelines/preprocess', {
        method: 'POST',
        signal: pState.abortController.signal,
        body: JSON.stringify({
          pipeline: pState.pipeline,
          pipelineKey: pState.currentKey || pipelineSaveKey(),
          inlineFiles: inlineFilesToSend(),
          mode: preMode,
          profileKey: state.doc?.profileKey,
          profile: state.doc?.profile
        })
      });
      pState.previewResult = res;
      pState.previewFingerprint = fingerprint;
      pState.previewMode = preMode;
      window.inputMatch.remember(res.records, matchSig);
      pState.previewBranchesStale = false;
      if (!res.success) {
        showToast(t('pipe.toastPreErr', { msg: res.errorMessage || 'Error' }), true);
      } else {
        showToast(t('pipe.toastPreOk', { n: res.recordCount, ms: res.durationMs }));
      }
      renderDetectedFieldChips();
      renderPreviewTable();
      renderPipelineLogs(res);
      renderPipelineFlowDiagram();
      updateStepperBadges();
      if (!res.success && !res.logs?.length) showRunError(res.errorMessage || 'Error');
      else switchPipelineSubTab(res.success ? 'preview' : 'logs');
    } catch (e) {
      if (e.name !== 'AbortError') {
        showRunError(e.message);
        showToast(t('pipe.toastPreErr', { msg: e.message }), true);
      }
    } finally {
      pState.abortController = null;
      setBusy(btn, false);
      setBusy(headBtn, false);
      cancelBtn?.classList.add('hidden');
    }
  }

  /* The single Run button: the header's run-scope switch decides how far the run goes.
     The Use side (use.js) runs through here too, with records it has already read:
     use = { records, trial, abort, onError }. It checks problems and asks about the quota itself. */
  async function runFullPipeline(use = null) {
    if (pState.emptyState) return;
    if (!use && pState.runScope === 'input') {
      await runPipelinePreprocessOnly();
      return;
    }
    syncPipelineFromForm();
    if (!use && !guardPipelineRun(pState.runScope === 'decision' ? 'decision' : 'all')) return;
    const btn = document.getElementById('pipelineRunBtn');
    const cancelBtn = document.getElementById('pipelineCancelBtn');
    setBusy(btn, true);
    cancelBtn?.classList.remove('hidden');
    pState.abortController = use?.abort || new AbortController();

    const branched = isBranchedPipeline();
    const useProfileDraft = !branched && state?.doc && state.doc.profileKey === pState.pipeline.profileKey ? state.doc.profile : null;
    const autoPost = use ? !use.trial : pState.runScope !== 'decision';

    try {
      /* Live runs show the estimate first (kit.js); Cancel stops here. */
      if (!use && typeof window.kitGateLiveRun === 'function' && !(await window.kitGateLiveRun(pState.abortController.signal))) return;
      // Preview records carry no memory of what was judged, so a new-only pipeline always reads its input again.
      const canUsePreloaded = pState.previewResult?.success
        && !pState.pipeline?.input?.newOnly?.enabled
        && pState.previewFingerprint === previewFingerprint()
        && !(branched && pState.previewBranchesStale)
        && !(pState.pipeline?.preprocess?.llm?.enabled && (pState.previewMode || 'mock') !== (state?.mode || 'mock'));
      pState.handedRecords = null;
      // A run with branches judges with the saved profiles: with unsaved edits in one, its answer says nothing about what is on screen.
      const matchSig = branched && state?.dirty ? '' : window.inputMatch.signature();
      const runBody = {
          pipelineKey: pState.currentKey || pState.pipeline.id,
          pipeline: pState.pipeline,
          profile: useProfileDraft,
          mode: state?.mode || 'mock',
          thresholdOverride: useProfileDraft ? Number(useProfileDraft.threshold ?? 0.75) : null,
          dryRun: false,
          autoRunPostActions: autoPost,
          allowAutoScripts: false,
          ...(use?.trial ? { trial: true } : {}),
          ...(use?.oneOff ? { oneOff: true } : {}),
          ...(use?.recheckAll ? { recheckAll: true } : {}),
          preloadedRecords: use ? use.records : canUsePreloaded ? pState.previewResult.records : null,
          inlineFiles: inlineFilesToSend()
      };
      /* Stream records as they are judged when kit.js is loaded; fall back to the one-shot call. */
      const res = typeof window.kitRunPipelineStream === 'function'
        ? await window.kitRunPipelineStream(runBody, pState.abortController.signal)
        : await api('/api/pipelines/run', { method: 'POST', signal: pState.abortController.signal, body: JSON.stringify(runBody) });

      pState.runResult = res;
      window.inputMatch.remember(res.records, matchSig);
      pState.trail = null;
      pState.currentRunId = res.runId || '';
      pState.sessionRun = res;
      if (res.runId) pState.sessionRunIds.add(res.runId);
      pState.selectedRecordIds.clear();

      if (use) {
        if (res.errorMessage) use.onError(new Error(res.errorMessage));
      } else if (res.errorMessage) {
        showToast(t('pipe.toastRunErr', { msg: res.errorMessage }), true);
      } else if (res.newOnly && !res.totalRecords) {
        showToast(t('pipe.toastNothingNew', { n: res.newOnly.knownCount }));
      } else {
        showToast(t('pipe.toastRunOk', { n: res.processedCount, e: res.errorCount, ms: res.durationMs }));
      }

      renderDetectedFieldChips();
      renderPipelineResultsTable();
      renderPostResults();
      if (pState.sel?.kind === 'action') renderPostActionsEditor();
      renderPipelineLogs();
      renderPipelineFlowDiagram();
      updateStepperBadges();
      if (res.errorMessage && !res.logs?.length) showRunError(res.errorMessage);
      else switchPipelineSubTab(res.errorMessage || res.logs?.some(l => l.level === 'error') ? 'logs' : 'results');
      await loadPipelineRunsList();
      renderNewOnlyPanel();

      const firstOk = (res.records || []).findIndex(r => r.execution || r.skippedAi);
      if (firstOk >= 0) selectPipelineRecord(firstOk);
      return res;
    } catch (e) {
      if (e.name !== 'AbortError') {
        showRunError(e.message);
        if (use) use.onError(e);
        else showToast(t('pipe.toastRunErr', { msg: e.message }), true);
      }
    } finally {
      pState.abortController = null;
      setBusy(btn, false);
      cancelBtn?.classList.add('hidden');
    }
  }

  function cancelPipelineRun() {
    pState.abortController?.abort();
  }

  /** wanted: for a run brought back unasked. Says whether it is still wanted once it is here; when it is gone, nothing is said. */
  async function loadSavedPipelineRun(runId, quiet = false, wanted = null) {
    const seq = pState.runLoadSeq = (pState.runLoadSeq || 0) + 1;
    const openedKey = pState.currentKey;
    try {
      // "Current session" goes back to the last run made here, or to no result.
      const run = runId ? await api(`/api/pipeline-runs/${encodeURIComponent(runId)}`) : pState.sessionRun;
      if (seq !== pState.runLoadSeq || openedKey !== pState.currentKey || wanted && !wanted()) return;
      const extraKeys = new Set();
      if (run?.profileKey) extraKeys.add(run.profileKey);
      for (const bs of run?.branchSummaries || []) {
        if (bs.profileKey) extraKeys.add(bs.profileKey);
      }
      if (extraKeys.size) {
        await Promise.all(Array.from(extraKeys).map(k => ensureProfileLoaded(k)));
        if (seq !== pState.runLoadSeq || openedKey !== pState.currentKey || wanted && !wanted()) return;
      }
      pState.runResult = run;
      pState.currentRunId = run?.runId || '';
      pState.trail = null;
      pState.selectedRecordIndex = -1;
      pState.resultBranchFilter = '';
      pState.handedRecords = null;
      pState.selectedRecordIds.clear();
      renderDetectedFieldChips();
      renderPipelineResultsTable();
      renderPostResults();
      if (pState.sel?.kind === 'action') renderPostActionsEditor();
      renderPipelineLogs();
      renderPipelineFlowDiagram();
      updateStepperBadges();
      renderPipelineRunsSelects();
      renderRecordTrail();
      switchPipelineSubTab('results');
      if (runId && !quiet) showToast(t('pipe.toastLoadedRun', { id: run.runId }));
    } catch (e) {
      if (!wanted && seq === pState.runLoadSeq) showToast(e.message, true);
    }
  }

  /* The results drawer's tab counts stay hidden while they are zero, so a closed
     drawer does not show four meaningless 0s before anything has run. */
  function setDrawerCount(el, n) {
    if (!el) return;
    el.textContent = String(n);
    el.classList.toggle('hidden', !n);
  }

  /* Preview Table */
  function renderPreviewTable() {
    renderPreviewTableCore();
    try { window.kitAfterPreprocess?.(); } catch (e) { console.warn('[kit] preview', e); }
  }

  function renderPreviewTableCore() {
    renderTemplateSample();
    const pre = pState.previewResult;
    const countEl = document.getElementById('pipePreviewCount');
    const hintEl = document.getElementById('pipePreStatusHint');
    const emptyEl = document.getElementById('pipePreviewEmpty');
    const wrapEl = document.getElementById('pipePreviewWrap');
    const thead = document.getElementById('pipePreviewThead');
    const tbody = document.getElementById('pipePreviewTbody');

    const records = pre?.records || [];
    setDrawerCount(countEl, records.length);
    if (hintEl) {
      hintEl.textContent = pre
        ? (pre.success ? `${t('pipe.recordsCountUnit', { n: pre.recordCount })} · ${pre.durationMs} ms` : t('pipe.previewError', { msg: pre.errorMessage }))
        : '';
    }

    if (!records.length) {
      emptyEl?.classList.remove('hidden');
      wrapEl?.classList.add('hidden');
      if (thead) thead.innerHTML = '';
      if (tbody) tbody.innerHTML = '';
      return;
    }

    emptyEl?.classList.add('hidden');
    wrapEl?.classList.remove('hidden');

    const cols = (pre.columns || []).filter(c => c.toLowerCase() !== 'content' || pre.columns.length === 1).slice(0, 8);
    const showBranchCol = isBranchedPipeline() || records.some(r => r.branchId);

    thead.innerHTML = `<tr>
      <th style="width:46px;">#</th>
      ${showBranchCol ? `<th>${esc(t('pipe.colBranch'))}</th>` : ''}
      <th>${esc(t('pipe.colSource'))}</th>
      ${cols.map(c => `<th>${esc(c)}</th>`).join('')}
      <th>${esc(t('pipe.colPromptPreview'))}</th>
    </tr>`;

    tbody.innerHTML = records.map((rec, idx) => {
      let branchCell = '';
      if (showBranchCol) {
        if (rec.branchId) {
          const skipTag = rec.branchSkippedAi ? ` <span class="muted small">(${esc(t('pipe.branchSkipBadge'))})</span>` : '';
          branchCell = `<td><span class="badge badge-${esc(rec.branchColor || 'info')}">${esc(rec.branchLabel || rec.branchId)}</span>${skipTag}</td>`;
        } else {
          branchCell = `<td><span class="badge badge-warn">${esc(t('pipe.branchUnmatched'))}</span></td>`;
        }
      }
      return `
      <tr class="batch-row-clickable" tabindex="0" onclick="inspectPreviewRecord(${idx})">
        <td class="mono">${rec.index}</td>
        ${branchCell}
        <td class="mono">${esc(rec.source)}</td>
        ${cols.map(c => `<td>${esc(formatFieldVal(rec.fields, c))}</td>`).join('')}
        <td class="pipe-cell-wrap small muted">${esc(rec.contextPreview || '')}</td>
      </tr>`;
    }).join('');
  }

  function inspectPreviewRecord(idx) {
    const rec = pState.previewResult?.records?.[idx];
    if (!rec) return;
    const kindEl = document.getElementById('playContextKind');
    const textEl = document.getElementById('playContextText');
    if (kindEl) kindEl.value = rec.contextKind || 'text';
    if (textEl) textEl.value = rec.contextText || '';
    if (typeof playInputChanged === 'function') playInputChanged();
  }

  /* Dynamic Results Table */
  /* kit.js adds the progress strip, the board view and the histogram after the table renders. */
  function renderPipelineResultsTable() {
    renderPipelineResultsTableCore();
    window.inputMatch.banner();
    window.renderUse?.();
    try { window.kitAfterPipelineResults?.(); } catch (e) { console.warn('[kit] results', e); }
  }

  const ROW_CHUNK = 40;
  let rowRenderJob = 0;

  function renderPipelineResultsTableCore() {
    const run = pState.runResult;
    const records = run?.records || [];
    const countEl = document.getElementById('pipeResultCount');
    setDrawerCount(countEl, records.length);

    const summaryBar = document.getElementById('batchSummaryBar');
    const toolbar = document.getElementById('pipeResultsToolbar');
    const emptyEl = document.getElementById('pipeResultsEmpty');
    const wrapEl = document.getElementById('batchResultsWrap');
    const thead = document.getElementById('pipeResultsThead');
    const tbody = document.getElementById('batchResultsTbody');
    const exportBtns = ['pipeExportCsvBtn', 'pipeExportXlsxBtn', 'pipeExportJsonBtn'].map(id => document.getElementById(id));

    exportBtns.forEach(b => b?.classList.toggle('hidden', !records.length));

    if (!run || !records.length) {
      summaryBar?.classList.add('hidden');
      toolbar?.classList.add('hidden');
      wrapEl?.classList.add('hidden');
      emptyEl?.classList.remove('hidden');
      updateSelectionBar();
      return;
    }

    emptyEl?.classList.add('hidden');
    summaryBar?.classList.remove('hidden');
    toolbar?.classList.remove('hidden');
    wrapEl?.classList.remove('hidden');

    const hasBranches = !!(run.hasBranches || (run.branchSummaries && run.branchSummaries.length) || records.some(r => r.branchId));
    if (!hasBranches) pState.resultBranchFilter = '';
    const activeBranchId = hasBranches ? (pState.resultBranchFilter || '') : '';
    const activeBranchSummary = activeBranchId && activeBranchId !== '__unmatched__'
      ? (run.branchSummaries || []).find(s => (s.branchId || '').toLowerCase() === activeBranchId.toLowerCase()) || null
      : null;

    // Summary bar + clickable branch & route badges
    const targetProfKey = activeBranchSummary?.profileKey || pState.pipeline.profileKey;
    const targetProf = getProfileByKey(targetProfKey);
    const routeColors = new Map((targetProf?.routes || []).map(r => [r.id, r.color || 'info']));
    for (const r of records) {
      if (r.execution?.route && !routeColors.has(r.execution.route)) {
        routeColors.set(r.execution.route, r.execution.routeColor || 'info');
      }
    }

    const scopedRouteCounts = activeBranchSummary
      ? (activeBranchSummary.routeCounts || {})
      : activeBranchId === '__unmatched__'
        ? {}
        : (run.routeCounts || {});

    // Labels as judged win over the current profile, which may have been edited since the run.
    const routeLabels = new Map((targetProf?.routes || []).map(r => [r.id, r.label || r.id]));
    for (const r of records) {
      if (r.execution?.route && r.execution.routeLabel) routeLabels.set(r.execution.route, r.execution.routeLabel);
    }

    const routeSelect = document.getElementById('pipeRouteFilterSelect');
    const prevFilter = routeSelect?.value || '';
    if (routeSelect) {
      const routeOpts = Object.keys(scopedRouteCounts).map(rid => `<option value="${esc(rid)}">${esc(routeLabels.get(rid) || rid)} (${scopedRouteCounts[rid]})</option>`);
      routeSelect.innerHTML = `<option value="">${esc(t('pipe.allRoutes'))}</option>` + routeOpts.join('');
      routeSelect.value = Object.keys(scopedRouteCounts).some(k => k.toLowerCase() === prevFilter.toLowerCase()) ? prevFilter : '';
    }

    const pickedRoute = routeSelect?.value || '';
    const routeBadges = Object.entries(scopedRouteCounts).map(([rid, cnt]) => {
      const col = routeColors.get(rid) || 'info';
      const on = pickedRoute.toLowerCase() === rid.toLowerCase();
      return `<button type="button" class="pipe-route-chip-btn" data-route="${esc(rid)}" aria-pressed="${on}" onclick="filterByRouteBadge('${jsAttr(esc(rid))}')"><span class="badge badge-${esc(col)}">${esc(routeLabels.get(rid) || rid)}: ${cnt}</span></button>`;
    }).join('');

    let branchBarHtml = '';
    if (hasBranches) {
      const summaries = run.branchSummaries || [];
      const bChips = [
        `<button type="button" data-branch="" class="pipe-branch-chip-btn ${!activeBranchId ? 'is-active' : ''}" onclick="setPipelineResultBranchFilter('')">${esc(t('pipe.branchAllFilter'))} <span class="mono small">${records.length}</span></button>`,
        ...summaries.map(s => {
          const isAct = activeBranchId.toLowerCase() === (s.branchId || '').toLowerCase();
          const dotColor = LANE_COLOR[s.color] || 'var(--accent-fg)';
          const rawLabel = s.label || s.branchId;
          const alreadyMentionsNoAi = /AI\s*なし|no\s*ai/i.test(rawLabel);
          const skipTxt = s.skippedAi && !alreadyMentionsNoAi ? ` · ${t('pipe.branchSkipKicker')}` : '';
          return `<button type="button" data-branch="${esc(s.branchId)}" class="pipe-branch-chip-btn ${isAct ? 'is-active' : ''}" onclick="setPipelineResultBranchFilter('${jsAttr(esc(s.branchId))}')"><span class="pipe-branch-chip-dot" style="background:${dotColor}"></span>${esc(rawLabel)}${esc(skipTxt)} <span class="mono small">${s.recordCount || 0}</span></button>`;
        })
      ];
      const unmatchedN = run.unmatchedCount || records.filter(r => r.status === 'unmatched').length;
      if (unmatchedN > 0) {
        bChips.push(`<button type="button" data-branch="__unmatched__" class="pipe-branch-chip-btn ${activeBranchId === '__unmatched__' ? 'is-active' : ''}" onclick="setPipelineResultBranchFilter('__unmatched__')"><span class="pipe-branch-chip-dot" style="background:var(--warn-fg)"></span>${esc(t('pipe.branchUnmatched'))} <span class="mono small">${unmatchedN}</span></button>`);
      }
      branchBarHtml = `<div class="pipe-branch-filter-bar">${bChips.join('')}</div>`;
    }

    // The bar is rebuilt below: keep where it was scrolled to and which chip had the keyboard.
    const handedHtml = pState.handedRecords
      ? `<button type="button" id="pipeHandedFilter" class="pipe-branch-chip-btn is-active" title="${esc(t('pipe.handedClear'))}" onclick="clearHandedRecords()">${esc(t('pipe.handedFilter', { label: pState.handedRecords.label, n: pState.handedRecords.ids.size }))} <span aria-hidden="true">✕</span></button>` : '';
    const oldBar = summaryBar.querySelector('.pipe-branch-filter-bar');
    const barScroll = oldBar?.scrollLeft || 0;
    const focusedBranch = oldBar?.contains(document.activeElement) ? document.activeElement.dataset.branch : undefined;
    const duration = run.durationMs ? ` · ${window.kitFmtDuration ? window.kitFmtDuration(run.durationMs) : `${run.durationMs} ms`}` : '';
    summaryBar.innerHTML = `
      ${branchBarHtml}
      ${handedHtml}
      <span class="badge">${esc(t('pipe.totalCount', { n: run.totalRecords }))}</span>
      ${run.processedCount !== run.totalRecords ? `<span class="badge">${esc(t('batch.processed'))}: ${run.processedCount}</span>` : ''}
      ${run.errorCount > 0 ? `<span class="badge badge-fail">${esc(t('batch.errors'))}: ${run.errorCount}</span>` : ''}
      ${routeBadges}
      <span class="pipe-summary-end"><span class="muted small mono">${esc(run.mode)}${esc(duration)}</span></span>
    `;
    const newBar = summaryBar.querySelector('.pipe-branch-filter-bar');
    if (newBar) {
      newBar.scrollLeft = barScroll;
      if (focusedBranch !== undefined) newBar.querySelector(`[data-branch="${CSS.escape(focusedBranch)}"]`)?.focus({ preventScroll: true });
    }

    const inputCols = (run.columns || []).filter(c => c.toLowerCase() !== 'content' || (run.columns || []).length === 1);
    const qCols = activeBranchSummary
      ? (activeBranchSummary.questionColumns || [])
      : activeBranchId === '__unmatched__'
        ? []
        : (run.questionColumns || []);
    const hasChained = records.some(r => r.chainedResults?.length > 0);
    renderColumnsPopover(inputCols, qCols, hasChained);

    const aiOutputFields = collectAiOutputFields();
    const rawVisibleInputCols = inputCols.filter(c => !pState.hiddenColumns.has(`in:${c}`));
    const visibleInputCols = [
      ...rawVisibleInputCols.filter(c => aiOutputFields.has(c.toLowerCase())),
      ...rawVisibleInputCols.filter(c => !aiOutputFields.has(c.toLowerCase()) && c.toLowerCase() !== 'source'),
      ...rawVisibleInputCols.filter(c => !aiOutputFields.has(c.toLowerCase()) && c.toLowerCase() === 'source')
    ];
    const visibleQCols = qCols.filter(q => !pState.hiddenColumns.has(`q:${q.name}`));
    const pinnedIn = [], pinnedQ = [];
    for (const id of pState.pinnedColumns) {
      if (id.startsWith('in:')) { const c = visibleInputCols.find(x => `in:${x}` === id); if (c !== undefined) pinnedIn.push(c); }
      else if (id.startsWith('q:')) { const q = visibleQCols.find(x => `q:${x.name}` === id); if (q) pinnedQ.push(q); }
    }
    const pinOrder = pState.pinnedColumns.filter(id => pinnedIn.some(c => `in:${c}` === id) || pinnedQ.some(q => `q:${q.name}` === id));
    const restIn = visibleInputCols.filter(c => !pinnedIn.includes(c));
    const restQ = visibleQCols.filter(q => !pinnedQ.includes(q));
    const profiles = describedBy();
    const thIn = c => {
      const told = window.plainWords.told(profiles, c);
      return `<th${told ? ` title="${esc(`${c}: ${told}`)}"` : ''}>${colSortBtn(`in:${c}`, `${aiOutputFields.has(c.toLowerCase()) ? '<span class="pipe-col-ai-tag" title="AI">✦</span>' : ''}${esc(window.plainWords.shortTold(told) || c)}`, told && c)}${colFilterBtn(`in:${c}`)}</th>`;
    };
    const askedAs = name => { const q = qCols.find(x => x.name === name); return { label: columnName(q, name), title: q?.instructions ? `${name}: ${q.instructions}` : '' }; };
    const thQ = q => `<th${askedAs(q.name).title ? ` title="${esc(askedAs(q.name).title)}"` : ''}>${colSortBtn(`q:${q.name}`, esc(askedAs(q.name).label || q.name), askedAs(q.name).title)}${colFilterBtn(`q:${q.name}`)}</th>`;
    const pinnedTh = pinOrder.map(id => id.startsWith('in:') ? thIn(id.slice(3)) : thQ({ name: id.slice(2) })).join('');
    const showChained = hasChained && !pState.hiddenColumns.has('meta:chained');

    const routeFilter = document.getElementById('pipeRouteFilterSelect')?.value || '';
    const keyword = (document.getElementById('pipeResultSearchInput')?.value || '').trim().toLowerCase();

    const filtered = records
      .map((r, idx) => ({ r, idx }))
      .filter(({ r }) => {
        if (activeBranchId === '__unmatched__') {
          if (r.status !== 'unmatched' && r.branchId) return false;
        } else if (activeBranchId) {
          if ((r.branchId || '').toLowerCase() !== activeBranchId.toLowerCase()) return false;
        }
        if (routeFilter && (r.execution?.route || '').toLowerCase() !== routeFilter.toLowerCase()) return false;
        if (!passColumnFilters(r) || !isHanded(r)) return false;
        if (!keyword) return true;
        const blob = `${r.source} ${r.branchLabel || ''} ${r.branchId || ''} ${r.execution?.route || ''} ${r.execution?.routeLabel || ''} ${JSON.stringify(r.fields || {})}`.toLowerCase();
        return blob.includes(keyword);
      });

    sortPipelineRecords(filtered);

    const allFilteredSelected = filtered.length > 0 && filtered.every(({ r }) => pState.selectedRecordIds.has(r.recordId));

    const headHtml = `<tr>
      <th style="width:34px;"><input type="checkbox" onchange="toggleSelectAllFiltered(this.checked)" aria-label="Select all" /></th>
      <th style="width:42px;">${colSortBtn('meta:index', '#')}</th>
      ${pinnedTh}
      ${hasBranches ? `<th>${colSortBtn('meta:branch', esc(t('pipe.colBranch')))}${colFilterBtn('meta:branch')}</th>` : ''}
      <th>${colSortBtn('meta:route', esc(t('pipe.colRoute')))}${colFilterBtn('meta:route')}</th>
      ${showChained ? `<th>${colSortBtn('meta:chained', esc(t('pipe.colChained')))}${colFilterBtn('meta:chained')}</th>` : ''}
      <th>${colSortBtn('meta:status', esc(t('pipe.colStatus')))}${colFilterBtn('meta:status')}</th>
      <th>${colSortBtn('meta:source', esc(t('pipe.colSource')))}${colFilterBtn('meta:source')}</th>
      ${restIn.map(thIn).join('')}
      ${restQ.map(thQ).join('')}
      <th style="width:136px;">${esc(t('tests.colActions'))}</th>
    </tr>`;
    // Rewriting an unchanged header would lay the whole table out again.
    if (thead.rowHtml !== headHtml || !thead.rows.length) {
      thead.innerHTML = headHtml;
      thead.rowHtml = headHtml;
    }
    thead.querySelector('input[type="checkbox"]').checked = allFilteredSelected;

    pState.tableOrder = filtered.map(({ idx }) => idx);
    const resTable = document.querySelector('#batchResultsWrap table');
    if (resTable) resTable.dataset.pinCount = String(pinOrder.length);
    const job = ++rowRenderJob;
    if (window.kitResultsView?.() === 'board') {
      // The table is hidden behind the board: switching back renders it again.
      tbody.innerHTML = '';
      updateSelectionBar();
      return;
    }
    const rowHtml = ({ r, idx }) => {
      const exec = r.execution;
      const checked = pState.selectedRecordIds.has(r.recordId);
      const branchCell = hasBranches
        ? (r.branchId
          ? `<td><span class="badge badge-${esc(r.branchColor || 'info')}">${esc(r.branchLabel || r.branchId)}</span></td>`
          : `<td><span class="badge badge-warn">${esc(t('pipe.branchUnmatched'))}</span></td>`)
        : '';
      const routeHtml = exec
        ? `<span class="badge badge-${esc(exec.routeColor || 'info')}">${esc(exec.routeLabel || exec.route)}</span>`
        : r.skippedAi
          ? `<span class="badge">${esc(t('pipe.branchSkipBadge'))}</span>`
          : r.status === 'unmatched'
            ? `<span class="badge badge-warn">${esc(t('pipe.branchUnmatched'))}</span>`
            : '-';
      const chainedHtml = (r.chainedResults || [])
        .map(c => `<span class="badge badge-${esc(c.execution?.routeColor || 'info')}" title="${esc(c.targetProfileKey)}">${esc(c.execution?.routeLabel || c.execution?.route)}</span>`)
        .join(' ');
      const statusBadge = r.status === 'ok' ? 'badge-pass' : (r.status === 'ready' || r.status === 'unmatched') ? 'badge-warn' : 'badge-fail';

      return `<tr class="batch-row-clickable" tabindex="0" onclick="openPipelineRecordFromTable(${idx})">
        <td onclick="event.stopPropagation()"><input type="checkbox" ${checked ? 'checked' : ''} onchange="toggleSelectPipelineRecord('${jsAttr(esc(r.recordId))}', this.checked)" /></td>
        <td class="mono">${r.index}</td>
        ${pinOrder.map(id => id.startsWith('in:')
          ? renderFieldCellHtml(r.fields, id.slice(3), aiOutputFields.has(id.slice(3).toLowerCase()))
          : `<td class="mono">${esc(formatQuestionCell(exec, id.slice(2)))}</td>`).join('')}
        ${branchCell}
        <td>${routeHtml}${exec?.inputProblems?.length ? ` <span class="match-mark" title="${esc(t('match.record'))}">⚠</span>` : ''}</td>
        ${showChained ? `<td>${chainedHtml || '-'}</td>` : ''}
        <td><span class="badge ${statusBadge}">${esc(r.status.toUpperCase())}</span></td>
        <td class="mono" title="${esc(r.source)}">${esc(r.source)}</td>
        ${restIn.map(c => renderFieldCellHtml(r.fields, c, aiOutputFields.has(c.toLowerCase()))).join('')}
        ${restQ.map(q => `<td class="mono">${esc(formatQuestionCell(exec, q.name))}</td>`).join('')}
        <td onclick="event.stopPropagation()">
          ${(exec || r.skippedAi) ? `<button class="btn btn-default btn-sm" type="button" onclick="selectPipelineRecord(${idx})">${esc(t('batch.showFlow'))}</button>` : ''}
          ${exec ? `<button class="btn btn-default btn-sm" type="button" onclick="addPipelineRecordAsTest(${idx})">${esc(t('batch.addTest'))}</button>` : (r.skippedAi ? '' : '-')}
        </td>
      </tr>`;
    };

    // Only rows whose markup changed are replaced, and missing rows are added in slices so input is handled in between.
    const template = document.createElement('template');
    const toRow = html => {
      template.innerHTML = html.trim();
      const tr = template.content.firstElementChild;
      tr.rowHtml = html;
      return tr;
    };
    while (tbody.rows.length > filtered.length) tbody.deleteRow(-1);
    let shown = tbody.rows.length;
    [...tbody.rows].forEach((tr, i) => {
      const html = rowHtml(filtered[i]);
      if (tr.rowHtml !== html) tr.replaceWith(toRow(html));
    });
    const syncRows = from => {
      for (let i = from; i < shown; i++) {
        const { r, idx } = filtered[i];
        const tr = tbody.rows[i];
        tr.dataset.recordIdx = idx;
        tr.classList.toggle('batch-row-selected', idx === pState.selectedRecordIndex);
        const box = tr.querySelector('input[type="checkbox"]');
        if (box) box.checked = pState.selectedRecordIds.has(r.recordId);
      }
    };
    const addRows = () => {
      const from = shown;
      const rows = filtered.slice(shown, shown + ROW_CHUNK);
      tbody.append(...rows.map(item => toRow(rowHtml(item))));
      shown += rows.length;
      syncRows(from);
    };
    syncRows(0);
    if (shown < Math.min(filtered.length, ROW_CHUNK)) addRows();
    applyStickyColumns();
    updateSelectionBar();
    const appendRows = () => {
      if (job !== rowRenderJob) return;
      addRows();
      if (shown < filtered.length) setTimeout(appendRows, 0);
      else applyStickyColumns();
    };
    if (shown < filtered.length) setTimeout(appendRows, 0);
  }

  function collectAiOutputFields() {
    const set = new Set();
    const walk = list => {
      for (const a of list || []) {
        if (a.enabled === false) continue;
        if (a.actionType === 'llm') {
          if (a.llm?.outputField) set.add(String(a.llm.outputField).toLowerCase());
          else if (!a.llm?.outputSchema?.properties) set.add('llmoutput');
          for (const k of Object.keys(a.llm?.outputSchema?.properties || {})) set.add(k.toLowerCase());
        } else if (a.actionType === 'agent') {
          set.add(String(a.agent?.outputField || 'agentOutput').toLowerCase());
          for (const k of Object.keys(a.agent?.outputSchema?.properties || {})) set.add(k.toLowerCase());
        }
        if (a.postActions?.length) walk(a.postActions);
      }
    };
    for (const b of pState.pipeline?.branches || []) walk(b.postActions);
    walk(pState.pipeline?.postActions);
    return set;
  }

  // Objects and arrays are shown as a short chip. The column filter lists the same text.
  // Checks are listed by name, without a color: true can be good (the amounts match) or bad (a duplicate).
  function jsonChip(raw, key) {
    const trimmed = raw.trim();
    if (!((trimmed.startsWith('{') && trimmed.endsWith('}')) || (trimmed.startsWith('[') && trimmed.endsWith(']')))) return null;
    let parsed;
    try { parsed = JSON.parse(trimmed); } catch { return null; }
    if (!parsed || typeof parsed !== 'object') return null;
    const title = JSON.stringify(parsed, null, 2);
    if (Array.isArray(parsed)) {
      const label = parsed.length ? `[${parsed.length}] ${parsed.slice(0, 2).map(x => typeof x === 'object' ? '{…}' : String(x)).join(', ')}` : '[]';
      return { title, label, full: label, cls: 'mono' };
    }
    const entries = Object.entries(parsed);
    const boolEntries = entries.filter(([, v]) => typeof v === 'boolean');
    if (entries.length > 0 && boolEntries.length >= Math.ceil(entries.length / 2)) {
      const profiles = describedBy();
      const yes = boolEntries.filter(([, v]) => v).map(([k]) => window.plainWords.lead(window.plainWords.told(profiles, `${key}.${k}`)) || k);
      const label = yes.length ? t('pipe.checksYes', { list: yes.join(' / ') }) : t('pipe.checksAllNo');
      return { title: `${label}\n\n${title}`, label, full: label, cls: '' };
    }
    const keys = Object.keys(parsed);
    const label = `{${keys.slice(0, 3).join(', ')}${keys.length > 3 ? ` +${keys.length - 3}` : ''}}`;
    return { title, label, full: label, cls: 'mono' };
  }

  function renderFieldCellHtml(fields, key, isAiCol = false) {
    const raw = formatFieldVal(fields, key);
    if (!raw) return '<td></td>';
    const chip = jsonChip(raw, key);
    if (chip) return `<td title="${esc(chip.title)}"><span class="pipe-json-chip ${chip.cls}">${esc(chip.label)}</span></td>`;
    return `<td class="${!isAiCol ? '' : raw.length > 80 ? 'pipe-cell-wrap is-long' : 'pipe-cell-wrap'}" title="${esc(raw)}">${esc(raw)}</td>`;
  }

  function formatFieldVal(fields, key) {
    if (!fields) return '';
    const matchKey = Object.keys(fields).find(k => k.toLowerCase() === key.toLowerCase());
    if (!matchKey) return '';
    const v = fields[matchKey];
    if (v == null) return '';
    if (typeof v === 'object') return JSON.stringify(v);
    return String(v);
  }

  function formatQuestionCell(exec, qName) {
    const ans = exec?.answers?.find(a => (a.name || '').toLowerCase() === qName.toLowerCase());
    if (!ans) return '-';
    const kind = (ans.kind || '').toLowerCase();
    if (kind === 'boolean') return ans.probability != null ? `${Math.round(ans.probability * 100)}%` : '-';
    if (kind === 'choice') return ans.value ?? '-';
    if (kind === 'score') return ans.level ? `${ans.level}${ans.score != null ? ` (${Number(ans.score).toFixed(1)})` : ''}` : '-';
    return ans.value || ans.level || '-';
  }

  function filterByRouteBadge(routeId) {
    const sel = document.getElementById('pipeRouteFilterSelect');
    if (!sel) return;
    const hadFocus = !!document.activeElement?.closest('#batchSummaryBar');
    sel.value = sel.value === routeId ? '' : routeId;
    renderPipelineResultsTable();
    // The summary is rebuilt: keep keyboard users on the chip they pressed.
    if (hadFocus) document.querySelector(`#batchSummaryBar [data-route="${CSS.escape(routeId)}"]`)?.focus();
  }

  function setPipelineResultBranchFilter(branchId) {
    pState.resultBranchFilter = pState.resultBranchFilter === branchId ? '' : (branchId || '');
    const sel = document.getElementById('pipeRouteFilterSelect');
    if (sel) sel.value = '';
    renderPipelineResultsTable();
  }

  function jumpToPipelineResults(branchId = '', routeId = '') {
    if (!pState.runResult?.records?.length) return;
    pState.resultBranchFilter = branchId || '';
    const sel = document.getElementById('pipeRouteFilterSelect');
    if (sel) sel.value = '';
    renderPipelineResultsTable();
    if (routeId && sel) {
      const opt = Array.from(sel.options).find(o => o.value.toLowerCase() === routeId.toLowerCase());
      if (opt) {
        sel.value = opt.value;
        renderPipelineResultsTable();
      }
    }
    switchPipelineSubTab('results');
    requestAnimationFrame(() => {
      document.getElementById('batchResultsWrap')?.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
    });
  }

  /* What the Use side listed, looked at here: the same records. */
  const isHanded = r => !pState.handedRecords || pState.handedRecords.ids.has(r.recordId);

  function showRecords({ ids, label }) {
    pState.handedRecords = label ? { ids: new Set(ids), label } : null;
    Object.assign(pState, { resultBranchFilter: '', columnFilters: {}, tableSort: null });
    for (const id of ['pipeRouteFilterSelect', 'pipeResultSearchInput']) document.getElementById(id).value = '';
    renderPipelineResultsTable();
    switchPipelineSubTab('results');
    toggleResultsSize(true); // Who comes for the table has no use for the diagram.
  }

  function clearHandedRecords() {
    pState.handedRecords = null;
    renderPipelineResultsTable();
  }

  /** The heading of a question: its short name. Ask in bulk numbers its questions, and "q1" tells nobody anything. */
  const columnName = (q, name) => {
    // The heading it has now, also over the results of an earlier run.
    const now = describedBy().flatMap(p => p?.questions || []).find(x => x.name === name);
    const label = now ? now.label : q?.label;
    return label || (/^q\d+$/.test(name) && q?.instructions ? answerTable.heading('', q.instructions) : name);
  };

  function toggleColumnPickerPopover() {
    document.getElementById('pipeColumnsPopover')?.classList.toggle('hidden');
  }

  function renderColumnsPopover(inputCols, qCols, hasChained) {
    const pop = document.getElementById('pipeColumnsPopover');
    if (!pop) return;
    const item = (id, label) => {
      const on = !pState.hiddenColumns.has(id);
      const pinnable = id.startsWith('in:') || id.startsWith('q:');
      const pinned = pState.pinnedColumns.includes(id);
      const pinBtn = pinnable
        ? `<button type="button" class="pipe-col-pin ${pinned ? 'is-on' : ''}" title="${esc(t(pinned ? 'pipe.colUnpin' : 'pipe.colPin'))}" aria-pressed="${pinned}" onclick="toggleColumnPin('${jsAttr(esc(id))}')">📌</button>`
        : '';
      return `<div class="pipe-col-item"><label class="checkbox-inline"><input type="checkbox" ${on ? 'checked' : ''} onchange="toggleColumnVisibility('${jsAttr(esc(id))}', this.checked)" /><span>${esc(label)}</span></label>${pinBtn}</div>`;
    };
    pop.innerHTML = `
      <div class="pipe-col-group-title">${esc(t('pipe.colShowInput'))}</div>
      ${inputCols.map(c => item(`in:${c}`, c)).join('')}
      <div class="pipe-col-group-title">${esc(t('pipe.colShowQuestions'))}</div>
      ${qCols.map(q => item(`q:${q.name}`, columnName(q, q.name))).join('')}
      ${hasChained ? `<div class="pipe-col-group-title">${esc(t('pipe.colShowChained'))}</div>${item('meta:chained', t('pipe.colChained'))}` : ''}
    `;
  }

  function toggleColumnVisibility(colKey, visible) {
    if (visible) pState.hiddenColumns.delete(colKey);
    else pState.hiddenColumns.add(colKey);
    pState.pipeline.tableConfig = pState.pipeline.tableConfig || {};
    pState.pipeline.tableConfig.hiddenColumns = Array.from(pState.hiddenColumns);
    renderPipelineResultsTable();
    updatePipelineDirtyUi();
  }

  // ---- Per-column sort (numeric-aware, empty values always last) ----
  function parseSortNumber(raw) {
    if (typeof raw === 'number') return Number.isFinite(raw) ? raw : null;
    if (typeof raw !== 'string') return null;
    const s = raw.trim();
    if (!s) return null;
    // Match optional sign, plain or comma-grouped digits, optional decimal, optional trailing %.
    // Avoids misparsing ISO dates (e.g. "2026-11") or IDs as numbers.
    const m = s.match(/^([+-]?(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?|[+-]?\.\d+)(%?)$/);
    if (!m) return null;
    const n = Number(m[1].replace(/,/g, ''));
    return Number.isFinite(n) ? n : null;
  }

  function columnSortValue(r, id) {
    if (id === 'meta:index') return { num: Number(r.index), text: String(r.index ?? ''), empty: r.index == null };
    if (id.startsWith('meta:')) {
      const text = metaCellValue(r, id.slice(5)) || '';
      const trimmed = String(text).trim();
      return { num: parseSortNumber(trimmed), text: trimmed, empty: trimmed === '' };
    }
    if (id.startsWith('q:')) {
      const qName = id.slice(2);
      const ans = r.execution?.answers?.find(a => (a.name || '').toLowerCase() === qName.toLowerCase());
      if (!ans) return { num: null, text: '', empty: true };
      const kind = (ans.kind || '').toLowerCase();
      if (kind === 'boolean' && ans.probability != null) return { num: Number(ans.probability), text: String(ans.probability), empty: false };
      if (kind === 'score' && ans.score != null) return { num: Number(ans.score), text: String(ans.score), empty: false };
      const text = String(ans.value ?? ans.level ?? '').trim();
      return { num: parseSortNumber(text), text, empty: text === '' };
    }
    if (id.startsWith('in:')) {
      const key = id.slice(3);
      const fields = r.fields || {};
      const matchKey = Object.keys(fields).find(k => k.toLowerCase() === key.toLowerCase());
      const raw = matchKey ? fields[matchKey] : null;
      if (raw == null || raw === '') return { num: null, text: '', empty: true };
      if (typeof raw === 'number') return Number.isFinite(raw) ? { num: raw, text: String(raw), empty: false } : { num: null, text: '', empty: true };
      if (typeof raw === 'boolean') return { num: raw ? 1 : 0, text: String(raw), empty: false };
      if (typeof raw === 'object') {
        const s = JSON.stringify(raw);
        const text = jsonChip(s, key)?.full ?? s;
        return { num: null, text, empty: text === '' };
      }
      const trimmed = String(raw).trim();
      return { num: parseSortNumber(trimmed), text: trimmed, empty: trimmed === '' };
    }
    return { num: null, text: '', empty: true };
  }

  function sortPipelineRecords(list) {
    const sort = pState.tableSort;
    if (!sort || !sort.col) return;
    const dir = sort.dir === 'desc' ? -1 : 1;
    const keyed = list.map((item, pos) => ({ item, pos, v: columnSortValue(item.r, sort.col) }));
    keyed.sort((a, b) => {
      if (a.v.empty && b.v.empty) return a.pos - b.pos;
      if (a.v.empty) return 1;
      if (b.v.empty) return -1;
      let cmp = 0;
      if (a.v.num != null && b.v.num != null) cmp = a.v.num - b.v.num;
      else cmp = a.v.text.localeCompare(b.v.text, undefined, { numeric: true, sensitivity: 'base' });
      return cmp !== 0 ? cmp * dir : a.pos - b.pos;
    });
    for (let i = 0; i < keyed.length; i++) list[i] = keyed[i].item;
  }

  function colSortBtn(id, labelHtml, name = '') {
    const active = pState.tableSort && pState.tableSort.col === id;
    const dir = active ? pState.tableSort.dir : '';
    const ind = active ? `<span class="pipe-col-sort-ind" aria-hidden="true">${dir === 'asc' ? '▲' : '▼'}</span>` : '';
    return `<button type="button" class="pipe-col-sort-btn ${active ? 'is-on' : ''}" title="${esc([name, t('pipe.sortBtn')].filter(Boolean).join(' · '))}" onclick="event.stopPropagation();toggleColumnSort('${jsAttr(esc(id))}')"><span>${labelHtml}</span>${ind}</button>`;
  }

  function toggleColumnSort(id) {
    const cur = pState.tableSort;
    if (!cur || cur.col !== id) pState.tableSort = { col: id, dir: 'asc' };
    else if (cur.dir === 'asc') pState.tableSort = { col: id, dir: 'desc' };
    else pState.tableSort = null;
    renderPipelineResultsTable();
  }

  function setColumnSort(id, dir) {
    if (pState.tableSort && pState.tableSort.col === id && pState.tableSort.dir === dir) pState.tableSort = null;
    else pState.tableSort = { col: id, dir };
    closeColumnFilter();
    renderPipelineResultsTable();
  }

  // ---- Excel-style per-column value filters (view-only, not saved) ----
  const BLANK_LABEL = () => t('pipe.filterBlank');
  function columnCellValue(r, id) {
    let v;
    if (id.startsWith('meta:')) v = metaCellValue(r, id.slice(5));
    else if (id.startsWith('q:')) v = formatQuestionCell(r.execution, id.slice(2));
    else {
      v = formatFieldVal(r.fields, id.slice(3));
      v = jsonChip(v, id.slice(3))?.full ?? v;
    }
    return (v == null || String(v).trim() === '') ? '' : String(v);
  }
  // Must match the text the built-in columns show in the table.
  function metaCellValue(r, col) {
    if (col === 'branch') return r.branchId ? (r.branchLabel || r.branchId) : t('pipe.branchUnmatched');
    if (col === 'route') {
      if (r.execution) return r.execution.routeLabel || r.execution.route;
      return r.skippedAi ? t('pipe.branchSkipBadge') : r.status === 'unmatched' ? t('pipe.branchUnmatched') : '';
    }
    if (col === 'chained') return (r.chainedResults || []).map(c => c.execution?.routeLabel || c.execution?.route).join(' ');
    if (col === 'status') return String(r.status || '').toUpperCase();
    return r.source;
  }
  function passColumnFilters(r) {
    const f = pState.columnFilters || {};
    for (const id of Object.keys(f)) {
      if (!f[id].includes(columnCellValue(r, id))) return false;
    }
    return true;
  }
  function colFilterBtn(id) {
    const on = !!(pState.columnFilters && pState.columnFilters[id]);
    return `<button type="button" class="pipe-col-filter-btn ${on ? 'is-on' : ''}" title="${esc(t('pipe.filterBtn'))}" aria-label="${esc(t('pipe.filterBtn'))}" onclick="event.stopPropagation();openColumnFilter(this,'${jsAttr(esc(id))}')">${on ? '▼' : '▾'}</button>`;
  }
  function closeColumnFilter() {
    document.getElementById('pipeColFilterPop')?.remove();
    document.removeEventListener('mousedown', onColFilterOutside, true);
  }
  function onColFilterOutside(e) {
    const pop = document.getElementById('pipeColFilterPop');
    if (pop && !pop.contains(e.target) && !e.target.closest('.pipe-col-filter-btn')) closeColumnFilter();
  }
  function openColumnFilter(btn, id) {
    const wasOpen = document.getElementById('pipeColFilterPop')?.dataset.col === id;
    closeColumnFilter();
    if (wasOpen) return;
    const records = pState.runResult?.records || [];
    const counts = new Map();
    for (const r of records) {
      const v = columnCellValue(r, id);
      counts.set(v, (counts.get(v) || 0) + 1);
    }
    const values = Array.from(counts.keys()).sort((a, b) => (a === '' ? 1 : b === '' ? -1 : a.localeCompare(b, undefined, { numeric: true })));
    const current = pState.columnFilters[id];
    const selected = new Set(current || values);
    const pop = document.createElement('div');
    pop.id = 'pipeColFilterPop';
    pop.className = 'pipe-col-filter-pop';
    pop.dataset.col = id;
    const label = v => v === '' ? BLANK_LABEL() : v;
    const render = () => {
      const q = (pop.querySelector('input[type=search]')?.value || '').trim().toLowerCase();
      const shown = values.filter(v => !q || label(v).toLowerCase().includes(q)).slice(0, 300);
      pop.querySelector('.pipe-col-filter-list').innerHTML = shown.map((v, i) =>
        `<label class="checkbox-inline"><input type="checkbox" data-i="${i}" ${selected.has(v) ? 'checked' : ''} /><span title="${esc(label(v))}">${esc(label(v))}</span><span class="muted small mono">${counts.get(v)}</span></label>`).join('')
        || `<div class="muted small">${esc(t('pipe.filterNone'))}</div>`;
      pop.querySelectorAll('.pipe-col-filter-list input').forEach(cb => cb.addEventListener('change', () => {
        const v = shown[Number(cb.dataset.i)];
        if (cb.checked) selected.add(v); else selected.delete(v);
      }));
      pop._shown = shown;
    };
    const sortAscOn = pState.tableSort?.col === id && pState.tableSort?.dir === 'asc';
    const sortDescOn = pState.tableSort?.col === id && pState.tableSort?.dir === 'desc';
    pop.innerHTML = `
      <div class="pipe-col-filter-sort">
        <button type="button" class="btn btn-default btn-sm ${sortAscOn ? 'is-on' : ''}" data-act="sort-asc">▲ ${esc(t('pipe.sortAsc'))}</button>
        <button type="button" class="btn btn-default btn-sm ${sortDescOn ? 'is-on' : ''}" data-act="sort-desc">▼ ${esc(t('pipe.sortDesc'))}</button>
      </div>
      <input type="search" placeholder="${esc(t('pipe.filterSearch'))}" />
      <div class="pipe-col-filter-actions">
        <button type="button" class="btn btn-default btn-sm" data-act="all">${esc(t('pipe.filterSelectAll'))}</button>
        <button type="button" class="btn btn-default btn-sm" data-act="none">${esc(t('pipe.filterClearSel'))}</button>
      </div>
      <div class="pipe-col-filter-list"></div>
      <div class="pipe-col-filter-actions">
        <button type="button" class="btn btn-default btn-sm" data-act="reset">${esc(t('pipe.filterReset'))}</button>
        <button type="button" class="btn btn-primary btn-sm" data-act="ok">OK</button>
      </div>`;
    document.body.appendChild(pop);
    const r = btn.getBoundingClientRect();
    pop.style.top = Math.min(r.bottom + 4, window.innerHeight - 380) + 'px';
    pop.style.left = Math.max(8, Math.min(r.left, window.innerWidth - 270)) + 'px';
    render();
    pop.querySelector('input[type=search]').addEventListener('input', render);
    pop.querySelector('input[type=search]').focus();
    pop.addEventListener('click', e => {
      const act = e.target.closest('[data-act]')?.dataset.act;
      if (!act) return;
      if (act === 'sort-asc') { setColumnSort(id, 'asc'); return; }
      if (act === 'sort-desc') { setColumnSort(id, 'desc'); return; }
      if (act === 'all') { (pop._shown || []).forEach(v => selected.add(v)); render(); return; }
      if (act === 'none') { (pop._shown || []).forEach(v => selected.delete(v)); render(); return; }
      if (act === 'reset') delete pState.columnFilters[id];
      else if (selected.size >= values.length) delete pState.columnFilters[id];
      else pState.columnFilters[id] = values.filter(v => selected.has(v));
      closeColumnFilter();
      renderPipelineResultsTable();
    });
    pop.addEventListener('keydown', e => { if (e.key === 'Escape') closeColumnFilter(); });
    document.addEventListener('mousedown', onColFilterOutside, true);
  }

  function toggleColumnPin(colKey) {
    const i = pState.pinnedColumns.indexOf(colKey);
    if (i >= 0) pState.pinnedColumns.splice(i, 1);
    else pState.pinnedColumns.push(colKey);
    pState.pipeline.tableConfig = pState.pipeline.tableConfig || {};
    pState.pipeline.tableConfig.pinnedColumns = [...pState.pinnedColumns];
    renderPipelineResultsTable();
    updatePipelineDirtyUi();
  }

  // A table's own horizontal scrollbar sits below its last row, so a copy stays stuck to the bottom of the visible area.
  // Also keeps thead cells pinned to the top of the vertical scroll container (.pipe-drawer-body) even though .table-wrap has overflow-x: auto.
  const stickyTheadSyncers = [];
  function attachStickyHScroll(wrap) {
    const table = wrap?.querySelector('table');
    if (!table) return;
    const bar = document.createElement('div');
    bar.className = 'pipe-hscroll hidden';
    bar.appendChild(document.createElement('div'));
    wrap.after(bar);
    wrap.classList.add('has-hscroll');
    bar.addEventListener('scroll', () => { wrap.scrollLeft = bar.scrollLeft; });
    wrap.addEventListener('scroll', () => { bar.scrollLeft = wrap.scrollLeft; });
    const syncThead = () => {
      const thead = table.querySelector('thead');
      if (!thead || wrap.classList.contains('hidden') || !table.offsetHeight) {
        table.style.setProperty('--pipe-thead-y', '0px');
        return;
      }
      const scroller = wrap.closest('.pipe-drawer-body');
      const clipTop = (scroller && scroller.scrollHeight > scroller.clientHeight + 1)
        ? scroller.getBoundingClientRect().top
        : (document.querySelector('#pipelineWorkspace .page-head')?.getBoundingClientRect().bottom || 0);
      const tRect = table.getBoundingClientRect();
      const maxOffset = Math.max(0, tRect.height - thead.offsetHeight);
      const offset = Math.max(0, Math.min(maxOffset, clipTop - tRect.top));
      table.style.setProperty('--pipe-thead-y', `${Math.round(offset)}px`);
    };
    const sync = () => {
      bar.classList.toggle('hidden', wrap.scrollWidth <= wrap.clientWidth);
      bar.firstChild.style.width = wrap.scrollWidth + 'px';
      bar.scrollLeft = wrap.scrollLeft;
      syncThead();
    };
    const observer = new ResizeObserver(sync);
    observer.observe(wrap);
    observer.observe(table);
    const scroller = wrap.closest('.pipe-drawer-body');
    if (scroller) {
      scroller.addEventListener('scroll', syncThead, { passive: true });
      observer.observe(scroller);
    }
    window.addEventListener('scroll', syncThead, { passive: true });
    window.addEventListener('resize', syncThead, { passive: true });
    stickyTheadSyncers.push(syncThead);
  }
  ['pipePreviewWrap', 'batchResultsWrap'].forEach(id => attachStickyHScroll(document.getElementById(id)));

  function syncStickyTheads() {
    for (const fn of stickyTheadSyncers) fn();
  }

  function applyStickyColumns() {
    const table = document.querySelector('#batchResultsWrap table');
    if (!table) return;
    const head = table.querySelector('thead tr');
    if (!head) return;
    const n = Math.min(head.children.length, 2 + (table.dataset.pinCount ? Number(table.dataset.pinCount) : 0));
    const rows = [head, ...table.querySelectorAll('tbody tr')];
    // Read every width before writing: alternating makes the browser lay the whole table out once per column.
    const widths = Array.from({ length: n }, (_, i) => head.children[i].getBoundingClientRect().width);
    let left = 0;
    for (let i = 0; i < n; i++) {
      rows.forEach(tr => {
        const c = tr.children[i];
        if (!c) return;
        c.classList.add('pipe-sticky');
        c.classList.toggle('pipe-sticky-edge', i === n - 1);
        c.style.left = left + 'px';
      });
      left += widths[i];
    }
    syncStickyTheads();
  }

  function toggleSelectPipelineRecord(recordId, checked) {
    if (checked) pState.selectedRecordIds.add(recordId);
    else pState.selectedRecordIds.delete(recordId);
    updateSelectionBar();
  }

  function toggleSelectAllFiltered(checked) {
    const run = pState.runResult;
    const records = run?.records || [];
    const hasBranches = !!(run?.hasBranches || (run?.branchSummaries && run.branchSummaries.length) || records.some(r => r.branchId));
    const activeBranchId = hasBranches ? (pState.resultBranchFilter || '') : '';
    const routeFilter = document.getElementById('pipeRouteFilterSelect')?.value || '';
    const keyword = (document.getElementById('pipeResultSearchInput')?.value || '').trim().toLowerCase();
    for (const r of records) {
      if (activeBranchId === '__unmatched__') {
        if (r.status !== 'unmatched' && r.branchId) continue;
      } else if (activeBranchId) {
        if ((r.branchId || '').toLowerCase() !== activeBranchId.toLowerCase()) continue;
      }
      if (routeFilter && (r.execution?.route || '').toLowerCase() !== routeFilter.toLowerCase()) continue;
      if (!passColumnFilters(r) || !isHanded(r)) continue;
      if (keyword) {
        const blob = `${r.source} ${r.branchLabel || ''} ${r.branchId || ''} ${r.execution?.route || ''} ${r.execution?.routeLabel || ''} ${JSON.stringify(r.fields || {})}`.toLowerCase();
        if (!blob.includes(keyword)) continue;
      }
      if (checked) pState.selectedRecordIds.add(r.recordId);
      else pState.selectedRecordIds.delete(r.recordId);
    }
    renderPipelineResultsTable();
  }

  function updateSelectionBar() {
    const bar = document.getElementById('pipeSelectionBar');
    const countEl = document.getElementById('pipeSelectionCount');
    const n = pState.selectedRecordIds.size;
    bar?.classList.toggle('hidden', n === 0);
    if (countEl) countEl.textContent = t('pipe.selectedCount', { n });
  }

  function selectPipelineRecord(idx) {
    const rec = pState.runResult?.records?.[idx];
    if (!rec) return;
    pState.selectedRecordIndex = idx;
    const kindEl = document.getElementById('playContextKind');
    const textEl = document.getElementById('playContextText');
    if (kindEl) kindEl.value = rec.contextKind || 'text';
    if (textEl) textEl.value = rec.contextText || '';
    if (rec.execution) {
      state.selectedCaseIndex = -1;
      state.lastExecution = rec.execution;
      if (typeof renderQuickTestButtons === 'function') renderQuickTestButtons();
      if (typeof renderFlowDiagram === 'function') renderFlowDiagram();
      if (typeof renderExecutionSummary === 'function') renderExecutionSummary();
    }
    // Only the highlight moves: rebuilding the table or the board would also replay the card animations.
    document.querySelectorAll('#batchResultsTbody tr').forEach(tr =>
      tr.classList.toggle('batch-row-selected', Number(tr.dataset.recordIdx) === idx));
    document.querySelectorAll('#kitBoard .kit-bcard[data-idx]').forEach(card =>
      card.classList.toggle('is-selected', Number(card.dataset.idx) === idx));
    renderRecordTrail();
  }

  /* Record detail: the full input, every answer against its criteria, and where the record went,
     so a reviewer can check the judgment before approving post-actions. ←/→ walk the same lane.
     onStep replaces selecting the record on the Edit side, for a list that keeps its own place. */
  function openPipelineRecordDetail(idx, laneIdx, onStep) {
    const recs = pState.runResult?.records || [];
    if (!recs[idx]) return;
    const route = recs[idx].execution?.route;
    pState.recordDetail = {
      idx,
      onStep,
      list: Array.isArray(laneIdx) && laneIdx.includes(idx)
        ? laneIdx
        : recs.map((r, i) => (r.execution?.route === route ? i : -1)).filter(i => i >= 0)
    };
    if (!pState.recordDetail.list.includes(idx)) pState.recordDetail.list = [idx];
    renderPipelineRecordDetail();
    openModalById('recordDetailModal');
  }

  // Table rows walk the table as currently filtered, not the route lane.
  function openPipelineRecordFromTable(idx) {
    selectPipelineRecord(idx);
    const order = pState.tableOrder?.includes(idx) ? pState.tableOrder.slice() : null;
    openPipelineRecordDetail(idx, order);
  }

  function stepPipelineRecordDetail(delta) {
    const d = pState.recordDetail;
    if (!d) return;
    const pos = d.list.indexOf(d.idx);
    const next = d.list[pos + delta];
    if (next == null) return;
    d.idx = next;
    if (d.onStep) d.onStep(pState.runResult.records[next].recordId);
    else selectPipelineRecord(next);
    renderPipelineRecordDetail();
  }

  function recordCriteriaHtml(q, a) {
    if (!q) return '';
    const hit = cond => cond ? ' is-hit' : '';
    const probs = a.probabilities || {};
    const pct = v => v == null ? '' : ` <span class="mono muted">${(Number(v) * 100).toFixed(0)}%</span>`;
    let items = '';
    if (q.kind === 'boolean') {
      const p = Number(a.probability ?? NaN);
      const yes = Number.isFinite(p) && p >= 0.5;
      items = `${q.whenTrue ? `<li class="${hit(yes)}"><span class="criteria-key">YES</span>${esc(q.whenTrue)}</li>` : ''}
        ${q.whenFalse ? `<li class="${hit(Number.isFinite(p) && !yes)}"><span class="criteria-key">NO</span>${esc(q.whenFalse)}</li>` : ''}`;
    } else if (q.kind === 'choice') {
      items = (q.options || []).map(o => `<li class="${hit(o.value === a.value)}"><span class="criteria-key mono">${esc(o.value)}</span>${esc(o.description || '')}${pct(probs[o.value])}</li>`).join('');
    } else if (q.kind === 'score') {
      items = (q.levels || []).map(l => `<li class="${hit(l.label === a.level)}"><span class="criteria-key mono">${esc(l.label)}</span>${esc(l.description || '')}${pct(probs[l.label])}</li>`).join('');
    }
    return items.trim() ? `<ul class="criteria-list">${items}</ul>` : '';
  }

  // Profile definitions as judged, by key and hash. null means that version is no longer kept.
  const judgedProfiles = new Map();

  // The wording comes from the version that judged the record: the current profile may say something else.
  // undefined while it is read, null when it is no longer kept.
  function judgedProfileOf(rec) {
    const ex = rec.execution;
    if (!ex || ex.errorKind || rec.status !== 'ok' || !ex.profileKey || !ex.profileHash) return null;
    const cacheKey = `${ex.profileKey}|${ex.profileHash}`;
    if (!judgedProfiles.has(cacheKey)) {
      judgedProfiles.set(cacheKey, undefined);
      const path = ex.profileKey.split('/').map(encodeURIComponent).join('/');
      api(`/api/versions/profile/${path}?hash=${encodeURIComponent(ex.profileHash)}`)
        .then(res => {
          judgedProfiles.set(cacheKey, res.definition || null);
          // The dialog may show another record by now: draw whatever it shows.
          if (!document.getElementById('recordDetailModal').classList.contains('hidden')) renderPipelineRecordDetail();
        })
        .catch(e => {
          if (e.status === 404) judgedProfiles.set(cacheKey, null);
          else judgedProfiles.delete(cacheKey);
        });
    }
    return judgedProfiles.get(cacheKey);
  }

  const describedBy = () => [pState.pipeline?.profileKey, ...(pState.pipeline?.branches || []).map(b => b.profileKey)].filter(Boolean).map(k => getProfileByKey(k));

  // What was opened in one record stays open in the next.
  const recordDetailOpen = new Set();
  const keepAttrs = key => `data-keep="${esc(key)}" onclick="keepRecordDetailOpen(this, event)" ${recordDetailOpen.has(key) ? 'open' : ''}`;
  // On the press, which comes before it opens: the toggle event is too late when the next record follows at once.
  function keepRecordDetailOpen(el, e) {
    if (e.target.closest('summary')?.parentElement === el) recordDetailOpen[el.open ? 'delete' : 'add'](el.dataset.keep);
  }

  const reasonTag = by => `<span class="rec-by" title="${esc(t(by === 'calc' ? 'pipe.detailByCalc' : 'pipe.detailByAi'))}">${esc(t(by === 'calc' ? 'use.byCalc' : 'use.byAi'))}</span>`;
  const reasonHtml = x => `<li><div class="rec-reason">${x.by ? reasonTag(x.by) : ''}<span class="rec-reason-text"${x.input || x.question ? ` title="${esc(x.input || x.question)}"` : ''}>${window.plainWords.reasonText(x)}</span>${x.sure == null ? '' : `<small>${esc(t('pipe.detailSure', { p: `${Math.round(x.sure * 100)}%` }))}</small>`}</div></li>`;
  const reasonsHtml = list => `<div class="rec-detail-section" id="recordDetailReason"><div class="rec-detail-label">${esc(t(list.length > 1 ? 'pipe.detailReasons' : 'pipe.detailReason', { n: list.length }))}</div><ul class="rec-reasons">${list.map(reasonHtml).join('')}</ul></div>`;

  /* One question with its answer. The other choices are behind the answer. */
  function recordAnswerHtml(q, a, ex, primary, unused) {
    const share = v => v == null || Number.isNaN(Number(v)) ? '' : t('pipe.detailSure', { p: `${Math.round(Number(v) * 100)}%` });
    const notes = [], picked = a.value ?? a.level;
    // The answer itself is a tag; what it means stands next to it.
    let value = '', gauge = '', tag = window.plainWords.resultTag(t('pipe.detailPicked')), text = window.plainWords.answerText(q, a);
    if (a.kind === 'boolean' && a.probability != null) {
      const p = Number(a.probability);
      value = share(window.plainWords.certainty(a));
      tag = window.plainWords.yesNoTag(p >= 0.5);
      text = (p >= 0.5 ? q?.whenTrue : q?.whenFalse) || (q?.instructions ? '' : a.name);
      if (a.name === primary) {
        const at = v => Math.min(100, Math.max(0, v * 100));
        gauge = `<div class="rec-detail-track"><i class="fill" style="width:${at(p)}%"></i><i class="mark warn" style="left:${at(ex.warnThreshold)}%"></i><i class="mark thr" style="left:${at(ex.threshold)}%"></i></div>`;
        notes.push(esc(t('pipe.detailGate', { p: formatPercent(p), warn: shortPercent(ex.warnThreshold), thr: shortPercent(ex.threshold) })));
      }
    } else if (a.kind === 'choice') {
      value = share(window.plainWords.certainty(a));
    } else if (a.kind === 'score') {
      value = share(window.plainWords.certainty(a));
      tag = window.plainWords.resultTag(a.level || '-');
      text = window.plainWords.lead(q?.levels?.find(l => l.label === a.level)?.description);
      if (a.score != null) notes.push(esc(t('pipe.detailScore', { n: Number(a.score).toFixed(2) })));
    } else if (a.kind === 'refused') value = window.plainWords.refusedText(a) ? '' : 'refused';
    if (unused) notes.unshift(`<b>${esc(t('pipe.detailUnused'))}</b>`);
    const line = `${tag}<span class="rec-ans-text" title="${esc(picked != null ? `${a.name} = ${picked}` : a.name)}">${esc(text)}</span><b class="rec-ans-value">${esc(value)}</b>`;
    const under = gauge + (notes.length ? `<div class="rec-ans-notes">${notes.join('<i>·</i>')}</div>` : '');
    const crit = recordCriteriaHtml(q, a);
    return `<div class="rec-qa">${q?.instructions ? `<p class="rec-q">${esc(q.instructions)}</p>` : ''}${crit
      ? `<details class="rec-ans" ${keepAttrs('q:' + a.name)}><summary title="${esc(t('pipe.detailCriteria'))}">${line}${under}</summary><div class="rec-detail-criteria">${crit}</div></details>`
      : `<div class="rec-ans"><div class="rec-ans-line">${line}${under}</div></div>`}</div>`;
  }

  /* Why the record went where it did; then, closed, every answer of the AI and how the rule works. */
  function recordJudgementHtml(rec, judgedBy, profile) {
    const ex = rec.execution, words = window.plainWords;
    const how = rows => {
      const list = rows.filter(([, v]) => v);
      return list.length ? `<details class="rec-detail-more" ${keepAttrs('how')}><summary>${esc(t('pipe.detailHow'))}</summary><dl class="rec-how">${list.map(([k, v, mono]) => `<dt>${esc(t(k))}</dt><dd${mono ? ' class="mono"' : ''}>${esc(v)}</dd>`).join('')}</dl></details>` : '';
    };
    if (!ex) {
      if (!rec.skippedAi) return { why: '', more: '' };
      const branch = (pState.pipeline.branches || []).find(b => b.id === rec.branchId);
      const why = words.branchReasons(branch, rec.fields, describedBy());
      return { why: why.length ? reasonsHtml(why) : '',
        more: how([['pipe.detailHowBranch', branch?.label || branch?.id], ['pipe.detailRule', branch && !branch.condition?.isDefault && describeCondition(branch.condition, 0, 0), true]]) };
    }
    const answers = ex.answers || [], primary = ex.primaryQuestion || profile?.primaryQuestion;
    const question = name => (profile?.questions || []).find(q => words.same(q.name, name));
    const route = judgedBy ? explainRoute(ex, judgedBy) : null;
    let why = [];
    if (route?.text) {
      why = words.routeReasons(ex, judgedBy);
      if (!why.length) why.push({ by: '', text: words.routeParts(ex.routeDescription).when || t('use.otherwise') });
    }
    // An answer no route reads was only asked for information: it can say something else than the conclusion.
    const read = new Set((judgedBy?.routes || []).flatMap(r => conditionQuestions(r.condition)).concat((judgedBy?.questions || []).map(q => q.explainedBy)).filter(Boolean).map(n => n.toLowerCase()));
    const rows = answers.map(a => recordAnswerHtml(question(a.name), a, ex, primary, !!judgedBy && !read.has(a.name.toLowerCase()))).join('');
    return {
      why: why.length ? reasonsHtml(why) : '',
      // Without reasons (the version that judged is gone) the answers are all there is to read.
      more: (rows ? `<details class="rec-detail-more" ${judgedBy === null ? 'open' : keepAttrs('answers')}><summary>${esc(t('pipe.detailAllAnswers', { n: answers.length }))}</summary><div class="rec-answers">${rows}</div></details>` : '')
        + how([['pipe.detailHowBranch', rec.branchLabel || rec.branchId], ['pipe.detailHowProfile', profile?.name], ['pipe.detailHowRoute', words.routeParts(ex.routeDescription).when && ex.routeDescription],
          ['pipe.detailRule', route?.text, true], ['pipe.detailHowRun', [ex.mode, ex.model, `${ex.latencyMs} ms`].filter(Boolean).join(' · ')]])
    };
  }

  function renderPipelineRecordDetail() {
    const d = pState.recordDetail;
    const rec = pState.runResult?.records?.[d?.idx];
    const head = document.getElementById('recordDetailHead');
    const body = document.getElementById('recordDetailBody');
    const posEl = document.getElementById('recordDetailPos');
    if (!rec || !head || !body) return;
    const ex = rec.execution;
    const judgedBy = judgedProfileOf(rec);
    const profile = judgedBy || getProfileByKey(ex?.profileKey || rec.profileKey) || getProfileByKey(pState.pipeline.profileKey);
    if (posEl) posEl.textContent = `${d.list.indexOf(d.idx) + 1} / ${d.list.length}`;

    // The conclusion comes first in the body: the title only says which record this is.
    const verdictBadge = ex
      ? `<span class="badge badge-${esc(ex.routeColor || 'info')}">${esc(ex.routeLabel || ex.route)}</span>`
      : rec.skippedAi
        ? `<span class="badge badge-${esc(rec.branchColor || 'info')}">${esc(rec.branchLabel || rec.branchId || t('pipe.branchSkipBadge'))}</span>`
        : rec.status === 'unmatched'
          ? `<span class="badge badge-warn">${esc(t('pipe.branchUnmatched'))}</span>`
          : `<span class="badge badge-fail">${esc(rec.status)}</span>`;
    // What to do about it comes right under the conclusion.
    const todo = window.plainWords.routeParts(ex?.routeDescription).todo;
    const verdictNote = rec.skippedAi && !pState.pipeline.preprocess?.llm?.enabled ? t('pipe.detailNoAi') : window.plainWords.longNote(rec);
    const judgement = recordJudgementHtml(rec, judgedBy, profile);

    head.innerHTML = `<h3 class="mono">${esc(rec.source || rec.recordId)}</h3>`;

    const formatPrettyJson = raw => {
      if (raw == null) return { text: '', isJson: false, parsed: null };
      if (typeof raw === 'object') {
        try { return { text: JSON.stringify(raw, null, 2), isJson: true, parsed: raw }; } catch { return { text: String(raw), isJson: false, parsed: null }; }
      }
      const s = String(raw);
      const t0 = s.trim();
      if ((t0.startsWith('{') && t0.endsWith('}')) || (t0.startsWith('[') && t0.endsWith(']'))) {
        try {
          const parsed = JSON.parse(t0);
          if (parsed && typeof parsed === 'object') return { text: JSON.stringify(parsed, null, 2), isJson: true, parsed };
        } catch {
          // Not valid JSON; keep raw text
        }
      }
      return { text: s, isJson: false, parsed: null };
    };

    const highlightJsonHtml = text => {
      const tokenRe = /("(?:\\u[a-fA-F0-9]{4}|\\[^u]|[^\\"])*")(\s*:)?|\b(true|false|null)\b|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?|[{}[\],:]/g;
      let out = '';
      let last = 0;
      for (const m of text.matchAll(tokenRe)) {
        if (m.index > last) out += esc(text.slice(last, m.index));
        const tok = m[0];
        if (m[1]) {
          out += `<span class="${m[2] ? 'j-key' : 'j-str'}">${esc(m[1])}</span>${m[2] ? `<span class="j-punc">${esc(m[2])}</span>` : ''}`;
        } else if (m[3] === 'true') {
          out += '<span class="j-bool-t">true</span>';
        } else if (m[3] === 'false') {
          out += '<span class="j-bool-f">false</span>';
        } else if (m[3] === 'null') {
          out += '<span class="j-null">null</span>';
        } else if (/^[{}[\],:]$/.test(tok)) {
          out += `<span class="j-punc">${esc(tok)}</span>`;
        } else {
          out += `<span class="j-num">${esc(tok)}</span>`;
        }
        last = m.index + tok.length;
      }
      if (last < text.length) out += esc(text.slice(last));
      return out;
    };

    const renderJsonPrimitive = v => {
      if (v === null) return `<span class="rec-json-val is-null">${esc(t('pipe.detailUnknown'))}</span>`;
      // Not colored as good or bad: only the pipeline knows which one is good.
      if (typeof v === 'boolean') return window.plainWords.yesNoTag(v);
      if (typeof v === 'number') return `<span class="rec-json-val is-num">${esc(String(v))}</span>`;
      if (typeof v === 'string') {
        if (v === '') return `<span class="rec-json-val is-empty">${esc(t('pipe.detailEmpty'))}</span>`;
        return `<span class="rec-json-val is-str">${esc(v)}</span>`;
      }
      return `<span class="rec-json-val">${esc(String(v))}</span>`;
    };

    const keyHtml = (key, schema) => schema?.description
      ? `<span class="rec-json-key is-told">${esc(window.plainWords.lead(schema.description))}</span>`
      : `<span class="rec-json-key">${esc(key)}</span>`;
    const itemsHtml = (list, schema, depth, path) => list.map((item, idx) => item !== null && typeof item === 'object'
      ? renderJsonNode(item, `[${idx}]`, schema?.items, depth, `${path}[${idx}]`)
      : `<div class="rec-json-arr-item"><span class="rec-json-arr-idx">${idx + 1}.</span>${renderJsonPrimitive(item)}</div>`).join('');

    // The name used in conditions and scripts is in the tooltip: it says nothing to a person who reads the result.
    const childrenHtml = (val, schema, depth, path) => Object.entries(val).map(([k, v]) => renderJsonNode(v, k, schema?.properties?.[k], depth, path ? `${path}.${k}` : k)).join('');
    const renderJsonNode = (val, key, schema, depth, path) => {
      const lead = window.plainWords.lead(schema?.description), hint = schema?.description?.replace(/。\s*$/, '') === lead || !lead ? path : `${path}: ${schema.description}`;
      const row = html => `<div class="rec-json-row" title="${esc(hint)}">${keyHtml(key, schema)}${html}</div>`;
      if (val === null || typeof val !== 'object') return row(renderJsonPrimitive(val));
      const isList = Array.isArray(val), entries = isList ? val : Object.entries(val);
      if (!entries.length) return row(`<span class="rec-json-val is-empty">${esc(t('pipe.detailEmpty'))}</span>`);
      return `<details class="rec-json-group" ${depth < 2 ? 'open' : ''}>
        <summary title="${esc(hint)}">${keyHtml(key, schema)}<span class="rec-json-count">${isList ? `[${val.length}]` : entries.length}</span></summary>
        <div class="rec-json-children">${isList ? itemsHtml(val, schema, depth + 1, path) : childrenHtml(val, schema, depth + 1, path)}</div>
      </details>`;
    };

    const isGroup = v => !!v && typeof v === 'object' && !Array.isArray(v) && Object.keys(v).length > 0;
    const treeHtml = html => `<div class="rec-json-tree">${html}</div>`;
    const materialHead = (text, title = '', note = '') => `<h4 class="rec-material-head"${title ? ` title="${esc(title)}"` : ''}>${esc(text)}${note}</h4>`;

    /* What was looked at, and what a script found out about it ("checks" by convention), apart from each other.
       Checks that the LLM step of the preprocessing wrote are not a calculation and stay with the rest. */
    const materialHtml = (parsed, schema) => {
      if (Array.isArray(parsed)) return treeHtml(itemsHtml(parsed, schema, 0, ''));
      const llm = pState.pipeline.preprocess?.llm;
      const byAi = k => llm?.enabled && [llm.outputField, ...Object.keys(llm.outputSchema?.properties || {})].some(x => window.plainWords.same(x, k));
      const checks = Object.keys(parsed).find(k => window.plainWords.same(k, 'checks') && isGroup(parsed[k]) && !byAi(k));
      if (!checks) return treeHtml(childrenHtml(parsed, schema, 0, ''));
      const rest = Object.fromEntries(Object.entries(parsed).filter(([k]) => k !== checks));
      const groups = Object.keys(rest).filter(k => isGroup(rest[k]));
      // The only group inside gives its name to the whole part instead of adding a level.
      const only = groups.length === 1 && window.plainWords.shortTold(schema?.properties?.[groups[0]]?.description);
      const content = Object.entries(rest).map(([k, v]) => only && k === groups[0]
        ? childrenHtml(v, schema.properties[k], 1, k)
        : renderJsonNode(v, k, schema?.properties?.[k], 0, k)).join('');
      return `${content ? materialHead(only || t('pipe.detailContent'), only ? groups[0] : '') + treeHtml(content) : ''}
        ${materialHead(t('pipe.detailChecks'), [checks, schema?.properties?.[checks]?.description].filter(Boolean).join(': '), `<small>${esc(t('pipe.detailChecksNoAi'))}</small>`)}
        ${treeHtml(childrenHtml(parsed[checks], schema?.properties?.[checks], 1, checks))}`;
    };

    const fieldEntries = Object.entries(rec.fields || {}).filter(([k]) => !/^(content|text|body|contextText)$/i.test(k));
    const fieldsTable = list => `<table class="rec-detail-fields">${list.map(([k, v]) => {
      const formatted = formatPrettyJson(v);
      const cellHtml = formatted.isJson ? highlightJsonHtml(formatted.text) : esc(formatted.text);
      return `<tr><th class="mono">${esc(k)}</th><td class="${formatted.isJson ? 'mono is-json' : ''}">${cellHtml}</td></tr>`;
    }).join('')}</table>`;
    // Most fields repeat the input. What later AI steps wrote is new, so it stays in sight.
    const aiFields = collectAiOutputFields(), isAiField = ([k]) => aiFields.has(k.toLowerCase());
    const wrote = fieldEntries.filter(isAiField), raw = fieldEntries.filter(e => !isAiField(e));

    const trail = (ex || rec.skippedAi) ? buildRecordTrail(rec) : { steps: [] };
    const after = trail.steps.filter(s => s.kind === 'script').map(s => {
      const cls = s.status === 'ok' ? 'badge-pass' : s.status === 'pending_approval' ? 'badge-warn' : s.status === 'skipped' ? '' : 'badge-fail';
      const st = s.status === 'pending_approval' ? t('pipe.pendingApproval') : String(s.status || '').toUpperCase();
      return `<li><span>⚙ ${esc(s.title)}</span> <span class="badge ${cls}">${esc(st)}</span></li>`;
    }).join('');

    const inputFormatted = formatPrettyJson(rec.contextText || rec.contextPreview || '');
    const jsonView = localStorage.getItem('ds.recDetailJsonView') === 'raw' ? 'raw' : 'tree';
    pState.recordDetailInputText = inputFormatted.text;

    const inputBodyHtml = inputFormatted.isJson
      ? (jsonView === 'tree'
        ? materialHtml(inputFormatted.parsed, profile?.inputSchema)
        : `<pre class="code-pre rec-detail-text">${highlightJsonHtml(inputFormatted.text)}</pre>`)
      : `<pre class="code-pre rec-detail-text">${esc(inputFormatted.text)}</pre>`;

    const inputToolsHtml = `<div class="rec-detail-input-tools">
      ${inputFormatted.isJson ? `<div class="rec-detail-view-seg" role="group">
        <button type="button" class="${jsonView === 'tree' ? 'is-on' : ''}" onclick="setRecordDetailJsonView('tree')">${esc(t('pipe.detailViewTree'))}</button>
        <button type="button" class="${jsonView === 'raw' ? 'is-on' : ''}" onclick="setRecordDetailJsonView('raw')">${esc(t('pipe.detailViewRaw'))}</button>
      </div>` : ''}
      <button type="button" class="btn btn-default btn-sm" onclick="copyRecordDetailInput(this)">${esc(t('common.copy'))}</button>
    </div>`;

    body.innerHTML = `
      <div class="rec-detail-grid">
        <div class="rec-detail-col rec-detail-verdict">
          <div class="rec-detail-section" id="recordDetailVerdict"><div class="rec-detail-label">${esc(t('pipe.detailVerdict'))}</div>${verdictBadge}${todo ? `<p class="rec-detail-todo">${esc(todo)}</p>` : ''}${verdictNote ? `<p class="rec-detail-reason">${esc(verdictNote)}</p>` : ''}</div>
          ${window.inputMatch.recordHtml(ex, profile?.inputSchema)}
          ${ex?.errorMessage || rec.note ? `<div class="small" style="color:var(--danger-fg);">${esc(ex?.errorMessage || rec.note)}</div>` : ''}
          ${judgement.why}
          ${wrote.length ? `<div class="rec-detail-section"><div class="rec-detail-label">${esc(t('use.wrote'))}</div>${fieldsTable(wrote)}</div>` : ''}
          ${judgement.more ? `<div class="rec-detail-section rec-detail-folds">${judgement.more}</div>` : ''}
          ${after ? `<div class="rec-detail-section"><div class="rec-detail-label">${esc(t('pipe.detailAfter'))}</div><ul class="rec-detail-after">${after}</ul></div>` : ''}
        </div>
        <div class="rec-detail-col rec-detail-material">
          <div class="rec-detail-label-row">
            <div class="rec-detail-label">${esc(t('pipe.detailInput'))}${rec.truncated ? ` <span class="badge badge-warn">truncated</span>` : ''}</div>
            ${inputToolsHtml}
          </div>
          ${inputBodyHtml}
          ${raw.length ? `<details class="rec-detail-more" ${keepAttrs('fields')}><summary>${esc(t('pipe.detailFields'))}</summary>${fieldsTable(raw)}</details>` : ''}
        </div>
      </div>
      <div class="modal-footer">
        <span class="muted small">${esc(t('pipe.detailKeys'))}</span>
        ${state?.doc && ex && !window.isUseSide?.() ? `<button class="btn btn-default btn-sm" type="button" onclick="addPipelineRecordAsTest(${d.idx})">${esc(t('pipe.detailAddTest'))}</button>` : ''}
        <button class="btn btn-default btn-sm" type="button" onclick="closeModal('recordDetailModal')">${esc(t('common.close'))}</button>
      </div>`;
  }

  function setRecordDetailJsonView(mode) {
    localStorage.setItem('ds.recDetailJsonView', mode === 'raw' ? 'raw' : 'tree');
    renderPipelineRecordDetail();
  }

  function copyRecordDetailInput(btn) {
    const text = pState.recordDetailInputText || '';
    if (!navigator.clipboard?.writeText) return;
    navigator.clipboard.writeText(text).then(() => {
      if (!btn) return;
      const prev = btn.textContent;
      btn.textContent = t('pipe.detailCopied');
      setTimeout(() => { if (btn.isConnected) btn.textContent = prev; }, 1200);
    }).catch(() => {});
  }

  document.addEventListener('keydown', e => {
    const modal = document.getElementById('recordDetailModal');
    if (!modal || modal.classList.contains('hidden') || e.isComposing) return;
    if (e.target?.closest?.('input, textarea, select, [contenteditable="true"]')) return;
    if (e.key === 'ArrowLeft') { e.preventDefault(); stepPipelineRecordDetail(-1); }
    else if (e.key === 'ArrowRight') { e.preventDefault(); stepPipelineRecordDetail(1); }
  });

  function addPipelineRecordAsTest(idx) {
    const rec = pState.runResult?.records?.[idx];
    if (!state?.doc || !rec?.execution) return;
    const recProfKey = rec.execution.profileKey || rec.profileKey || '';
    if (recProfKey && state.doc.profileKey && recProfKey.toLowerCase() !== state.doc.profileKey.toLowerCase()) {
      showToast(`Target profile mismatch: record used "${recProfKey}", but "${state.doc.profileKey}" is open.`, true);
      return;
    }
    const cases = state.doc.testSuite.cases;
    const nextNo = String(cases.length + 1).padStart(2, '0');
    cases.push({
      id: `TC-${nextNo}`,
      name: `Pipeline: ${rec.source}`,
      caller: 'Pipeline Capture',
      contextKind: rec.contextKind || 'text',
      contextText: rec.contextText || '',
      expectedRoute: rec.execution?.route || state.doc.profile.routes?.[0]?.id || 'allow',
      mockAnswers: rec.execution?.answers?.length ? rec.execution.answers : null
    });
    if (typeof markDirty === 'function') markDirty(true);
    const tcCountEl = document.getElementById('tabTestCount');
    if (tcCountEl) tcCountEl.textContent = String(cases.length);
    if (typeof renderQuickTestButtons === 'function') renderQuickTestButtons();
    if (typeof renderTestCasesTable === 'function') renderTestCasesTable();
    showToast(t('toast.batchAddedTest', { path: rec.source, id: `TC-${nextNo}` }));
  }

  /* Selection Actions */
  function getSelectedPipelineRecords() {
    const records = pState.runResult?.records || [];
    return records.filter(r => pState.selectedRecordIds.has(r.recordId));
  }

  async function rerunSelectedPipelineRecords() {
    if (blockForeignRun()) return;
    const selected = getSelectedPipelineRecords();
    if (!selected.length) return;
    try {
      if (isBranchedPipeline() || pState.runResult?.hasBranches) {
        const aiSelected = selected.filter(r => !r.skippedAi && r.status !== 'unmatched' && (r.profileKey || r.execution?.profileKey));
        if (!aiSelected.length) return;
        const groups = new Map();
        for (const r of aiSelected) {
          const b = (pState.pipeline.branches || []).find(x => (x.id || '').toLowerCase() === (r.branchId || '').toLowerCase());
          const key = r.profileKey || r.execution?.profileKey || b?.profileKey || '';
          if (!key) continue;
          const gKey = `${b?.id || ''}::${key}`;
          if (!groups.has(gKey)) groups.set(gKey, { key, branch: b || null, records: [] });
          groups.get(gKey).records.push(r);
        }
        const merged = [];
        for (const g of groups.values()) {
          const res = await api('/api/pipelines/rerun-records', {
            method: 'POST',
            body: JSON.stringify({
              profileKey: g.key,
              profile: null,
              mode: state?.mode || 'mock',
              contextTemplate: g.branch?.contextTemplate || pState.pipeline.preprocess?.contextTemplate || null,
              contextKind: g.branch?.contextKind || pState.pipeline.preprocess?.contextKind || 'text',
              concurrency: pipelineConcurrency(),
              records: g.records
            })
          });
          merged.push(...(res.records || []));
        }
        mergeUpdatedRecords(merged);
        showToast(t('pipe.toastRerunOk', { n: merged.length }));
        return true;
      }

      const profileKey = pState.pipeline.profileKey;
      const profileDraft = state?.doc && state.doc.profileKey === profileKey ? state.doc.profile : null;
      const res = await api('/api/pipelines/rerun-records', {
        method: 'POST',
        body: JSON.stringify({
          profileKey,
          profile: profileDraft,
          mode: state?.mode || 'mock',
          contextTemplate: pState.pipeline.preprocess?.contextTemplate || null,
          contextKind: pState.pipeline.preprocess?.contextKind || 'text',
          concurrency: pipelineConcurrency(),
          records: selected
        })
      });
      mergeUpdatedRecords(res.records || []);
      showToast(t('pipe.toastRerunOk', { n: (res.records || []).length }));
      return true;
    } catch (e) {
      showToast(e.message, true);
    }
  }

  function mergeUpdatedRecords(updatedList) {
    if (!pState.runResult) return;
    const map = new Map(updatedList.map(r => [r.recordId, r]));
    const counts = {};
    let errors = 0;
    let processed = 0;
    let unmatched = 0;
    pState.runResult.records = pState.runResult.records.map(r => {
      const upd = map.get(r.recordId);
      if (!upd) return r;
      return {
        ...upd,
        branchId: upd.branchId ?? r.branchId,
        branchLabel: upd.branchLabel ?? r.branchLabel,
        branchColor: upd.branchColor ?? r.branchColor,
        profileKey: upd.profileKey ?? r.profileKey,
        skippedAi: upd.skippedAi ?? r.skippedAi
      };
    });
    const bMap = new Map();
    for (const s of pState.runResult.branchSummaries || []) {
      s.recordCount = 0;
      s.processedCount = 0;
      s.errorCount = 0;
      s.routeCounts = {};
      bMap.set((s.branchId || '').toLowerCase(), s);
    }
    for (const r of pState.runResult.records) {
      const bs = r.branchId ? bMap.get(r.branchId.toLowerCase()) : null;
      if (bs) bs.recordCount++;
      if (r.status === 'error') {
        errors++;
        if (bs) bs.errorCount++;
      } else if (r.status === 'unmatched') {
        unmatched++;
      } else if (r.skippedAi && r.status === 'ok') {
        processed++;
        if (bs) bs.processedCount++;
      } else if (r.execution) {
        processed++;
        counts[r.execution.route] = (counts[r.execution.route] || 0) + 1;
        if (bs) {
          bs.processedCount++;
          bs.routeCounts[r.execution.route] = (bs.routeCounts[r.execution.route] || 0) + 1;
        }
      }
    }
    pState.runResult.routeCounts = counts;
    pState.runResult.errorCount = errors;
    pState.runResult.processedCount = processed;
    if (pState.runResult.hasBranches) pState.runResult.unmatchedCount = unmatched;
    renderPipelineResultsTable();
    renderPipelineFlowDiagram();
  }

  function openChainProfileModal() {
    if (blockForeignRun()) return;
    refreshProfileSelects();
    openModalById('chainProfileModal');
  }

  async function submitChainProfileModal() {
    const selected = getSelectedPipelineRecords();
    if (!selected.length) return;
    const targetProfileKey = document.getElementById('chainModalProfileSelect')?.value;
    const contextTemplate = document.getElementById('chainModalTemplate')?.value || null;
    closeModal('chainProfileModal');
    try {
      const res = await api('/api/pipelines/post-action', {
        method: 'POST',
        body: JSON.stringify({
          action: {
            id: `manual-chain-${Date.now()}`,
            trigger: 'complete',
            actionType: 'profile',
            targetProfileKey,
            contextTemplate,
            requireConfirmation: false
          },
          records: selected,
          mode: state?.mode || 'mock',
          concurrency: pipelineConcurrency(),
          pipelineKey: pState.currentKey || pState.pipeline.id,
          env: pState.pipeline?.env || null,
          runId: pState.currentRunId || null
        })
      });
      const updatedMap = new Map((res.records || []).map(r => [r.recordId, r]));
      pState.runResult.records = pState.runResult.records.map(r => updatedMap.get(r.recordId) || r);
      pState.runResult.postActionResults = [...(pState.runResult.postActionResults || []), res.actionResult];
      renderPipelineResultsTable();
      renderPostResults();
      showToast(t('pipe.toastPostOk', { id: targetProfileKey, status: res.actionResult.status }));
    } catch (e) {
      showToast(e.message, true);
    }
  }

  function openAdhocScriptModal() {
    if (blockForeignRun()) return;
    openModalById('adhocScriptModal');
    enhanceScriptEditor(document.getElementById('adhocScriptCode'));
  }

  function submitAdhocScriptModal() {
    const selected = getSelectedPipelineRecords();
    if (!selected.length) return;
    const engine = document.getElementById('adhocScriptEngine')?.value || 'powershell';
    const executionMode = document.getElementById('adhocScriptMode')?.value || 'batch';
    const script = document.getElementById('adhocScriptCode')?.value || '';
    closeModal('adhocScriptModal');

    openScriptConfirmModal({
      id: `adhoc-${Date.now()}`,
      trigger: 'complete',
      actionType: 'script',
      executionMode,
      scriptEngine: engine,
      script,
      requireConfirmation: false,
      description: 'Ad-hoc script on selected records'
    }, selected);
  }

  function useSelectedAsNextInput() {
    const selected = getSelectedPipelineRecords();
    if (!selected.length) return;
    const records = selected.map((r, i) => ({
      recordId: r.recordId,
      index: i + 1,
      source: r.source,
      fields: {
        ...(r.fields || {}),
        _prevRoute: r.execution?.route || '',
        _prevRouteLabel: r.execution?.routeLabel || '',
        _prevProbability: r.execution?.primaryProbability ?? null
      },
      contextKind: r.contextKind,
      contextText: r.contextText,
      contextPreview: r.contextPreview,
      truncated: r.truncated
    }));
    pState.previewFingerprint = previewFingerprint();
    pState.previewResult = {
      success: true,
      recordCount: records.length,
      columns: Object.keys(records[0]?.fields || {}),
      records,
      logs: [],
      durationMs: 0
    };
    renderDetectedFieldChips();
    renderPreviewTable();
    switchPipelineSubTab('preview');
    showToast(t('pipe.toastUseAsInput', { n: records.length }));
  }

  /* Post-actions Editor (Recursive Route-Grouped Branching Lanes) & Results */
  const MAX_NESTED_DEPTH = 3;

  function ensureActionId(act, path) {
    if (!act.id) act.id = `action-${String(path).replace(/\./g, '-')}`;
    return act.id;
  }

  function addPipelinePostActionForRoute(trigger = 'route', routeId = '', parentPath = '', actionType = 'script') {
    let targetList;
    let profileKey;
    let isAiSkipParent = false;
    if (isBranchNodePath(parentPath)) {
      const branch = getBranchByPath(parentPath);
      if (!branch) return;
      branch.postActions = branch.postActions || [];
      targetList = branch.postActions;
      profileKey = branch.profileKey || '';
      isAiSkipParent = !profileKey;
      pState.canvasClosed.delete(`branch:${branch.id || parentPath}`);
      pState.canvasOpen.add(`branch:${branch.id || parentPath}`);
    } else if (parentPath) {
      const parentAct = getActionByPath(parentPath);
      if (!parentAct) return;
      parentAct.postActions = parentAct.postActions || [];
      targetList = parentAct.postActions;
      profileKey = parentAct.targetProfileKey || '';
      pState.expandedPostActions.add(ensureActionId(parentAct, parentPath));
    } else {
      pState.pipeline.postActions = pState.pipeline.postActions || [];
      targetList = pState.pipeline.postActions;
      profileKey = pState.pipeline.profileKey;
      if (isBranchedPipeline()) trigger = 'complete';
    }
    if (isAiSkipParent) {
      trigger = 'complete';
      routeId = '';
    }
    const routes = getProfileByKey(profileKey)?.routes || [];
    const resolvedRouteId = trigger === 'route' ? (routeId || routes[0]?.id || '') : '';
    const newId = `action-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 5)}`;
    targetList.push({
      id: newId,
      trigger,
      routeId: resolvedRouteId,
      actionType: ['profile', 'llm', 'agent', 'connector'].includes(actionType) ? actionType : 'script',
      executionMode: 'batch',
      enabled: true,
      requireConfirmation: true,
      targetProfileKey: '',
      contextTemplate: '',
      scriptEngine: 'powershell',
      script: actionType !== 'script' ? '' : (isAiSkipParent
        ? `$Records |\n  Select-Object _source, _branchLabel, _status |\n  Export-Csv -Path "${sampleOutPath('branch-output.csv')}" -NoTypeInformation -Encoding UTF8\nWrite-Output "Exported $($Records.Count) records"`
        : `$Records |\n  Select-Object _source, _routeLabel, _primaryProbability |\n  Export-Csv -Path "${sampleOutPath('decision-output.csv')}" -NoTypeInformation -Encoding UTF8\nWrite-Output "Exported $($Records.Count) records"`),
      timeoutSec: 60,
      description: '',
      postActions: []
    });
    ensureAiActionDefaults(targetList[targetList.length - 1]);
    pState.openSteps.add('post');
    applyOpenStepsToDom();
    pState.expandedPostActions.add(newId);
    if (parentPath && !isBranchNodePath(parentPath)) {
      const parentAct = getActionByPath(parentPath);
      if (parentAct) { pState.canvasClosed.delete(parentAct.id); pState.canvasOpen.add(parentAct.id); }
    }
    const newPath = parentPath ? `${parentPath}.${targetList.length - 1}` : String(targetList.length - 1);
    pState.sel = { kind: 'action', path: newPath };
    applyPipelineSelection();
    if (actionType === 'profile') ensurePipelineProfilesLoaded();
    updateStepperBadges();
    updatePipelineDirtyUi();
  }

  const ADD_ACTION_TYPES = [
    ['script', '⚙', 'pipe.actScript', 'pipe.addScriptDesc'],
    ['connector', '⇄', 'pipe.actConnector', 'pipe.addConnectorDesc'],
    ['llm', '✦', 'pipe.actLlm', 'pipe.addLlmDesc'],
    ['agent', '⚑', 'pipe.actAgent', 'pipe.addAgentDesc'],
    ['profile', '↗', 'pipe.actProfile', 'pipe.addProfileDesc']
  ];

  /** Asks which kind of action to add, next to the "+" that was pressed. */
  function openAddActionMenu(ev, trigger, routeId = '', parentPath = '') {
    ev.stopPropagation();
    const btn = ev.currentTarget;
    const reopened = pState.addMenu?.btn === btn;
    pState.addMenu?.close();
    if (reopened) return;

    const menu = document.createElement('div');
    menu.className = 'split-pop pipe-add-menu';
    menu.setAttribute('role', 'menu');
    menu.setAttribute('aria-label', t('pipe.addMenuTitle'));
    menu.innerHTML = `<div class="split-pop-head">${esc(t('pipe.addMenuTitle'))}</div>`
      + ADD_ACTION_TYPES.map(([type, icon, title, desc]) => `
        <button class="split-item" type="button" role="menuitem" data-type="${type}">
          <span class="pipe-add-icon" aria-hidden="true">${icon}</span>
          <span class="split-item-text">
            <span class="split-item-title">${esc(t(title))}</span>
            <span class="split-item-desc">${esc(t(desc))}</span>
          </span>
        </button>`).join('');
    document.body.appendChild(menu);

    const r = btn.getBoundingClientRect();
    const fitsBelow = r.bottom + 6 + menu.offsetHeight <= window.innerHeight - 8;
    const top = fitsBelow ? r.bottom + 6 : r.top - 6 - menu.offsetHeight;
    menu.style.top = `${Math.max(8, Math.min(top, window.innerHeight - menu.offsetHeight - 8))}px`;
    menu.style.left = `${Math.max(8, Math.min(r.left, window.innerWidth - menu.offsetWidth - 8))}px`;

    const items = [...menu.querySelectorAll('.split-item')];
    const close = () => {
      menu.remove();
      document.removeEventListener('pointerdown', onOutside, true);
      document.removeEventListener('scroll', onScroll, true);
      window.removeEventListener('resize', close);
      pState.addMenu = null;
    };
    const onOutside = e => { if (!menu.contains(e.target) && !btn.contains(e.target)) close(); };
    // The event of a scroll that ended before the click arrives late; only a button that moved away leaves the menu behind.
    const onScroll = e => {
      if (menu.contains(e.target)) return;
      const now = btn.getBoundingClientRect();
      if (Math.abs(now.top - r.top) > 1 || Math.abs(now.left - r.left) > 1) close();
    };
    document.addEventListener('pointerdown', onOutside, true);
    document.addEventListener('scroll', onScroll, true);
    window.addEventListener('resize', close);
    menu.addEventListener('click', e => {
      const type = e.target.closest('[data-type]')?.dataset.type;
      if (!type) return;
      close();
      addPipelinePostActionForRoute(trigger, routeId, parentPath, type);
    });
    menu.addEventListener('keydown', e => {
      const at = items.indexOf(document.activeElement);
      const to = { ArrowDown: (at + 1) % items.length, ArrowUp: (at - 1 + items.length) % items.length, Home: 0, End: items.length - 1 }[e.key];
      if (to !== undefined) {
        e.preventDefault();
        items[to].focus();
      } else if (e.key === 'Escape') {
        // Only the menu: full screen and focus mode also close on Escape.
        e.preventDefault();
        e.stopPropagation();
        close();
        btn.focus();
      } else if (e.key === 'Tab') close();
    });
    pState.addMenu = { btn, close };
    items[0].focus({ preventScroll: true });
  }

  function addPipelinePostAction() {
    const routes = getProfileByKey(pState.pipeline.profileKey)?.routes || [];
    addPipelinePostActionForRoute('route', routes[0]?.id || '');
  }

  function removePipelinePostAction(path) {
    const { list, idx } = getActionListAndIndex(path);
    if (!list || idx < 0 || idx >= list.length) return;
    const removed = list[idx];
    if (removed?.id) pState.expandedPostActions.delete(removed.id);
    list.splice(idx, 1);
    const parent = parentPathOf(path);
    // Anything at or after the removed index in the same list (and their subtrees) has shifted paths.
    const removedSegs = String(path).split('.');
    const level = removedSegs.length - 1;
    const removedIdx = Number(removedSegs[level]);
    const under = q => {
      const segs = String(q).split('.');
      if (segs.length <= level) return false;
      if (segs.slice(0, level).join('.') !== removedSegs.slice(0, level).join('.')) return false;
      return Number(segs[level]) >= removedIdx;
    };
    if (pState.canvasRoot && under(pState.canvasRoot)) pState.canvasRoot = parent && getActionByPath(parent) ? parent : '';
    if (pState.sel?.kind === 'action' && under(pState.sel.path)) {
      if (isBranchNodePath(parent) && branchSkipsAi(getBranchByPath(parent))) {
        pState.sel = { kind: 'branch', path: parent };
      } else {
        pState.sel = removed?.trigger === 'complete'
          ? { kind: 'complete', parentPath: parent }
          : { kind: 'route', parentPath: parent, routeId: removed?.routeId || '' };
      }
    }
    pState.trail = null;
    applyPipelineSelection();
    updateStepperBadges();
    updatePipelineDirtyUi();
  }

  function togglePostActionCard(actionId) {
    if (pState.expandedPostActions.has(actionId)) {
      pState.expandedPostActions.delete(actionId);
    } else {
      pState.expandedPostActions.add(actionId);
    }
    renderPostActionsEditor();
  }

  function renderPostActionCardHtml(act, actionPath, routes, profiles, isUnmatched, depth, ancestorProfileKeys, opts = {}) {
    const aid = ensureActionId(act, actionPath);
    const insp = !!opts.inspector;
    const expanded = insp || pState.expandedPostActions.has(aid) || isUnmatched;
    if (isUnmatched) pState.expandedPostActions.add(aid);
    const enabled = act.enabled !== false;
    const isRoute = (act.trigger || 'route') === 'route';
    const actType = act.actionType || 'none';
    const hasRunResults = !!(flowRun()?.records?.length);
    const safePath = esc(actionPath);
    const cardParentPath = parentPathOf(actionPath);
    const cardParentBranch = isBranchNodePath(cardParentPath) ? getBranchByPath(cardParentPath) : null;
    const forceCompleteOnly = branchSkipsAi(cardParentBranch) || (!cardParentPath && isBranchedPipeline());
    const triggerHtml = forceCompleteOnly
      ? `<div class="field"><span>${esc(t('pipe.triggerLabel'))}</span><div class="pipe-static-val muted small">${esc(cardParentBranch ? t('pipe.branchSkipLane') : t('pipe.branchGlobalComplete'))}</div></div>`
      : `<label class="field">
                <span>${esc(t('pipe.triggerLabel'))}</span>
                <select class="input input-sm" data-act-field="trigger" onchange="updatePostActionField('${jsAttr(safePath)}', 'trigger', this.value)">
                  <option value="route" ${isRoute ? 'selected' : ''}>${esc(t('pipe.triggerRoute'))}</option>
                  <option value="complete" ${!isRoute ? 'selected' : ''}>${esc(t('pipe.triggerComplete'))}</option>
                </select>
              </label>`;

    let typeLabel = t('pipe.thenNone');
    let typeIcon = '•';
    let chainedPreviewHtml = '';
    let nestedBadgeHtml = '';
    let targetName = '';
    let chainedProf = null;
    if (actType === 'profile') {
      typeIcon = '↗';
      const targetProfMeta = profiles.find(p => p.key === act.targetProfileKey);
      chainedProf = act.targetProfileKey ? getProfileByKey(act.targetProfileKey) : null;
      targetName = targetProfMeta?.name || chainedProf?.name || (act.targetProfileKey || t('pipe.unselected'));
      typeLabel = `${t('pipe.thenProfile')}: ${targetName}`;
      const childActions = (act.postActions || []).filter(c => c.enabled !== false && c.actionType !== 'none');
      if (childActions.length) {
        nestedBadgeHtml = `<span class="pipe-nested-badge">${esc(t('pipe.nestedCountBadge', { n: childActions.length }))}</span>`;
      }
      if (chainedProf?.routes?.length) {
        const activeChildRoutes = new Set(
          childActions.filter(c => (c.trigger || 'route') === 'route').map(c => (c.routeId || '').toLowerCase())
        );
        chainedPreviewHtml = `<span class="pipe-chained-preview"><span class="muted small">${esc(t('pipe.chainedRoutesPreview'))}</span> ${chainedProf.routes.map(cr => `<span class="pipe-mini-route is-${esc(cr.color || 'info')} ${activeChildRoutes.has(cr.id.toLowerCase()) ? 'has-action' : ''}">${esc(cr.label || cr.id)}</span>`).join('')}</span>`;
      }
    } else if (actType === 'script') {
      typeIcon = '⚙';
      const engName = act.scriptEngine === 'python' ? 'Python' : act.scriptEngine === 'pwsh' ? 'pwsh' : 'PowerShell';
      const modeName = act.executionMode === 'per-item' ? t('pipe.modePerItem') : t('pipe.modeBatch');
      typeLabel = `${t('pipe.thenScript', { engine: engName })} · ${modeName}`;
    } else if (actType === 'llm') {
      typeIcon = '✦';
      const modeName = act.executionMode === 'per-item' ? t('pipe.llmModePerItem') : t('pipe.llmModeBatch');
      typeLabel = `${t('pipe.thenLlm', { engine: aiEngineName(act.llm?.engine) })} · ${modeName}`;
    } else if (actType === 'agent') {
      typeIcon = '⚑';
      typeLabel = t('pipe.thenAgent', { engine: aiEngineName(act.agent?.engine) });
    } else if (actType === 'connector') {
      typeIcon = '⇄';
      typeLabel = t('pipe.thenConnector', { name: connectorName(act.connector) });
    }

    const routeExists = !isRoute || !routes.length || routes.some(r => r.id.toLowerCase() === (act.routeId || '').toLowerCase());
    const routeOptions = [
      ...routes.map(r => `<option value="${esc(r.id)}">${esc(r.label || r.id)} (${esc(r.id)})</option>`),
      ...(!routeExists && act.routeId ? [`<option value="${esc(act.routeId)}">${esc(act.routeId)} (${esc(t('pipe.routeNotFoundShort'))})</option>`] : [])
    ].join('');
    const profileOptions = profiles.map(p => `<option value="${esc(p.key)}">${esc(p.name)} (${esc(p.key)})</option>`).join('');

    let nestedHtml = '';
    if (insp && actType === 'profile') {
      if (!act.targetProfileKey) {
        nestedHtml = `<div class="muted small pipe-nested-note">${esc(t('pipe.nestedPickProfileFirst'))}</div>`;
      } else {
        const childRoutes = chainedProf?.routes || [];
        const childActs = act.postActions || [];
        const ja = (document.documentElement.lang || '').startsWith('ja');
        const routeRows = childRoutes.map(cr => {
          const n = childActs.filter(ca => (ca.trigger || 'route') === 'route' && (ca.routeId || '').toLowerCase() === cr.id.toLowerCase()).length;
          const statusTxt = n ? (ja ? `${n}件の処理` : `${n} action${n > 1 ? 's' : ''}`) : (ja ? '記録のみ' : 'Log only');
          const dotColor = LANE_COLOR[cr.color] || 'var(--fg-muted)';
          return `<div class="pipe-insp-route-row">
            <button type="button" class="pipe-insp-route-main" onclick="selectPipelineNode('route', '${jsAttr(safePath)}', '${jsAttr(esc(cr.id))}')">
              <span class="pc-chip-dot" style="background:${dotColor}"></span>
              <span class="pipe-insp-route-name">${esc(cr.label || cr.id)}</span>
              <span class="pipe-insp-route-stat ${n ? 'has-act' : ''}">${esc(statusTxt)}</span>
            </button>
            <button type="button" class="pipe-insp-route-add" title="${esc(t('pipe.cvAdd'))}" aria-haspopup="menu" onclick="openAddActionMenu(event, 'route', '${jsAttr(esc(cr.id))}', '${jsAttr(safePath)}')">+</button>
          </div>`;
        }).join('');
        nestedHtml = `<div class="pipe-insp-nested">
          <div class="pipe-insp-nested-head">
            <span class="pipe-insp-nested-title">${esc(ja ? `${targetName} の分岐` : `${targetName} routes`)}</span>
            <button class="btn btn-ghost btn-sm" type="button" onclick="enterPipelineCanvas('${jsAttr(safePath)}')">${esc(t('pipe.inspEnter'))}</button>
          </div>
          ${routeRows ? `<div class="pipe-insp-route-list">${routeRows}</div>` : ''}
        </div>`;
      }
    } else if (expanded && actType === 'profile') {
      if (!act.targetProfileKey) {
        nestedHtml = `<div class="muted small pipe-nested-note">${esc(t('pipe.nestedPickProfileFirst'))}</div>`;
      } else if (ancestorProfileKeys.has(act.targetProfileKey)) {
        nestedHtml = `<div class="pipe-post-warn">⚠ ${esc(t('pipe.nestedCycleWarn', { profile: targetName }))}</div>`;
      } else if (depth >= MAX_NESTED_DEPTH) {
        nestedHtml = `<div class="muted small pipe-nested-note">${esc(t('pipe.nestedDepthLimit', { max: MAX_NESTED_DEPTH }))}</div>`;
      } else {
        const nextAncestors = new Set(ancestorProfileKeys);
        nextAncestors.add(act.targetProfileKey);
        nestedHtml = `
          <div class="pipe-nested-block">
            <div class="pipe-nested-head">
              <span class="pipe-nested-title">↳ ${esc(t('pipe.nestedHeading', { profile: targetName }))}</span>
            </div>
            ${renderRouteLanesHtml(act.postActions || [], act.targetProfileKey, actionPath, depth + 1, nextAncestors)}
          </div>
        `;
      }
    }

    return `
      <div class="pipe-post-card ${insp ? 'is-inspector' : ''} ${expanded ? '' : 'is-collapsed'} ${enabled ? '' : 'is-disabled'} ${isUnmatched ? 'has-warning' : ''}" data-post-path="${safePath}">
        <div class="pipe-post-head">
          <label class="pipe-post-enable ${insp ? 'is-toggle' : ''}" title="${esc(enabled ? 'Enabled' : 'Disabled')}" onclick="event.stopPropagation()">
            <input type="checkbox" ${enabled ? 'checked' : ''} onchange="updatePostActionField('${jsAttr(safePath)}', 'enabled', this.checked)" />
            ${insp ? `<span class="pipe-enable-label">${esc((document.documentElement.lang || '').startsWith('ja') ? (enabled ? '有効' : '無効') : (enabled ? 'Enabled' : 'Disabled'))}</span>` : ''}
          </label>
          ${insp ? '<span style="flex:1"></span>' : `<button type="button" class="pipe-post-summary-btn" onclick="togglePostActionCard('${jsAttr(esc(aid))}')">
            <span class="pipe-post-branch" aria-hidden="true">↳</span>
            <span class="pipe-post-type-pill">${esc(typeIcon)} ${esc(typeLabel)}</span>
            ${nestedBadgeHtml}
            ${act.description ? `<span class="pipe-post-desc">${esc(act.description)}</span>` : ''}
            ${!enabled ? `<span class="pipe-opt-badge">${esc(t('pipe.disabledBadge'))}</span>` : ''}
            ${chainedPreviewHtml}
          </button>`}
          <div class="panel-head-actions">
            ${insp ? '' : `<button class="btn btn-default btn-sm" type="button" onclick="togglePostActionCard('${jsAttr(esc(aid))}')">${esc(t(expanded ? 'pipe.closeAction' : 'pipe.editAction'))}</button>`}
            <button class="btn btn-default btn-sm" type="button" ${hasRunResults ? '' : 'disabled'} title="${esc(hasRunResults ? t('pipe.postRunNow') : t('pipe.runNowNeedResults'))}" onclick="runConfiguredPostActionNow('${jsAttr(safePath)}')">${esc(t('pipe.postRunNow'))}</button>
            <button class="icon-btn" type="button" onclick="removePipelinePostAction('${jsAttr(safePath)}')" title="${esc(t('common.delete'))}" aria-label="${esc(t('common.delete'))}">✕</button>
          </div>
        </div>
        ${expanded ? `
          <div class="pipe-post-body">
            ${isUnmatched ? `<div class="pipe-post-warn">⚠ ${esc(t('pipe.routeMismatchWarn', { route: act.routeId || '(empty)' }))}</div>` : ''}
            <div class="pipe-post-form-grid">
              ${triggerHtml}
              ${(!forceCompleteOnly && isRoute) ? `
                <label class="field">
                  <span>${esc(t('pipe.routeLabel'))}</span>
                  ${routes.length
                    ? `<select class="input input-sm mono" data-act-field="routeId" onchange="updatePostActionField('${jsAttr(safePath)}', 'routeId', this.value)"><option value="">(select)</option>${routeOptions}</select>`
                    : `<input class="input input-sm mono" data-act-field="routeId" value="${esc(act.routeId || '')}" placeholder="routeId" oninput="updatePostActionField('${jsAttr(safePath)}', 'routeId', this.value, false)" onchange="updatePostActionField('${jsAttr(safePath)}', 'routeId', this.value)" />`}
                </label>
              ` : `<div class="field"><span>${esc(t('pipe.routeLabel'))}</span><div class="pipe-static-val muted small">${esc(t('pipe.triggerComplete'))}</div></div>`}
              <label class="field">
                <span>${esc(t('pipe.actionTypeLabel'))}</span>
                <select class="input input-sm" data-act-field="actionType" onchange="updatePostActionField('${jsAttr(safePath)}', 'actionType', this.value)">
                  <option value="none" ${actType === 'none' ? 'selected' : ''}>${esc(t('pipe.actNone'))}</option>
                  <option value="profile" ${actType === 'profile' ? 'selected' : ''}>${esc(t('pipe.actProfile'))}</option>
                  <option value="script" ${actType === 'script' ? 'selected' : ''}>${esc(t('pipe.actScript'))}</option>
                  <option value="llm" ${actType === 'llm' ? 'selected' : ''}>${esc(t('pipe.actLlm'))}</option>
                  <option value="agent" ${actType === 'agent' ? 'selected' : ''}>${esc(t('pipe.actAgent'))}</option>
                  <option value="connector" ${actType === 'connector' ? 'selected' : ''}>${esc(t('pipe.actConnector'))}</option>
                </select>
              </label>
            </div>
            <label class="field">
              <span>${esc(t('pipe.descLabel'))}</span>
              <input class="input input-sm" value="${esc(act.description || '')}" placeholder="${esc(t('pipe.postDescPh'))}" oninput="updatePostActionField('${jsAttr(safePath)}', 'description', this.value)" />
            </label>
            ${actType === 'profile' ? `
              <div class="${insp ? 'pipe-insp-stack' : 'form-grid-2'}">
                <label class="field">
                  <span>${esc(t('pipe.targetProfile'))}</span>
                  <select class="input input-sm mono" data-act-field="targetProfileKey" onchange="updatePostActionField('${jsAttr(safePath)}', 'targetProfileKey', this.value)">
                    <option value="">(select)</option>${profileOptions}
                  </select>
                </label>
                <label class="field">
                  <span class="pipe-field-label-row">
                    <span>${esc(t('pipe.chainTemplate'))}</span>
                    <button class="pipe-expand-btn pipe-expand-btn-xs" type="button" onclick="openCodeEditorModal('post-template', '${jsAttr(safePath)}')" title="${esc(t('pipe.expandEditor'))}" aria-label="${esc(t('pipe.expandEditor'))}">
                      <svg viewBox="0 0 20 20" width="11" height="11" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12.5 3.5h4v4M16.5 3.5l-5 5M7.5 16.5h-4v-4M3.5 16.5l5-5"></path></svg>
                    </button>
                    <button class="pipe-help-btn pipe-help-btn-xs" type="button" onclick="openScriptVarsHelp('template-chain', '${jsAttr(safePath)}')" title="${esc(t('pipe.varsHelpBtnTitle'))}" aria-label="${esc(t('pipe.varsHelpBtnTitle'))}">?</button>
                  </span>
                  <input class="input input-sm mono" value="${esc(act.contextTemplate || '')}" placeholder="{{name}} / {{_prevRoute}}" data-tpl-field="1" data-post-tpl-path="${safePath}" oninput="updatePostActionField('${jsAttr(safePath)}', 'contextTemplate', this.value)" />
                </label>
              </div>
              ${nestedHtml}
            ` : ''}
            ${actType === 'script' ? `
              <div class="pipe-post-detail">
                <div class="pipe-inline-toolbar">
                  <select class="input-sm mono" data-act-field="scriptEngine" aria-label="${esc(t('pipe.engineLabel'))}" onchange="updatePostActionField('${jsAttr(safePath)}', 'scriptEngine', this.value)">
                    <option value="powershell" ${act.scriptEngine !== 'python' && act.scriptEngine !== 'pwsh' ? 'selected' : ''}>PowerShell</option>
                    <option value="pwsh" ${act.scriptEngine === 'pwsh' ? 'selected' : ''}>PowerShell 7 (pwsh)</option>
                    <option value="python" ${act.scriptEngine === 'python' ? 'selected' : ''}>Python</option>
                  </select>
                  <select class="input-sm" data-act-field="executionMode" aria-label="${esc(t('pipe.execMode'))}" onchange="updatePostActionField('${jsAttr(safePath)}', 'executionMode', this.value)">
                    <option value="batch" ${act.executionMode !== 'per-item' ? 'selected' : ''}>${esc(t('pipe.modeBatch'))}</option>
                    <option value="per-item" ${act.executionMode === 'per-item' ? 'selected' : ''}>${esc(t('pipe.modePerItem'))}</option>
                  </select>
                  <label class="checkbox-inline">
                    <input type="checkbox" ${act.requireConfirmation !== false ? 'checked' : ''} onchange="updatePostActionField('${jsAttr(safePath)}', 'requireConfirmation', this.checked)" />
                    <span>${esc(t('pipe.confirmBeforeRun'))}</span>
                  </label>
                  <label class="pipe-ai-inline"><input type="number" min="5" max="3600" class="input input-sm" value="${esc(String(act.timeoutSec ?? 60))}" oninput="updatePostActionTimeout('${jsAttr(safePath)}', this.value)" /> <span class="muted small">${esc(t('pipe.aiTimeoutUnit'))}</span></label>
                  <span class="pipe-toolbar-end">
                    <button class="pipe-icon-btn" type="button" onclick="pickScriptFile('post', '${jsAttr(safePath)}')" title="${esc(t('pipe.loadScriptFile'))}" aria-label="${esc(t('pipe.loadScriptFile'))}">
                      <svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M2.5 6V4.5a1 1 0 0 1 1-1h4l2 2h7a1 1 0 0 1 1 1V15.5a1 1 0 0 1-1 1h-13a1 1 0 0 1-1-1z"></path><path d="M10 14V9M7.8 11.2 10 9l2.2 2.2"></path></svg>
                    </button>
                    <button class="pipe-expand-btn" type="button" onclick="openCodeEditorModal('post-script', '${jsAttr(safePath)}')" title="${esc(t('pipe.expandEditor'))}" aria-label="${esc(t('pipe.expandEditor'))}">
                      <svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12.5 3.5h4v4M16.5 3.5l-5 5M7.5 16.5h-4v-4M3.5 16.5l5-5"></path></svg>
                    </button>
                    <button class="pipe-help-btn" type="button" onclick="openScriptVarsHelp('post-script', '${jsAttr(safePath)}')" title="${esc(t('pipe.varsHelpBtnTitle'))}" aria-label="${esc(t('pipe.varsHelpBtnTitle'))}">?</button>
                  </span>
                </div>
                ${buildPostScriptVarBarHtml(act, safePath, depth)}
                <textarea class="code-textarea pipe-script-textarea" rows="5" spellcheck="false" data-script-assist="post" data-post-script-path="${safePath}" data-script-engine="${esc(act.scriptEngine || 'powershell')}" data-script-mode="${esc(act.executionMode || 'batch')}" data-script-depth="${depth}" oninput="updatePostActionField('${jsAttr(safePath)}', 'script', this.value)">${esc(act.script || '')}</textarea>
              </div>
            ` : ''}
            ${actType === 'llm' ? renderLlmFieldsHtml(act, safePath, insp) : ''}
            ${actType === 'agent' ? renderAgentFieldsHtml(act, safePath, insp) : ''}
            ${actType === 'connector' ? renderConnectorFieldsHtml(act, actionPath) : ''}
            ${memoFieldHtml('note', act.note, `oninput="updatePostActionNote('${jsAttr(safePath)}', this.value)"`)}
          </div>
        ` : ''}
      </div>
    `;
  }

  function renderRouteLanesHtml(actionsList, targetProfileKey, pathPrefix, depth, ancestorProfileKeys) {
    const actions = actionsList || [];
    const profiles = getAllProfileItems();
    const targetProf = getProfileByKey(targetProfileKey);
    const routes = targetProf?.routes || [];

    const indexed = actions.map((act, idx) => ({
      act,
      idx,
      path: pathPrefix ? `${pathPrefix}.${idx}` : String(idx)
    }));
    const routeIdsLower = new Set(routes.map(r => r.id.toLowerCase()));
    const unmatched = routes.length
      ? indexed.filter(({ act }) => (act.trigger || 'route') === 'route' && !routeIdsLower.has((act.routeId || '').toLowerCase()))
      : [];
    const unmatchedSet = new Set(unmatched.map(x => x.idx));
    const safeParentPath = esc(pathPrefix);

    let html = `<div class="pipe-route-lanes ${depth > 0 ? 'is-nested' : ''}">`;

    if (unmatched.length) {
      html += `
        <div class="pipe-route-lane is-mismatch" data-route-lane="__unmatched__">
          <div class="pipe-route-lane-head">
            <div class="pipe-route-lane-title">
              <span class="badge badge-warn">${esc(t('pipe.laneUnmatchedTitle'))}</span>
              <span class="muted small">${unmatched.length}</span>
            </div>
          </div>
          <div class="pipe-route-lane-body">
            ${unmatched.map(({ act, path }) => renderPostActionCardHtml(act, path, routes, profiles, true, depth, ancestorProfileKeys)).join('')}
          </div>
        </div>
      `;
    }

    if (routes.length) {
      for (const r of routes) {
        const laneActions = indexed.filter(({ act, idx }) =>
          !unmatchedSet.has(idx)
          && (act.trigger || 'route') === 'route'
          && (act.routeId || '').toLowerCase() === r.id.toLowerCase());
        const colorCls = `is-${r.color || 'info'}`;
        html += `
          <div class="pipe-route-lane ${colorCls}" data-route-lane="${esc(r.id)}">
            <div class="pipe-route-lane-head">
              <div class="pipe-route-lane-title">
                <span class="badge badge-${esc(r.color || 'info')}">${esc(r.label || r.id)}</span>
                <code class="pipe-route-id-code">${esc(r.id)}</code>
                ${r.description ? `<span class="muted small pipe-route-desc">${esc(r.description)}</span>` : ''}
              </div>
              <button class="btn btn-default btn-sm" type="button" aria-haspopup="menu" onclick="openAddActionMenu(event, 'route', '${jsAttr(esc(r.id))}', '${jsAttr(safeParentPath)}')">${esc(t('pipe.addForRoute'))}</button>
            </div>
            <div class="pipe-route-lane-body">
              ${laneActions.length
                ? laneActions.map(({ act, path }) => renderPostActionCardHtml(act, path, routes, profiles, false, depth, ancestorProfileKeys)).join('')
                : `<div class="pipe-lane-end">↳ ${esc(t('pipe.laneEndOnly'))}</div>`}
            </div>
          </div>
        `;
      }
    } else {
      const routeActions = indexed.filter(({ act }) => (act.trigger || 'route') === 'route');
      html += `
        <div class="pipe-route-lane is-info">
          <div class="pipe-route-lane-head">
            <div class="pipe-route-lane-title">
              <span class="badge badge-info">${esc(t('pipe.triggerRoute'))}</span>
            </div>
            <button class="btn btn-default btn-sm" type="button" aria-haspopup="menu" onclick="openAddActionMenu(event, 'route', '', '${jsAttr(safeParentPath)}')">${esc(t('pipe.addForRoute'))}</button>
          </div>
          <div class="pipe-route-lane-body">
            ${routeActions.length
              ? routeActions.map(({ act, path }) => renderPostActionCardHtml(act, path, routes, profiles, false, depth, ancestorProfileKeys)).join('')
              : `<div class="pipe-lane-end">↳ ${esc(t('pipe.laneEndOnly'))}</div>`}
          </div>
        </div>
      `;
    }

    const completeActions = indexed.filter(({ act }) => act.trigger === 'complete');
    html += `
      <div class="pipe-route-lane is-complete" data-route-lane="__complete__">
        <div class="pipe-route-lane-head">
          <div class="pipe-route-lane-title">
            <span class="badge">${esc(t('pipe.laneCompleteTitle'))}</span>
          </div>
          <button class="btn btn-default btn-sm" type="button" aria-haspopup="menu" onclick="openAddActionMenu(event, 'complete', '', '${jsAttr(safeParentPath)}')">${esc(t('pipe.addForRoute'))}</button>
        </div>
        <div class="pipe-route-lane-body">
          ${completeActions.length
            ? completeActions.map(({ act, path }) => renderPostActionCardHtml(act, path, routes, profiles, false, depth, ancestorProfileKeys)).join('')
            : `<div class="pipe-lane-end">↳ ${esc(t('pipe.laneCompleteEmpty'))}</div>`}
        </div>
      </div>
    </div>`;

    return html;
  }

  function syncPostActionSelects(listEl, actions, pathPrefix = '') {
    (actions || []).forEach((act, idx) => {
      const actionPath = pathPrefix ? `${pathPrefix}.${idx}` : String(idx);
      const card = listEl.querySelector(`[data-post-path="${CSS.escape(actionPath)}"]`);
      if (card) {
        const routeSel = card.querySelector(':scope > .pipe-post-body select[data-act-field="routeId"]');
        if (routeSel && act.routeId) routeSel.value = act.routeId;
        const profSel = card.querySelector(':scope > .pipe-post-body select[data-act-field="targetProfileKey"]');
        if (profSel && act.targetProfileKey) profSel.value = act.targetProfileKey;
      }
      if (act.postActions?.length) {
        syncPostActionSelects(listEl, act.postActions, actionPath);
      }
    });
  }

  function renderPostActionsEditor() {
    const list = document.getElementById('pipePostActionsList');
    const inspBox = document.getElementById('pipeInspPost');
    if (!list) return;
    const actions = pState.pipeline.postActions || [];
    if (pState.view === 'canvas' && inspBox) {
      list.innerHTML = '';
      validateSelection();
      inspBox.innerHTML = renderInspectorPostHtml();
      syncPostActionSelects(inspBox, actions, '');
      if (isBranchedPipeline()) {
        (pState.pipeline.branches || []).forEach((b, bi) => {
          syncPostActionSelects(inspBox, b.postActions || [], `b${bi}`);
        });
      }
      enhanceAllScriptEditors();
      return;
    }
    if (inspBox) inspBox.innerHTML = '';
    if (isBranchedPipeline()) {
      const parts = (pState.pipeline.branches || []).map((b, bi) => {
        const bp = `b${bi}`;
        const anc = new Set();
        if (b.profileKey) anc.add(b.profileKey);
        const head = `<div class="pipe-insp-sub" style="margin:10px 0 4px;">
          <span class="badge badge-${esc(b.color || 'info')}">${esc(b.label || b.id)}</span>
          <span class="muted small">${esc(branchDestText(b))}</span>
        </div>`;
        if (branchSkipsAi(b)) {
          const bActs = (b.postActions || []).map((act, idx) => ({ act, path: `${bp}.${idx}` }));
          const bColor = b.color || 'info';
          return head + `
            <div class="pipe-route-lanes">
              <div class="pipe-route-lane is-${esc(bColor)}">
                <div class="pipe-route-lane-head">
                  <div class="pipe-route-lane-title"><span class="badge badge-${esc(bColor)}">${esc(t('pipe.branchSkipLane'))}</span></div>
                  <button class="btn btn-default btn-sm" type="button" aria-haspopup="menu" onclick="openAddActionMenu(event, 'complete', '', '${bp}')">${esc(t('pipe.addForRoute'))}</button>
                </div>
                <div class="pipe-route-lane-body">
                  ${bActs.length
                    ? bActs.map(({ act, path }) => renderPostActionCardHtml(act, path, [], getAllProfileItems(), false, 0, anc)).join('')
                    : `<div class="pipe-lane-end">↳ ${esc(t('pipe.laneEndOnly'))}</div>`}
                </div>
              </div>
            </div>`;
        }
        return head + renderRouteLanesHtml(b.postActions || [], b.profileKey || '', bp, 0, anc);
      });
      const globalIndexed = actions.map((act, idx) => ({ act, path: String(idx) })).filter(({ act }) => act.trigger === 'complete');
      parts.push(`
        <div class="pipe-insp-sub" style="margin:14px 0 4px;"><span class="badge badge-purple">${esc(t('pipe.branchGlobalComplete'))}</span></div>
        <div class="pipe-route-lanes">
          <div class="pipe-route-lane is-complete">
            <div class="pipe-route-lane-head">
              <div class="pipe-route-lane-title"><span class="badge badge-purple">${esc(t('pipe.branchGlobalComplete'))}</span></div>
              <button class="btn btn-default btn-sm" type="button" aria-haspopup="menu" onclick="openAddActionMenu(event, 'complete', '', '')">${esc(t('pipe.addForRoute'))}</button>
            </div>
            <div class="pipe-route-lane-body">
              ${globalIndexed.length
                ? globalIndexed.map(({ act, path }) => renderPostActionCardHtml(act, path, [], getAllProfileItems(), false, 0, new Set())).join('')
                : `<div class="pipe-lane-end">↳ ${esc(t('pipe.laneCompleteEmpty'))}</div>`}
            </div>
          </div>
        </div>`);
      list.innerHTML = parts.join('');
      syncPostActionSelects(list, actions, '');
      (pState.pipeline.branches || []).forEach((b, bi) => {
        syncPostActionSelects(list, b.postActions || [], `b${bi}`);
      });
      enhanceAllScriptEditors();
      return;
    }
    const ancestors = new Set();
    if (pState.pipeline.profileKey) ancestors.add(pState.pipeline.profileKey);

    list.innerHTML = renderRouteLanesHtml(actions, pState.pipeline.profileKey, '', 0, ancestors);
    syncPostActionSelects(list, actions, '');
    enhanceAllScriptEditors();
  }

  const AI_ENGINES = [['claude', 'Claude Code'], ['copilot', 'GitHub Copilot']];

  function aiEngineName(engine) {
    return (AI_ENGINES.find(e => e[0] === (engine || 'claude')) || [null, engine])[1];
  }

  function aiEngineSelectHtml(group, current, p) {
    return `<select class="input-sm" aria-label="${esc(t('pipe.aiEngine'))}" onchange="updatePostActionAiField('${p}', '${group}', 'engine', this.value, true)">
      ${AI_ENGINES.map(([v, label]) => `<option value="${v}" ${(current || 'claude') === v ? 'selected' : ''}>${esc(label)}</option>`).join('')}
    </select>`;
  }

  /* ---------- connectors ---------- */

  let connectorRequest = 0;

  /** The connector list is cached; opening a pipeline asks the server again. */
  function fetchConnectors(force = false) {
    if (!force && (pState.connectors || pState.connectorsLoading)) return;
    const request = ++connectorRequest;
    pState.connectorsLoading = true;
    api('/api/connectors')
      .then(res => ({ connectors: res?.connectors || [], errors: res?.errors || [] }))
      .catch(e => ({ connectors: [], errors: [e.message], failed: true }))
      .then(result => {
        if (request !== connectorRequest) return;
        pState.connectorsLoading = false;
        pState.connectors = result;
        refreshConnectorViews();
        window.renderUse?.();
      });
  }

  function refreshConnectorViews() {
    renderConnectorInputPanel();
    renderPostActionsEditor();
    renderInspectorHead();
    renderPipelineCanvas();
    updateStepperBadges();
  }

  /** Re-reads the secret variable names once the environment variable dialog closes. */
  function installConnectorSecretRefresh() {
    const modal = document.getElementById('pipelineEnvModal');
    if (!modal) return;
    new MutationObserver(() => {
      if (!modal.classList.contains('hidden')) return;
      renderConnectorInputPanel();
      renderPostActionsEditor();
      updateStepperBadges();
    }).observe(modal, { attributes: true, attributeFilter: ['class'] });
  }

  function findConnector(id) {
    const key = String(id || '').toLowerCase();
    return (pState.connectors?.connectors || []).find(c => String(c.id).toLowerCase() === key) || null;
  }

  function connectorText(obj, field) {
    if (!obj) return '';
    return (getLang() === 'ja' && obj[`${field}Ja`]) || obj[field] || '';
  }

  function connectorName(cfg) {
    return connectorText(findConnector(cfg?.id), 'name') || cfg?.id || t('pipe.actConnector');
  }

  function connectorSupports(manifest, side) {
    return (manifest?.kinds || []).some(k => String(k).toLowerCase() === side);
  }

  function connectorSettingsFor(manifest, side) {
    return (manifest?.settings || []).filter(s => !s.for || String(s.for).toLowerCase() === side);
  }

  function usesConnector(cfg, id) {
    return String(cfg?.id || '').toLowerCase() === id.toLowerCase();
  }

  /** Saved pipelines that use a connector, and on which side. */
  function pipelinesUsingConnector(id) {
    return pState.pipelines.map(doc => {
      const p = doc.pipeline || {};
      let output = false;
      for (const list of [p.postActions, ...(p.branches || []).map(b => b.postActions)]) {
        walkAllPostActions(list, act => { if (act.actionType === 'connector' && usesConnector(act.connector, id)) output = true; });
      }
      return { key: doc.pipelineKey, name: p.name || doc.pipelineKey, input: p.input?.sourceType === 'connector' && usesConnector(p.input.connector, id), output };
    }).filter(u => u.input || u.output);
  }

  /** Saved pipelines with their current input, for the Connectors screen. */
  function connectorTargets() {
    return pState.pipelines.map(({ pipelineKey, pipeline: p }) => ({
      key: pipelineKey, name: p?.name || pipelineKey, sourceType: p?.input?.sourceType || 'folder', connectorId: p?.input?.connector?.id
    })).sort((a, b) => a.name.localeCompare(b.name));
  }

  /** Opens a pipeline (or a new draft) with the connector added. Nothing is saved until the user saves it. */
  async function addConnectorToPipeline(side, id, key = '') {
    if (key) {
      if (!(await navigateTo('pipeline', key, 'edit')) || pState.currentKey !== key) return false;
    } else {
      await newPipelineFromSidebar();
      if (state.view !== 'pipeline' || pState.currentKey) return false;
    }
    if (side === 'input') {
      const already = pState.pipeline.input?.sourceType === 'connector' && usesConnector(pState.pipeline.input.connector, id);
      setPipelineSourceType('connector');
      if (!already) selectConnector('input', '', id);
      selectPipelineNode('step', 'input');
    } else {
      addPipelinePostActionForRoute('complete', '', '', 'connector');
      selectConnector('output', pState.sel.path, id);
    }
    return true;
  }

  /** True only when the list was read and the id is not usable on this side. */
  function isUnknownConnector(cfg, side) {
    if (!cfg?.id || !pState.connectors || pState.connectors.failed) return false;
    return !connectorSupports(findConnector(cfg.id), side);
  }

  function connectorIssueTexts(cfg, side) {
    if (!cfg?.id) return [t('pipe.chkNoConnector')];
    if (isUnknownConnector(cfg, side)) return [t('pipe.chkUnknownConnector', { id: cfg.id })];
    return [...connectorSettingsFor(findConnector(cfg.id), side)
      .filter(s => s.required && !s.default && !String(cfg.settings?.[s.name] ?? '').trim())
      .map(s => t('pipe.chkConnectorSetting', { name: connectorName(cfg), setting: connectorText(s, 'label') || s.name })), ...window.connectorForm.issues(cfg, side)];
  }

  function connectorConfigAt(side, path) {
    return side === 'input' ? pState.pipeline.input?.connector : getActionByPath(path)?.connector;
  }

  /** Connector select and settings, shared by the input source and the post-action. */
  function connectorFormHtml(cfg, side, path) {
    const safePath = esc(path);
    const id = cfg?.id || '';
    const catalog = pState.connectors;
    const choices = (catalog?.connectors || []).filter(c => connectorSupports(c, side));
    const manifest = findConnector(id);
    const known = choices.some(c => c === manifest);
    const opts = [`<option value="">${esc(t('pipe.connectorSelect'))}</option>`]
      .concat(choices.map(c => `<option value="${esc(c.id)}" ${c === manifest ? 'selected' : ''}>${esc(connectorText(c, 'name') || c.id)}</option>`));
    if (id && !known) opts.push(`<option value="${esc(id)}" selected>${esc(id)}</option>`);
    const desc = known ? connectorText(manifest, 'description') : '';
    const errors = catalog?.errors || [];
    return `
      <div class="pipe-connector-form">
        <label class="field">
          <span>${esc(t('pipe.connectorLabel'))}</span>
          <select class="input input-sm" onchange="selectConnector('${side}', '${jsAttr(safePath)}', this.value)">${opts.join('')}</select>
          ${desc ? `<span class="muted small">${esc(desc)}</span>` : ''}
        </label>
        ${isUnknownConnector(cfg, side) ? `<div class="pipe-post-warn">⚠ ${esc(t('pipe.chkUnknownConnector', { id }))}</div>` : ''}
        ${errors.length ? `<div class="pipe-post-warn">⚠ ${esc(t('pipe.connectorLoadErrors'))}<br>${errors.map(e => esc(e)).join('<br>')}</div>` : ''}
        ${known ? window.connectorForm.html(side, path) : ''}
      </div>`;
  }

  function renderConnectorInputPanel() {
    const host = document.getElementById('pipeConnectorForm');
    if (!host) return;
    const input = pState.pipeline?.input;
    host.innerHTML = input?.sourceType === 'connector' ? connectorFormHtml(input.connector, 'input', '') : '';
  }

  /** Only Teams, Slack and custom connectors choose between one call for all records and one per record. */
  const connectorHasMode = id => !['', 'excel', 'sqlserver', 'github', 'jira', 'outlook'].includes(String(id || '').toLowerCase());

  /** A new output on the same system starts with the input's connection. */
  function newConnectorConfig(id, side) {
    const settings = {};
    const input = pState.pipeline.input;
    if (side === 'output' && input?.sourceType === 'connector' && usesConnector(input.connector, id)) {
      for (const key of window.connectorForm.shared(id)) {
        if (input.connector.settings?.[key] !== undefined) settings[key] = input.connector.settings[key];
      }
    }
    if (side === 'output' && id === 'excel') settings.columns = `${t('cf.newColumn')} = {{_routeLabel}}`;
    return { id, settings };
  }

  /** Switching connectors resets the settings. */
  function selectConnector(side, path, id) {
    const next = newConnectorConfig(id, side);
    if (side === 'input') {
      pState.pipeline.input.connector = next;
      renderConnectorInputPanel();
    } else {
      const act = getActionByPath(path);
      if (!act) return;
      act.connector = next;
      if (!connectorHasMode(id)) act.executionMode = 'batch';
      renderPostActionsEditor();
      renderInspectorHead();
    }
    renderPipelineCanvas();
    updateStepperBadges();
    updatePipelineDirtyUi();
  }

  /** What the settings form (connector-form.js) needs from the pipeline. */
  function connectorOutputs() {
    const list = [];
    for (const actions of [pState.pipeline.postActions, ...(pState.pipeline.branches || []).map(b => b.postActions)]) {
      walkAllPostActions(actions, act => { if (act.actionType === 'connector' && act.connector) list.push(act.connector); });
    }
    return list;
  }

  function connectorQuestions() {
    const p = pState.pipeline;
    const seen = new Map();
    for (const key of [p.profileKey, ...(p.branches || []).map(b => b.profileKey)]) {
      for (const q of (key && getProfileByKey(key)?.questions) || []) if (q.name && !seen.has(q.name)) seen.set(q.name, q);
    }
    return [...seen.values()];
  }

  window.connectorForm.attach({
    pipeline: () => pState.pipeline,
    config: connectorConfigAt,
    action: getActionByPath,
    find: findConnector,
    text: connectorText,
    settings: connectorSettingsFor,
    outputs: connectorOutputs,
    questions: connectorQuestions,
    fields: () => inferUpstreamRecordFields().fields,
    depth: pathDepth,
    changed: () => {
      renderPipelineCanvas();
      updateStepperBadges();
      updatePipelineDirtyUi();
    },
    fieldsChanged: renderTemplateFieldChips
  });

  function renderConnectorFieldsHtml(act, actionPath) {
    const p = jsAttr(esc(actionPath));
    const id = String(act.connector?.id || '').toLowerCase();
    return `
      <div class="pipe-post-detail pipe-ai-detail">
        <div class="pipe-inline-toolbar">
          ${connectorHasMode(id) ? `<select class="input-sm" data-act-field="executionMode" aria-label="${esc(t('pipe.execMode'))}" onchange="updatePostActionField('${p}', 'executionMode', this.value)">
            <option value="batch" ${act.executionMode !== 'per-item' ? 'selected' : ''}>${esc(t('cf.modeBatch'))}</option>
            <option value="per-item" ${act.executionMode === 'per-item' ? 'selected' : ''}>${esc(t('cf.modePerItem'))}</option>
          </select>` : ''}
          <label class="checkbox-inline">
            <input type="checkbox" ${act.requireConfirmation !== false ? 'checked' : ''} onchange="updatePostActionField('${p}', 'requireConfirmation', this.checked)" />
            <span>${esc(t('pipe.confirmBeforeRun'))}</span>
          </label>
          <label class="pipe-ai-inline"><input type="number" min="5" max="3600" class="input input-sm" value="${esc(String(act.timeoutSec ?? 60))}" oninput="updatePostActionTimeout('${p}', this.value)" /> <span class="muted small">${esc(t('pipe.aiTimeoutUnit'))}</span></label>
        </div>
        ${connectorFormHtml(act.connector, 'output', actionPath)}
      </div>`;
  }

  /** What an approval dialog shows for a connector step: its settings and, when known, what will be sent. */
  function connectorConfirmText(action, preview) {
    const cfg = action.connector || {};
    const set = cfg.settings || {};
    const lines = [`# ${t('pipe.connectorLabel')}: ${connectorName(cfg)}`];
    const defaults = connectorSettingsFor(findConnector(cfg.id), 'output')
      .filter(s => s.default && set[s.name] === undefined)
      .map(s => `${s.name} = ${s.default} ${t('pipe.connectorDefaultMark')}`);
    lines.push(...Object.entries(set).map(([k, v]) => `${k} = ${v}`), ...defaults);
    if (preview) lines.push('', `# ${t('pipe.connectorPreview')}`, preview);
    return lines.join('\n');
  }

  /** Fills the llm / agent / connector settings the first time a post-action becomes that type. */
  function ensureAiActionDefaults(act) {
    if (act.actionType === 'connector') {
      if (!act.connector) {
        act.connector = newConnectorConfig('excel', 'output');
        act.requireConfirmation = true;
        act.executionMode = 'batch';
      }
    } else if (act.actionType === 'llm') {
      if (!act.llm) {
        act.llm = {
          engine: 'claude',
          model: 'haiku',
          prompt: t('pipe.llmDefaultPrompt'),
          outputField: 'llmComment'
        };
        act.executionMode = 'per-item';
      }
      // requireConfirmation is left as is: llm steps ignore it, and a step switched back to script keeps asking.
    } else if (act.actionType === 'agent') {
      if (!act.agent) {
        act.agent = {
          engine: 'claude',
          model: 'sonnet',
          task: t('pipe.agentDefaultTask'),
          workDirectory: '',
          allowedTools: ['Read', 'Glob', 'Grep', 'Write(out/**)'],
          maxTurns: 20
        };
        act.requireConfirmation = true;
        if (!act.timeoutSec || act.timeoutSec < 300) act.timeoutSec = 600;
      }
      act.executionMode = 'batch';
    }
  }

  /** llm / agent settings. Typing only touches the model and the canvas so the field keeps focus. */
  function updatePostActionAiField(path, group, field, val, rerender = false) {
    const act = getActionByPath(path);
    if (!act) return;
    act[group] = act[group] || {};
    if (val === '' || val === null || val === undefined || (typeof val === 'number' && Number.isNaN(val))) delete act[group][field];
    else act[group][field] = val;
    // Claude Code aliases mean nothing to Copilot: leave the model empty so Copilot uses its default.
    if (field === 'engine' && val === 'copilot' && ['haiku', 'sonnet', 'opus', 'fable'].includes(String(act[group].model || '').toLowerCase())) {
      delete act[group].model;
    }
    if (rerender) renderPostActionsEditor();
    if (rerender) renderInspectorHead();
    renderPipelineCanvas();
    updateStepperBadges();
    updatePipelineDirtyUi();
  }

  function updatePostActionAgentTools(path, text) {
    const tools = String(text || '').split(/[,\n]/).map(s => s.trim()).filter(Boolean);
    updatePostActionAiField(path, 'agent', 'allowedTools', tools);
  }

  function updatePostActionTimeout(path, val) {
    const act = getActionByPath(path);
    if (!act) return;
    const n = Number(val);
    if (Number.isFinite(n) && n > 0) act.timeoutSec = Math.round(n);
    updatePipelineDirtyUi();
  }

  // ---- llm / agent editors: model list, JSON output, tools, work folder, prompt variables ----

  const aiModelCache = {};

  /** The engine's model list, shared with the AI chat (/api/chat/models). Re-renders once it arrives. */
  function aiModelsFor(engine) {
    const e = engine || 'claude';
    if (aiModelCache[e]) return Array.isArray(aiModelCache[e]) ? aiModelCache[e] : [];
    aiModelCache[e] = 'loading';
    fetch(`/api/chat/models?backend=${encodeURIComponent(e)}`)
      .then(r => (r.ok ? r.json() : []))
      .catch(() => [])
      .then(list => {
        aiModelCache[e] = Array.isArray(list) ? list : [];
        renderPostActionsEditor();
        refreshPickList('pipePreLlmModel');
      });
    return [];
  }

  pickSources.aiModels = {
    items: () => {
      const engine = document.getElementById('pipePreLlmEngine').value;
      const models = aiModelsFor(engine);
      return {
        items: models.filter(m => m.id && m.id !== 'auto').map(m => ({ path: m.id, group: '', description: m.name !== m.id ? m.name : '' })),
        loading: aiModelCache[engine] === 'loading', empty: esc(t('pipe.modelsNone'))
      };
    }
  };

  /** The routes the records of the chosen earlier run went to. */
  const prevRouteCache = {};
  pickSources.prevRoutes = {
    items: () => {
      const id = pState.pipeline.input?.previousRunId || '';
      if (id && !prevRouteCache[id]) {
        prevRouteCache[id] = 'loading';
        fetch(`/api/pipeline-runs/${encodeURIComponent(id)}`).then(r => (r.ok ? r.json() : null)).catch(() => null).then(run => {
          const routes = new Map();
          for (const { execution: ex } of run?.records || []) {
            if (!ex?.route) continue;
            const x = routes.get(ex.route) || { path: ex.route, group: '', description: ex.routeLabel !== ex.route ? ex.routeLabel || '' : '', n: 0 };
            x.typeText = t('pipe.recordsCountUnit', { n: ++x.n });
            routes.set(ex.route, x);
          }
          if (run) prevRouteCache[id] = [...routes.values()];
          else delete prevRouteCache[id];
          if (run) refreshPickList('pipePrevRouteFilter');
          else if (pickOpen?.input.id === 'pipePrevRouteFilter') closePickList();
        });
      }
      const routes = prevRouteCache[id];
      return { items: Array.isArray(routes) ? routes : [], loading: routes === 'loading', empty: esc(t(id ? 'pipe.prevRoutesNone' : 'pipe.prevRoutesPickRun')) };
    }
  };

  function aiModelSelectHtml(group, c, p) {
    const models = aiModelsFor(c.engine).filter(m => m.id && m.id !== 'auto');
    const cur = c.model || '';
    const opts = [`<option value="">${esc(t('pipe.aiModelDefault'))}</option>`]
      .concat(models.map(m => `<option value="${esc(m.id)}" ${m.id === cur ? 'selected' : ''}>${esc(m.name && m.name !== m.id ? `${m.name} (${m.id})` : m.id)}</option>`));
    if (cur && !models.some(m => m.id === cur)) opts.push(`<option value="${esc(cur)}" selected>${esc(cur)}</option>`);
    return `<select class="input input-sm" data-ai-model="${group}" aria-label="${esc(t('pipe.aiModel'))}" onchange="updatePostActionAiField('${p}', '${group}', 'model', this.value)">${opts.join('')}</select>`;
  }

  /** Variables a prompt (llm) or task (agent) can use, as {token, tip, cls}. */
  function aiTemplateVars(act, path) {
    const v = (name, tip, cls) => ({ token: `{{${name}}}`, name, tip, cls });
    if (act?.actionType === 'agent') {
      return ['_recordsFile', '_resultsFile', '_runDir', '_workDir', '_count'].map(n => v(n, t('pipe.aiVar' + n), 'is-root'));
    }
    if (act?.executionMode !== 'per-item') {
      return ['_records', '_count'].map(n => v(n, t('pipe.aiVar' + n), 'is-root'));
    }
    // This step's own outputs are not inputs yet.
    const own = new Set([act.llm?.outputField || 'llmOutput', ...Object.keys(act.llm?.outputSchema?.properties || {})].map(x => x.toLowerCase()));
    const fields = inferUpstreamRecordFields().fields.filter(f => !own.has(f.toLowerCase())).slice(0, 16).map(f => v(f, t('pipe.varDescUpstreamItem'), 'is-upstream'));
    const decision = ['_routeLabel', '_route', '_primaryProbability', '_source', '_answers'].map(n => v(n, t('pipe.varDesc_' + n), 'is-decision'));
    const whole = [v('_json', t('pipe.aiVar_json'), 'is-root')];
    const chain = pathDepth(path) > 1 ? ['_chainedRoute', '_chainedRouteLabel'].map(n => v(n, t('pipe.varDesc_' + n), 'is-chain')) : [];
    return [...whole, ...fields, ...decision, ...chain];
  }

  function aiVarChipsHtml(act, path, onclickExpr) {
    const expr = typeof onclickExpr === 'function' ? onclickExpr : () => onclickExpr;
    return `<div class="pipe-var-bar pipe-ai-vars"><div class="pipe-var-row">
      <span class="pipe-var-label">${esc(t('pipe.varInsertLabel'))}</span>
      ${aiTemplateVars(act, path).map(x => `<button type="button" class="pipe-field-chip ${x.cls}" title="${esc(x.tip || x.token)}" data-token="${esc(x.token)}" onclick="${expr(x.token)}">${esc(x.token)}</button>`).join('')}
      <span class="pipe-var-slash-hint">${esc(t('pipe.aiTplHint'))}</span>
    </div></div>`;
  }

  /** Prompt / task: chips, an expand button, and a textarea with {{ completion. */
  function aiTemplateFieldHtml(act, safePath, group, field, labelKey, rows) {
    const p = jsAttr(safePath);
    const kind = group === 'llm' ? 'llm-prompt' : 'agent-task';
    const value = act[group]?.[field] || '';
    return `
      <div class="field">
        <div class="pipe-ai-field-head">
          <span title="${group}.${field}">${esc(t(labelKey))}</span>
          <button class="pipe-expand-btn pipe-expand-btn-xs" type="button" data-ai-expand="${kind}" onclick="openCodeEditorModal('${kind}', '${p}')" title="${esc(t('pipe.expandEditor'))}" aria-label="${esc(t('pipe.expandEditor'))}">
            <svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12.5 3.5h4v4M16.5 3.5l-5 5M7.5 16.5h-4v-4M3.5 16.5l5-5"></path></svg>
          </button>
        </div>
        ${aiVarChipsHtml(act, safePath, `insertAiTemplateToken('${p}', '${group}', '${field}', this.dataset.token)`)}
        <textarea class="code-textarea pipe-ai-prompt" rows="${rows}" spellcheck="false" data-ai-tpl-path="${esc(safePath)}" data-ai-tpl-field="${group}.${field}" oninput="updatePostActionAiField('${p}', '${group}', '${field}', this.value)">${esc(value)}</textarea>
      </div>`;
  }

  function insertAiTemplateToken(path, group, field, token) {
    const ta = [...document.querySelectorAll('textarea[data-ai-tpl-path]')]
      .find(el => el.dataset.aiTplPath === path && el.dataset.aiTplField === `${group}.${field}` && el.offsetParent);
    if (ta) insertTextAtCursor(ta, token);
  }

  // JSON output (outputSchema): a field table for the common case, raw JSON for the rest.
  const AI_SCHEMA_TYPES = ['string', 'number', 'integer', 'boolean', 'array', 'object'];

  function aiSchemaHtml(act, safePath, group) {
    const c = act[group] || {};
    const p = jsAttr(safePath);
    const sch = c.outputSchema;
    const props = Object.entries(sch?.properties || {});
    const required = new Set(sch?.required || []);
    return `
      <div class="pipe-ai-schema" data-ai-schema="${group}">
        <label class="checkbox-inline">
          <input type="checkbox" data-ai-json="${group}" ${sch ? 'checked' : ''} onchange="toggleAiOutputSchema('${p}', '${group}', this.checked)" />
          <span title="${group}.outputSchema">${esc(t('pipe.aiJsonOutput'))}</span>
        </label>
        <div class="muted small pipe-ai-hint">${esc(t(group === 'agent' ? 'pipe.aiJsonHintAgent' : 'pipe.aiJsonHint'))}</div>
        ${sch ? `
          <div class="pipe-ai-schema-rows">
            ${props.map(([name, def], i) => {
              const type = Array.isArray(def?.type) ? def.type.find(x => x !== 'null') : (def?.type || 'string');
              return `<div class="pipe-ai-schema-row" data-ai-schema-row="${i}">
                <input class="input input-sm mono" value="${esc(name)}" aria-label="${esc(t('pipe.aiSchemaName'))}" placeholder="${esc(t('pipe.aiSchemaName'))}" onchange="updateAiSchemaField('${p}', '${group}', ${i}, 'name', this.value)" />
                <select class="input input-sm" aria-label="${esc(t('pipe.aiSchemaType'))}" onchange="updateAiSchemaField('${p}', '${group}', ${i}, 'type', this.value)">
                  ${AI_SCHEMA_TYPES.map(x => `<option value="${x}" ${x === type ? 'selected' : ''}>${esc(t('pipe.aiType_' + x))}</option>`).join('')}
                </select>
                <input class="input input-sm" value="${esc(def?.description || '')}" aria-label="${esc(t('pipe.aiSchemaDesc'))}" placeholder="${esc(t('pipe.aiSchemaDesc'))}" oninput="updateAiSchemaField('${p}', '${group}', ${i}, 'description', this.value)" />
                <label class="checkbox-inline small" title="${esc(t('pipe.aiSchemaRequired'))}"><input type="checkbox" ${required.has(name) ? 'checked' : ''} onchange="updateAiSchemaField('${p}', '${group}', ${i}, 'required', this.checked)" /> ${esc(t('pipe.aiSchemaRequiredShort'))}</label>
                <button class="icon-btn" type="button" aria-label="${esc(t('pipe.aiSchemaRemove'))}" onclick="removeAiSchemaField('${p}', '${group}', ${i})">✕</button>
              </div>`;
            }).join('')}
            <button class="btn btn-default btn-sm" type="button" onclick="addAiSchemaField('${p}', '${group}')">${esc(t('pipe.aiSchemaAdd'))}</button>
          </div>
          <details class="pipe-ai-schema-json">
            <summary class="muted small">${esc(t('pipe.aiSchemaJson'))}</summary>
            <textarea class="code-textarea" rows="8" spellcheck="false" data-ai-schema-json="${group}" onchange="updateAiOutputSchemaJson('${p}', '${group}', this)">${esc(JSON.stringify(sch, null, 2))}</textarea>
            <div class="small pipe-ai-schema-error hidden" style="color:var(--danger-fg);"></div>
          </details>` : ''}
      </div>`;
  }

  function setAiSchema(path, group, schema) {
    const act = getActionByPath(path);
    if (!act) return;
    act[group] = act[group] || {};
    if (schema) act[group].outputSchema = schema;
    else delete act[group].outputSchema;
    renderPostActionsEditor();
    renderPipelineCanvas();
    updateStepperBadges();
    updatePipelineDirtyUi();
  }

  function toggleAiOutputSchema(path, group, on) {
    const first = group === 'agent' ? 'summary' : 'comment';
    setAiSchema(path, group, on
      ? { type: 'object', properties: { [first]: { type: 'string' } }, required: [first], additionalProperties: false }
      : null);
  }

  function currentAiSchema(path, group) {
    const sch = getActionByPath(path)?.[group]?.outputSchema;
    return sch ? cloneJson(sch) : null;
  }

  function updateAiSchemaField(path, group, idx, key, value) {
    const sch = currentAiSchema(path, group);
    if (!sch) return;
    const entries = Object.entries(sch.properties || {});
    if (!entries[idx]) return;
    const [name, def] = entries[idx];
    let required = new Set(sch.required || []);
    if (key === 'name') {
      const nn = String(value || '').trim();
      if (!nn || nn === name || entries.some(([n]) => n === nn)) { renderPostActionsEditor(); return; }
      entries[idx] = [nn, def];
      if (required.delete(name)) required.add(nn);
    } else if (key === 'type') {
      const d = { ...def, type: value };
      if (value !== 'array') delete d.items; else d.items = d.items || { type: 'string' };
      if (value !== 'object') delete d.properties;
      entries[idx] = [name, d];
    } else if (key === 'description') {
      const d = { ...def };
      if (value) d.description = value; else delete d.description;
      entries[idx] = [name, d];
    } else if (key === 'required') {
      if (value) required.add(name); else required.delete(name);
    }
    sch.properties = Object.fromEntries(entries);
    sch.required = Object.keys(sch.properties).filter(n => required.has(n));
    if (key === 'description') {
      // Typing: keep focus, update the model only.
      const act = getActionByPath(path);
      act[group].outputSchema = sch;
      const raw = document.querySelector(`textarea[data-ai-schema-json="${group}"]`);
      if (raw && document.activeElement !== raw) raw.value = JSON.stringify(sch, null, 2);
      updatePipelineDirtyUi();
      return;
    }
    setAiSchema(path, group, sch);
  }

  function addAiSchemaField(path, group) {
    const sch = currentAiSchema(path, group) || { type: 'object', properties: {}, required: [], additionalProperties: false };
    sch.properties = sch.properties || {};
    let n = 1;
    while (sch.properties[`field${n}`]) n++;
    sch.properties[`field${n}`] = { type: 'string' };
    sch.required = [...(sch.required || []), `field${n}`];
    setAiSchema(path, group, sch);
  }

  function removeAiSchemaField(path, group, idx) {
    const sch = currentAiSchema(path, group);
    if (!sch) return;
    const name = Object.keys(sch.properties || {})[idx];
    if (!name) return;
    delete sch.properties[name];
    sch.required = (sch.required || []).filter(r => r !== name);
    setAiSchema(path, group, sch);
  }

  function updateAiOutputSchemaJson(path, group, el) {
    const errEl = el.parentElement?.querySelector('.pipe-ai-schema-error');
    try {
      const parsed = JSON.parse(el.value);
      if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error(t('pipe.aiSchemaNotObject'));
      errEl?.classList.add('hidden');
      setAiSchema(path, group, parsed);
    } catch (e) {
      if (errEl) {
        errEl.textContent = e.message;
        errEl.classList.remove('hidden');
      }
    }
  }

  // Allowed tools as checkboxes. "all" = every file tool; Write / Edit may be limited to a path pattern.
  const AGENT_TOOL_CHOICES = ['Read', 'Glob', 'Grep', 'Write', 'Edit'];

  function parseAgentTools(list) {
    const st = { all: false, names: new Set(), pattern: '', other: [] };
    (list || []).forEach(raw => {
      const r = String(raw || '').trim();
      if (!r) return;
      if (r === '*' || r.toLowerCase() === 'all') { st.all = true; return; }
      const m = /^([A-Za-z_]\w*)(?:\((.*)\))?$/.exec(r);
      const name = m?.[1] || r;
      if (AGENT_TOOL_CHOICES.includes(name)) {
        st.names.add(name);
        if (m?.[2] && (name === 'Write' || name === 'Edit')) st.pattern = st.pattern || m[2];
      } else {
        st.other.push(r);
      }
    });
    return st;
  }

  function buildAgentTools(st) {
    if (st.all) return ['all', ...st.other];
    const out = AGENT_TOOL_CHOICES.filter(n => st.names.has(n))
      .map(n => ((n === 'Write' || n === 'Edit') && st.pattern ? `${n}(${st.pattern})` : n));
    return [...out, ...st.other];
  }

  function setAgentTool(path, name, on) {
    const act = getActionByPath(path);
    if (!act) return;
    const st = parseAgentTools(act.agent?.allowedTools);
    if (name === 'all') {
      st.all = !!on;
      // Leaving "all" falls back to read-only tools instead of none.
      if (!on && st.names.size === 0) ['Read', 'Glob', 'Grep'].forEach(n => st.names.add(n));
    }
    else if (on) st.names.add(name);
    else st.names.delete(name);
    updatePostActionAiField(path, 'agent', 'allowedTools', buildAgentTools(st), true);
  }

  function setAgentWritePattern(path, pattern) {
    const act = getActionByPath(path);
    if (!act) return;
    const st = parseAgentTools(act.agent?.allowedTools);
    st.pattern = String(pattern || '').trim();
    updatePostActionAiField(path, 'agent', 'allowedTools', buildAgentTools(st), true);
  }

  function agentToolsHtml(c, p) {
    const st = parseAgentTools(c.allowedTools);
    const writes = st.all || st.names.has('Write') || st.names.has('Edit');
    return `
      <div class="field pipe-agent-tools">
        <span title="agent.allowedTools">${esc(t('pipe.agentTools'))}</span>
        <div class="pipe-agent-tool-row">
          <label class="checkbox-inline"><input type="checkbox" data-agent-tool="all" ${st.all ? 'checked' : ''} onchange="setAgentTool('${p}', 'all', this.checked)" /> <strong>${esc(t('pipe.agentToolAll'))}</strong></label>
          ${AGENT_TOOL_CHOICES.map(n => `<label class="checkbox-inline" title="${esc(t('pipe.agentTool' + n))}"><input type="checkbox" data-agent-tool="${n}" ${st.all || st.names.has(n) ? 'checked' : ''} ${st.all ? 'disabled' : ''} onchange="setAgentTool('${p}', '${n}', this.checked)" /> ${esc(t('pipe.agentTool' + n))}</label>`).join('')}
        </div>
        ${writes && !st.all ? `<label class="pipe-ai-inline pipe-agent-write">
          <span class="muted small">${esc(t('pipe.agentWritePattern'))}</span>
          <input class="input input-sm mono" data-agent-write-pattern value="${esc(st.pattern)}" placeholder="${esc(t('pipe.agentWritePatternPh'))}" onchange="setAgentWritePattern('${p}', this.value)" />
        </label>` : ''}
        <span class="muted small">${esc(t(st.all ? 'pipe.agentToolAllHint' : 'pipe.agentToolsHint'))}</span>
        ${st.other.length ? `<span class="small" style="color:var(--warn-fg);">${esc(t('pipe.agentToolsOther', { list: st.other.join(', ') }))}</span>` : ''}
        <span class="muted small mono" data-agent-tools-raw>${esc((c.allowedTools || []).join(', ') || '-')}</span>
      </div>`;
  }

  // Work folder: datalist of existing folders, a picker on the desktop app, and where the path points.
  const agentFolderState = { info: null, loading: false, resolved: {} };

  function loadAgentFolders(path) {
    const key = String(path || '');
    if (key in agentFolderState.resolved) return;
    agentFolderState.resolved[key] = null;
    fetch(`/api/pipelines/agent-work-folder?path=${encodeURIComponent(key)}`)
      .then(r => (r.ok ? r.json() : null))
      .then(info => {
        if (!info) return;
        agentFolderState.info = info;
        agentFolderState.resolved[key] = info;
        let dl = document.getElementById('pipeAgentFolderList');
        if (!dl) {
          dl = document.createElement('datalist');
          dl.id = 'pipeAgentFolderList';
          document.body.appendChild(dl);
        }
        dl.innerHTML = (info.folders || []).map(f => `<option value="${esc(f)}"></option>`).join('');
        renderAgentFolderStatus(key);
      })
      .catch(() => {});
  }

  function agentFolderStatusText(path) {
    const info = agentFolderState.resolved[String(path || '')];
    if (!info) return '';
    return path
      ? t(info.exists ? 'pipe.agentFolderExists' : 'pipe.agentFolderMissing', { path: info.resolved || '' })
      : t('pipe.agentFolderRoot', { path: info.root || '' });
  }

  function renderAgentFolderStatus(path) {
    document.querySelectorAll('[data-agent-folder-status]').forEach(el => {
      if (el.dataset.agentFolderStatus === String(path || '')) el.textContent = agentFolderStatusText(path);
    });
  }

  function onAgentWorkFolderInput(path, el) {
    const value = el.value.trim();
    updatePostActionAiField(path, 'agent', 'workDirectory', value);
    const status = el.closest('.field')?.querySelector('[data-agent-folder-status]');
    if (status) {
      status.dataset.agentFolderStatus = value;
      status.textContent = agentFolderStatusText(value);
    }
    clearTimeout(agentFolderState.timer);
    agentFolderState.timer = setTimeout(() => loadAgentFolders(value), 250);
  }

  async function pickAgentWorkFolder(path) {
    const act = getActionByPath(path);
    if (!act || typeof desktopRequest !== 'function') return;
    try {
      const initial = agentFolderState.resolved[act.agent?.workDirectory || '']?.resolved || agentFolderState.info?.root || '';
      const picked = await desktopRequest('pickFolder', { initial, allowNewFolder: true, title: t('pipe.agentWorkDir') });
      if (!picked) return;
      const res = await fetch(`/api/pipelines/agent-work-folder?picked=${encodeURIComponent(picked)}`).then(r => r.json());
      agentFolderState.resolved[res.value || ''] = res;
      updatePostActionAiField(path, 'agent', 'workDirectory', res.value || picked, true);
    } catch (e) {
      showToast?.(String(e?.message || e), true);
    }
  }

  function agentWorkFolderHtml(c, p) {
    const value = c.workDirectory || '';
    loadAgentFolders(value);
    const canPick = typeof isDesktop !== 'undefined' && isDesktop;
    return `
      <div class="field">
        <span title="agent.workDirectory">${esc(t('pipe.agentWorkDir'))}</span>
        <div class="pipe-ai-folder-row">
          <input class="input input-sm mono" data-pick="list" data-pick-list="pipeAgentFolderList" ${PICK_ATTRS} data-agent-work-folder value="${esc(value)}" placeholder="samples/ai-steps/workspace" oninput="onAgentWorkFolderInput('${p}', this)" />
          ${canPick ? `<button class="pipe-icon-btn" type="button" onclick="pickAgentWorkFolder('${p}')" title="${esc(t('pipe.agentPickFolder'))}" aria-label="${esc(t('pipe.agentPickFolder'))}">
            <svg viewBox="0 0 20 20" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M2.5 6V4.5a1 1 0 0 1 1-1h4l2 2h7a1 1 0 0 1 1 1V15.5a1 1 0 0 1-1 1h-13a1 1 0 0 1-1-1z"></path></svg>
          </button>` : ''}
        </div>
        <span class="muted small mono" data-agent-folder-status="${esc(value)}">${esc(agentFolderStatusText(value))}</span>
        <span class="muted small">${esc(t('pipe.agentWorkDirHint'))}</span>
      </div>`;
  }

  function renderLlmFieldsHtml(act, safePath, insp) {
    const c = act.llm || {};
    const p = jsAttr(safePath);
    const perItem = act.executionMode === 'per-item';
    return `
      <div class="pipe-post-detail pipe-ai-detail">
        <div class="pipe-inline-toolbar">
          ${aiEngineSelectHtml('llm', c.engine, p)}
          <select class="input-sm" data-act-field="executionMode" aria-label="${esc(t('pipe.execMode'))}" onchange="updatePostActionField('${p}', 'executionMode', this.value)">
            <option value="per-item" ${perItem ? 'selected' : ''}>${esc(t('pipe.llmModePerItem'))}</option>
            <option value="batch" ${!perItem ? 'selected' : ''}>${esc(t('pipe.llmModeBatch'))}</option>
          </select>
          <label class="pipe-ai-inline"><input type="number" min="5" max="3600" class="input input-sm" value="${esc(String(act.timeoutSec ?? 60))}" oninput="updatePostActionTimeout('${p}', this.value)" /> <span class="muted small">${esc(t('pipe.aiTimeoutUnit'))}</span></label>
        </div>
        <div class="muted small pipe-ai-hint">${esc(t('pipe.llmHint'))}</div>
        <div class="${insp ? 'pipe-insp-stack' : 'form-grid-2'}">
          <label class="field">
            <span title="llm.model">${esc(t('pipe.aiModel'))}</span>
            ${aiModelSelectHtml('llm', c, p)}
          </label>
          ${perItem ? `<label class="field">
            <span title="llm.outputField">${esc(t('pipe.llmOutputField'))}</span>
            <input class="input input-sm mono" value="${esc(c.outputField || '')}" placeholder="${esc(c.outputSchema ? t('pipe.llmOutputFieldSchemaPh') : 'llmOutput')}" oninput="updatePostActionAiField('${p}', 'llm', 'outputField', this.value.trim())" />
          </label>` : ''}
        </div>
        ${aiTemplateFieldHtml(act, safePath, 'llm', 'prompt', 'pipe.llmPrompt', 6)}
        ${aiSchemaHtml(act, safePath, 'llm')}
        <label class="field">
          <span title="llm.mockOutput">${esc(t('pipe.aiMock'))}</span>
          <input class="input input-sm" value="${esc(c.mockOutput || '')}" placeholder="${esc(c.outputSchema ? t('pipe.aiMockSchemaPh') : perItem ? '[mock] {{_routeLabel}} {{_source}}' : '[mock] {{_count}} record(s)')}" oninput="updatePostActionAiField('${p}', 'llm', 'mockOutput', this.value)" />
        </label>
      </div>`;
  }

  function renderAgentFieldsHtml(act, safePath, insp) {
    const c = act.agent || {};
    const p = jsAttr(safePath);
    return `
      <div class="pipe-post-detail pipe-ai-detail">
        <div class="pipe-inline-toolbar">
          ${aiEngineSelectHtml('agent', c.engine, p)}
          <label class="checkbox-inline">
            <input type="checkbox" ${act.requireConfirmation !== false ? 'checked' : ''} onchange="updatePostActionField('${p}', 'requireConfirmation', this.checked)" />
            <span>${esc(t('pipe.confirmBeforeRun'))}</span>
          </label>
          <label class="pipe-ai-inline"><input type="number" min="5" max="3600" class="input input-sm" value="${esc(String(act.timeoutSec ?? 600))}" oninput="updatePostActionTimeout('${p}', this.value)" /> <span class="muted small">${esc(t('pipe.aiTimeoutUnit'))}</span></label>
        </div>
        <div class="muted small pipe-ai-hint">${esc(t('pipe.agentHint'))}</div>
        ${agentWorkFolderHtml(c, p)}
        <div class="${insp ? 'pipe-insp-stack' : 'form-grid-2'}">
          <label class="field">
            <span title="agent.model">${esc(t('pipe.aiModel'))}</span>
            ${aiModelSelectHtml('agent', c, p)}
          </label>
          <label class="field">
            <span title="agent.maxTurns">${esc(t('pipe.agentMaxTurns'))}</span>
            <input type="number" min="1" max="200" class="input input-sm" value="${esc(String(c.maxTurns ?? ''))}" placeholder="20" oninput="updatePostActionAiField('${p}', 'agent', 'maxTurns', this.value ? Number(this.value) : null)" />
          </label>
        </div>
        ${agentToolsHtml(c, p)}
        ${aiTemplateFieldHtml(act, safePath, 'agent', 'task', 'pipe.agentTask', 7)}
        <label class="field">
          <span title="agent.outputField">${esc(t('pipe.agentOutputField'))}</span>
          <input class="input input-sm mono" value="${esc(c.outputField || '')}" placeholder="agentOutput" oninput="updatePostActionAiField('${p}', 'agent', 'outputField', this.value.trim())" />
          <span class="muted small">${esc(t('pipe.agentOutputHint'))}</span>
        </label>
        ${aiSchemaHtml(act, safePath, 'agent')}
        <label class="field">
          <span title="agent.mockOutput">${esc(t('pipe.aiMock'))}</span>
          <input class="input input-sm" value="${esc(c.mockOutput || '')}" placeholder="${esc(c.outputSchema ? t('pipe.aiMockSchemaPh') : '[mock] ...')}" oninput="updatePostActionAiField('${p}', 'agent', 'mockOutput', this.value)" />
        </label>
      </div>`;
  }

  function updatePostActionField(path, field, val, rerender = true) {
    const act = getActionByPath(path);
    if (!act) return;
    act[field] = val;
    if (field === 'actionType') ensureAiActionDefaults(act);
    if (rerender && (field === 'trigger' || field === 'routeId' || field === 'actionType' || field === 'enabled' || field === 'targetProfileKey' || field === 'scriptEngine' || field === 'executionMode')) {
      renderPostActionsEditor();
    }
    if (field === 'targetProfileKey' && val) {
      ensurePipelineProfilesLoaded();
    }
    if (field === 'description' || field === 'actionType' || field === 'targetProfileKey') renderInspectorHead();
    renderPipelineFlowDiagram();
    updateStepperBadges();
    updatePipelineDirtyUi();
  }

  /** Memo edits only touch the model and the canvas, so the textarea keeps focus while typing. */
  function updatePostActionNote(path, val) {
    const act = getActionByPath(path);
    if (!act) return;
    if (String(val).trim()) act.note = val;
    else delete act.note;
    renderPipelineCanvas();
    updatePipelineDirtyUi();
  }

  function stepNoteOf(step) {
    return pState.pipeline?.stepNotes?.[step] || '';
  }

  function setPipelineStepNote(step, val) {
    const p = pState.pipeline;
    if (!p) return;
    const notes = { ...(p.stepNotes || {}) };
    if (String(val).trim()) notes[step] = val;
    else delete notes[step];
    if (Object.keys(notes).length) p.stepNotes = notes;
    else delete p.stepNotes;
    renderPipelineCanvas();
    updatePipelineDirtyUi();
  }

  /** An optional memo: a small link while empty, open when there is something to read. `attrs` goes on the textarea. */
  function memoFieldHtml(key, value, attrs) {
    return `<details class="pipe-memo-field" ${String(value || '').trim() ? 'open' : ''}>
      <summary title="${esc(key)}" onclick="focusMemoOnOpen(this)" data-i18n="memo.label">${esc(t('memo.label'))}</summary>
      <textarea class="input input-sm" rows="2" ${attrs} aria-label="${esc(t('memo.label'))}" data-i18n-aria-label="memo.label" placeholder="${esc(t('memo.ph'))}" data-i18n-placeholder="memo.ph">${esc(value || '')}</textarea>
    </details>`;
  }

  function focusMemoOnOpen(summary) {
    const box = summary.parentElement;
    // The click runs before <details> toggles.
    setTimeout(() => { if (box.open) box.querySelector('textarea').focus(); });
  }

  /** Puts a memo field at the end of each step card (STEP 1-4) and fills it from the pipeline. */
  function renderStepNoteFields() {
    for (const step of ['input', 'preprocess', 'decision', 'post']) {
      const body = document.querySelector(`.pipe-acc-card[data-acc-step="${step}"] > .pipe-acc-body`);
      if (!body) continue;
      let ta = body.querySelector(':scope > .pipe-memo-field textarea');
      if (!ta) {
        body.insertAdjacentHTML('beforeend', memoFieldHtml(`stepNotes.${step}`, '', `data-step-note="${step}"`));
        ta = body.querySelector(':scope > .pipe-memo-field textarea');
        ta.addEventListener('input', () => setPipelineStepNote(step, ta.value));
      }
      if (document.activeElement !== ta && ta.value !== stepNoteOf(step)) {
        ta.value = stepNoteOf(step);
        ta.closest('details').open = !!ta.value.trim();
      }
      // On the canvas, STEP 4's card also hosts a selected action or route: show the step memo only for the step itself.
      const own = pState.view !== 'canvas' || step !== 'post' || pState.sel?.kind === 'step';
      ta.closest('.pipe-memo-field').classList.toggle('hidden', !own);
    }
  }

  function memoHtml(note) {
    const text = String(note || '').trim();
    return text ? `<span class="pc-memo" title="${esc(text)}">${esc(text)}</span>` : '';
  }

  function checkAiAction(a, node, push) {
    if (a.actionType === 'connector') connectorIssueTexts(a.connector, 'output').forEach(text => push('error', text, node));
    if (a.actionType === 'llm' && !(a.llm?.prompt || '').trim()) push('error', t('pipe.chkNoLlmPrompt'), node);
    if (a.actionType === 'agent') {
      if (!(a.agent?.task || '').trim()) push('error', t('pipe.chkNoAgentTask'), node);
      if (!(a.agent?.workDirectory || '').trim()) push('error', t('pipe.chkNoAgentWorkDir'), node);
    }
  }

  /** Adds record fields a post-action created (an llm outputField) to the result columns. */
  function mergeNewRecordColumns(records) {
    const run = pState.runResult;
    if (!run) return;
    run.columns = run.columns || [];
    const seen = new Set(run.columns.map(c => c.toLowerCase()));
    (records || []).forEach(r => Object.keys(r.fields || {}).forEach(k => {
      if (!k.startsWith('_') && !seen.has(k.toLowerCase())) { seen.add(k.toLowerCase()); run.columns.push(k); }
    }));
  }

  function runConfiguredPostActionNow(path) {
    const { list, idx, parent } = getActionListAndIndex(path);
    const act = list && idx >= 0 ? list[idx] : null;
    const allRecords = flowRun()?.records || [];
    if (!act || !allRecords.length) return;
    const branchId = branchIdForPath(path);
    const branch = branchId ? getBranchByPath(path) : null;
    const isAiSkipBranch = branchSkipsAi(branch) && !parent;
    const records = branchId
      ? allRecords.filter(r => (r.branchId || '').toLowerCase() === branchId.toLowerCase())
      : allRecords;
    const resolveExec = r => parent
      ? r.chainedResults?.find(c => c.actionId === parent.id)?.execution
      : r.execution;
    const targets = (act.trigger === 'complete' || isAiSkipBranch)
      ? records.filter(r => (!parent && r.skippedAi && r.status === 'ok') || (resolveExec(r) && !resolveExec(r).errorKind))
      : records.filter(r => {
          const ex = resolveExec(r);
          // A route a person chose in the review inbox counts at the level it was chosen for.
          const route = r.review && (r.review.parentActionId || '') === (parent?.id || '') ? r.review.route : ex?.route;
          return ex && !ex.errorKind && (route || '').toLowerCase() === (act.routeId || '').toLowerCase();
        });
    if (['script', 'agent', 'connector'].includes(act.actionType) && act.requireConfirmation !== false) {
      openScriptConfirmModal(act, targets, parent?.id || null, branchId || null);
    } else {
      executePostActionDirect(act, targets, parent?.id || null, { branchId: branchId || null });
    }
  }

  function openScriptConfirmModal(action, targetRecords, parentActionId = null, branchId = null, approvesPending = false) {
    pState.pendingScriptConfirm = { action, targetRecords, parentActionId, branchId, approvesPending };
    const meta = document.getElementById('scriptConfirmMeta');
    const code = document.getElementById('scriptConfirmCode');
    const title = document.getElementById('scriptConfirmTitle');
    if (title) title.textContent = t(action.actionType === 'agent' ? 'pipe.confirmAgentTitle' : action.actionType === 'connector' ? 'pipe.confirmConnectorTitle' : 'pipe.confirmScriptTitle');
    if (action.actionType === 'connector') {
      const pending = approvesPending ? (pState.runResult?.postActionResults || []).find(r => r.status === 'pending_approval'
        && r.actionId === action.id && String(r.branchId || '') === String(branchId || '')) : null;
      if (meta) meta.textContent = t('pipe.connectorTargets', { n: targetRecords.length, name: connectorName(action.connector), mode: action.executionMode || 'batch' });
      if (code) code.textContent = connectorConfirmText(action, pending?.scriptPreview);
      openModalById('scriptConfirmModal');
      return;
    }
    if (action.actionType === 'agent') {
      const c = action.agent || {};
      if (meta) meta.textContent = t('pipe.agentTargets', { n: targetRecords.length, engine: aiEngineName(c.engine), dir: c.workDirectory || '-' });
      if (code) code.textContent = `# allowedTools: ${(c.allowedTools || []).join(', ') || '(none)'}\n# maxTurns: ${c.maxTurns ?? 20} · timeout: ${action.timeoutSec ?? 600} s\n\n${c.task || ''}`;
      openModalById('scriptConfirmModal');
      return;
    }
    if (meta) {
      meta.textContent = t('pipe.scriptTargets', {
        n: targetRecords.length,
        engine: action.scriptEngine || 'powershell',
        mode: action.executionMode || 'batch'
      });
    }
    if (code) code.textContent = action.script || '';
    openModalById('scriptConfirmModal');
  }

  async function executeConfirmedScriptAction() {
    const pending = pState.pendingScriptConfirm;
    if (!pending) return;
    closeModal('scriptConfirmModal');
    pState.pendingScriptConfirm = null;
    await executePostActionDirect(pending.action, pending.targetRecords, pending.parentActionId || null, { branchId: pending.branchId || null, approvesPending: pending.approvesPending });
  }

  async function executePostActionDirect(action, targetRecords, parentActionId = null, opts = {}) {
    if (blockForeignRun()) return false;
    try {
      const res = await api('/api/pipelines/post-action', {
        method: 'POST',
        body: JSON.stringify({
          action,
          records: targetRecords,
          mode: state?.mode || 'mock',
          concurrency: pipelineConcurrency(),
          pipelineKey: pState.currentKey || pState.pipeline.id,
          env: pState.pipeline?.env || null,
          runId: pState.currentRunId || null,
          parentActionId,
          branchId: opts.branchId || null,
          approvesPending: !!opts.approvesPending
        })
      });
      if (pState.runResult) {
        const updatedMap = new Map((res.records || []).map(r => [r.recordId, r]));
        pState.runResult.records = pState.runResult.records.map(r => updatedMap.get(r.recordId) || r);
        mergeNewRecordColumns(res.records);
        const toMerge = [res.actionResult, ...(res.childActionResults || [])].filter(Boolean);
        for (const item of toMerge) {
          const existingIdx = (pState.runResult.postActionResults || []).findIndex(p =>
            p.actionId === item.actionId && String(p.branchId || '') === String(item.branchId || ''));
          if (existingIdx >= 0) pState.runResult.postActionResults[existingIdx] = item;
          else pState.runResult.postActionResults = [...(pState.runResult.postActionResults || []), item];
        }
        renderPipelineResultsTable();
        renderPostResults();
        renderPipelineCanvas();
        if (pState.sel?.kind === 'action') renderPostActionsEditor();
      }
      if (!opts.silent) showToast(t('pipe.toastPostOk', { id: action.id, status: res.actionResult.status }));
      window.refreshReviewBadge?.();
      return res.actionResult?.status === 'ok';
    } catch (e) {
      // The review inbox handled this step or its records in the meantime: show the run as it is now.
      if (e.status === 409 && pState.currentRunId) {
        await loadSavedPipelineRun(pState.currentRunId);
        if (!opts.silent) showToast(t('rev.conflict'), true);
        return false;
      }
      if (!opts.silent) showToast(e.message, true);
      return false;
    }
  }

  /* Post-action results as a tree that mirrors the configured chain, so each result shows where it hangs. */
  function postRouteContextHtml(parentAct, act, branch = null) {
    const profileKey = parentAct
      ? parentAct.targetProfileKey
      : branch
        ? (branch.profileKey || '')
        : pState.pipeline.profileKey;
    const prof = getProfileByKey(profileKey);
    const branchPrefix = branch ? `<span class="badge badge-${esc(branch.color || 'info')}">${esc(branch.label || branch.id)}</span> <span class="pipe-post-ctx-sep">›</span> ` : '';
    if (branchSkipsAi(branch) && !parentAct) {
      return `<span class="pipe-post-ctx">${branchPrefix}<span class="badge">${esc(t('pipe.branchSkipBadge'))}</span></span>`;
    }
    const profName = prof?.name || profileKey || (isBranchedPipeline() && !branch ? t('pipe.branchGlobalComplete') : '-');
    if (act.trigger === 'complete') {
      return `<span class="pipe-post-ctx">${branchPrefix}${esc(profName)} <span class="pipe-post-ctx-sep">›</span> <span class="badge badge-purple">${esc(t('pipe.triggerComplete'))}</span></span>`;
    }
    const route = (prof?.routes || []).find(r => (r.id || '').toLowerCase() === (act.routeId || '').toLowerCase());
    return `<span class="pipe-post-ctx">${branchPrefix}${esc(profName)} <span class="pipe-post-ctx-sep">›</span> <span class="badge badge-${esc(route?.color || 'info')}">${esc(route?.label || act.routeId || '-')}</span></span>`;
  }

  function approveButtonHtml(idx, size) {
    return resolvePendingEntry(idx)
      ? `<button class="btn btn-primary ${size}" type="button" onclick="approvePendingPostAction(${idx})">${esc(t('pipe.approveAndRun'))}</button>`
      : `<button class="btn btn-default ${size}" type="button" title="${esc(t('pipe.approveInReviewsTitle'))}" onclick="navigateTo('reviews')">${esc(t('pipe.approveInReviews'))}</button>`;
  }

  function postResultCardHtml(pr, idx, act, parentAct, branch = null) {
    const badgeCls = pr.status === 'ok' ? 'badge-pass' : pr.status === 'pending_approval' ? 'badge-warn' : pr.status === 'skipped' ? '' : 'badge-fail';
    const statusTxt = pr.status === 'pending_approval' ? t('pipe.pendingApproval') : pr.status.toUpperCase();
    const ctx = act
      ? postRouteContextHtml(parentAct, act, branch)
      : `<span class="pipe-post-ctx mono">${pr.branchId ? `[${esc(pr.branchId)}] ` : ''}${esc(pr.trigger)}${pr.routeId ? `=${esc(pr.routeId)}` : ''}</span>`;
    const kind = pr.actionType === 'profile'
      ? `↗ ${esc(getProfileByKey(pr.targetProfileKey || act?.targetProfileKey)?.name || pr.targetProfileKey || act?.targetProfileKey || 'profile')}`
      : pr.actionType === 'script' ? `⚙ ${esc(t('pipe.actScript'))}`
      : pr.actionType === 'llm' ? `✦ ${esc(t('pipe.actLlm'))}${pr.outputField ? ` → ${esc(pr.outputField)}` : ''}`
      : pr.actionType === 'agent' ? `⚑ ${esc(t('pipe.actAgent'))}`
      : pr.actionType === 'connector' ? `⇄ ${esc(act?.connector ? connectorName(act.connector) : t('pipe.actConnector'))}` : esc(pr.actionType);
    const aiMeta = [
      pr.costUsd != null ? `$${Number(pr.costUsd).toFixed(4)}` : '',
      pr.durationMs ? `${(pr.durationMs / 1000).toFixed(1)} s` : ''
    ].filter(Boolean).join(' · ');
    return `
      <div class="pipe-post-result-card ${pr.status === 'pending_approval' ? 'is-pending' : ''}" data-post-result-idx="${idx}">
        <div class="pipe-post-result-head">
          <div class="pipe-post-result-title">
            ${ctx}
            <strong>${esc(pr.description || pr.actionId)}</strong>
            <span class="muted small mono">${kind} · ${esc(t('pipe.recordsCountUnit', { n: pr.targetRecordCount }))}</span>
          </div>
          <div class="panel-head-actions">
            <span class="badge ${badgeCls}">${esc(statusTxt)}</span>
            ${pr.status === 'pending_approval'
              ? approveButtonHtml(idx, 'btn-sm')
              : ''}
          </div>
        </div>
        ${(pr.actionType === 'llm' || pr.actionType === 'agent') && aiMeta ? `<div class="muted small mono">${esc(aiMeta)}</div>` : ''}
        ${pr.workDirectory ? `<div class="pipe-output-path-row muted small mono"><span class="pipe-output-path-text" title="${esc(pr.workDirectory)}">${esc(t('pipe.agentRunDir'))}: ${esc(pr.workDirectory)}</span><span class="pipe-output-path-actions"><button type="button" class="btn btn-default btn-xs" data-path="${esc(pr.workDirectory)}" onclick="openPostOutputPath(this, true)">${esc(t('pipe.revealFolder'))}</button></span></div>` : ''}
        ${renderOutputPathsHtml(pr.outputText || window.postPreviewText(pr))}
        ${pr.outputText || window.postPreviewText(pr) ? `<pre class="code-pre" style="max-height:${pr.outputText ? 320 : 140}px; white-space:pre-wrap;">${esc(pr.outputText || window.postPreviewText(pr))}</pre>` : ''}
        ${pr.errorMessage ? `<div class="small" style="color:var(--danger-fg);">${esc(pr.errorMessage)}</div>` : ''}
        ${['agent', 'llm', 'connector'].includes(pr.actionType) && pr.logs?.length ? `<details class="small"><summary class="muted">${esc(t('pipe.aiLogs'))} (${pr.logs.length})</summary><pre class="code-pre" style="max-height:200px; white-space:pre-wrap;">${esc(pr.logs.join('\n'))}</pre></details>` : ''}
      </div>`;
  }

  function renderPostResults() {
    window.renderUse?.();
    const list = document.getElementById('pipePostResultsList');
    const countEl = document.getElementById('pipePostCount');
    const results = pState.runResult?.postActionResults || [];
    setDrawerCount(countEl, results.length);
    updatePendingApprovalsUi();
    if (!list) return;

    if (!results.length) {
      list.innerHTML = `<div class="muted small" style="padding:18px 0;">${esc(t('pipe.postResultsEmpty'))}</div>`;
      return;
    }

    const prKey = (bid, aid) => `${String(bid || '').toLowerCase()}|${String(aid || '').toLowerCase()}`;
    const byKey = new Map((isForeignRun() ? [] : results).map((pr, idx) => [prKey(pr.branchId, pr.actionId), { pr, idx }]));
    const used = new Set();
    const renderLevel = (actions, parentAct, branch) => (actions || []).map(act => {
      const k = prKey(branch?.id || '', act.id);
      const hit = byKey.get(k);
      const childHtml = renderLevel(act.postActions, act, branch);
      if (!hit && !childHtml) return '';
      if (hit) used.add(hit.idx);
      const card = hit
        ? postResultCardHtml(hit.pr, hit.idx, act, parentAct, branch)
        : `<div class="pipe-post-result-card is-ghost"><div class="pipe-post-result-title">${postRouteContextHtml(parentAct, act, branch)}<strong>${esc(act.description || act.id)}</strong></div></div>`;
      return `<div class="pipe-post-tree-node">${card}${childHtml ? `<div class="pipe-post-tree-children">${childHtml}</div>` : ''}</div>`;
    }).join('');

    let html = '';
    if (isBranchedPipeline()) {
      for (const b of pState.pipeline.branches || []) {
        html += renderLevel(b.postActions, null, b);
      }
    }
    html += renderLevel(pState.pipeline.postActions, null, null);
    // Results whose action is no longer in the configuration (edited since the run) go last, flat.
    html += results.map((pr, idx) => used.has(idx) ? '' : `<div class="pipe-post-tree-node">${postResultCardHtml(pr, idx, null, null, null)}</div>`).join('');
    list.innerHTML = html;
  }

  function updatePendingApprovalsUi() {
    const foreign = isForeignRun();
    // Only the steps that can be approved here; the others point to Reviews on their card.
    const n = listPendingEntries().length;
    const btn = document.getElementById('pipelinePendingBtn');
    const countEl = document.getElementById('pipelinePendingCount');
    if (countEl) countEl.textContent = String(n);
    btn?.classList.toggle('hidden', n === 0);
    const bulkBtn = document.getElementById('pipePostApproveAllBtn');
    const bulkCount = document.getElementById('pipePostApproveAllCount');
    if (bulkCount) bulkCount.textContent = String(n);
    bulkBtn?.classList.toggle('hidden', n === 0);
    const banner = document.getElementById('pipeResultsPendingBanner');
    if (banner) {
      banner.classList.toggle('hidden', n === 0 && !foreign);
      if (foreign) {
        banner.innerHTML = `
          <span class="pipe-pending-banner-msg" title="${esc(foreignRunText())}">⚠ ${esc(foreignRunText())}</span>
          <span class="panel-head-actions">
            <button type="button" class="btn btn-default btn-xs" onclick="navigateTo('reviews')">${esc(t('pipe.approveInReviews'))}</button>
          </span>`;
      } else if (n > 0) {
        banner.innerHTML = `
          <span class="pipe-pending-banner-msg" title="${esc(t('pipe.pendingBannerText', { n }))}">⚠ ${esc(t('pipe.pendingBannerText', { n }))}</span>
          <span class="panel-head-actions">
            <button type="button" class="btn btn-primary btn-xs" onclick="openBulkApproveModal()">${esc(t('pipe.pendingBannerReview'))}</button>
            <button type="button" class="btn btn-default btn-xs" onclick="openPendingApprovals()">${esc(t('pipe.inspOpenPostTab'))}</button>
          </span>`;
      } else {
        banner.innerHTML = '';
      }
    }
  }

  function openPostActionResult(idx) {
    if (idx == null || idx < 0) return;
    switchPipelineSubTab('post');
    requestAnimationFrame(() => {
      const card = document.querySelector(`#pipePostResultsList .pipe-post-result-card[data-post-result-idx="${idx}"]`);
      if (!card) return;
      card.scrollIntoView({ behavior: 'smooth', block: 'center' });
      if (typeof flashElement === 'function') flashElement(card);
    });
  }

  function extractFilePathsFromOutput(text) {
    if (!text) return [];
    const exts = 'xlsx|xls|xlsm|csv|tsv|json|jsonl|md|txt|pdf|docx|pptx|html|htm|zip|xml|log|png|jpg|jpeg|svg';
    const re = new RegExp(`(?:[A-Za-z]:\\\\[^\\r\\n"'<>|*?\\t]+?\\.(?:${exts})|\\/(?:[^\\s"'<>|*?]+\\/)+[^\\s"'<>|*?]+?\\.(?:${exts}))(?=[\\s),。、;]|$)`, 'gi');
    const seen = new Set();
    const out = [];
    let m;
    while ((m = re.exec(text)) !== null) {
      const p = m[0].trim();
      const key = p.toLowerCase();
      if (p && !seen.has(key)) {
        seen.add(key);
        out.push(p);
        if (out.length >= 5) break;
      }
    }
    return out;
  }

  function renderOutputPathsHtml(text) {
    const paths = extractFilePathsFromOutput(text);
    if (!paths.length) return '';
    return `
      <div class="pipe-output-paths">
        <span class="pipe-output-paths-label">${esc(t('pipe.inspOutputPaths'))}</span>
        ${paths.map(p => {
          const base = p.split(/[\\/]/).pop() || p;
          return `<div class="pipe-output-path-row">
            <span class="pipe-output-path-text mono" title="${esc(p)}"><strong>${esc(base)}</strong> <span class="muted">${esc(p)}</span></span>
            <span class="pipe-output-path-actions">
              <button type="button" class="btn btn-default btn-xs" data-path="${esc(p)}" onclick="openPostOutputPath(this, false)">${esc(t('pipe.openFile'))}</button>
              <button type="button" class="btn btn-default btn-xs" data-path="${esc(p)}" onclick="openPostOutputPath(this, true)">${esc(t('pipe.revealFolder'))}</button>
              <button type="button" class="btn btn-default btn-xs" data-path="${esc(p)}" onclick="copyPostOutputPath(this)">${esc(t('pipe.copyPath'))}</button>
            </span>
          </div>`;
        }).join('')}
      </div>`;
  }

  async function openPostOutputPath(btn, reveal = false) {
    const path = btn?.dataset?.path || '';
    if (!path) return;
    try {
      await api('/api/local/open-path', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ path, reveal: !!reveal })
      });
    } catch (e) {
      showToast(e.message, true);
    }
  }

  function copyPostOutputPath(btn) {
    const path = btn?.dataset?.path || '';
    if (!path) return;
    navigator.clipboard?.writeText(path).then(() => {
      showToast(t('pipe.copiedPath'));
    }).catch(() => {});
  }

  function openPendingApprovals() {
    switchPipelineSubTab('post');
    requestAnimationFrame(() => {
      const first = document.querySelector('#pipePostResultsList .pipe-post-result-card.is-pending');
      if (!first) return;
      first.scrollIntoView({ behavior: 'smooth', block: 'center' });
      if (typeof flashElement === 'function') flashElement(first);
    });
  }

  function approvePendingPostAction(idx) {
    const entry = resolvePendingEntry(idx);
    if (!entry) return;
    openScriptConfirmModal(entry.action, entry.targets, entry.parentActionId, entry.branchId, true);
  }

  /* Bulk approval: review every pending post-action in one dialog and run the checked ones in order. */
  function listPendingEntries() {
    const results = pState.runResult?.postActionResults || [];
    const entries = results
      .map((pr, idx) => pr.status === 'pending_approval' ? resolvePendingEntry(idx) : null)
      .filter(Boolean);
    // Configured order (branch actions first, global "on complete" last) so summary steps see the copies done.
    const order = [];
    const walk = list => (list || []).forEach(a => { order.push(a.id); walk(a.postActions); });
    for (const b of pState.pipeline.branches || []) walk(b.postActions);
    walk(pState.pipeline.postActions);
    const rank = e => {
      const i = order.indexOf(e.pr.actionId);
      const isGlobalComplete = !e.branchId && e.action.trigger === 'complete';
      return (isGlobalComplete ? 100000 : 0) + (i < 0 ? 50000 + e.idx : i);
    };
    return entries.sort((a, b) => rank(a) - rank(b));
  }

  function openBulkApproveModal() {
    const entries = listPendingEntries();
    if (!entries.length) return;
    pState.bulkApprove = entries;
    const list = document.getElementById('bulkApproveList');
    if (list) {
      list.innerHTML = entries.map((e, i) => {
        const { pr, action } = e;
        const found = findPipelinePostActionById(pr.actionId);
        const parentAct = found?.parent || null;
        const ctx = action && found
          ? postRouteContextHtml(parentAct, action, found.branch)
          : `<span class="pipe-post-ctx mono">${pr.branchId ? `[${esc(pr.branchId)}] ` : ''}${esc(pr.trigger)}${pr.routeId ? `=${esc(pr.routeId)}` : ''}</span>`;
        const allRecs = pState.runResult?.records || [];
        const idxs = e.targets.map(r => allRecs.indexOf(r)).filter(x => x >= 0);
        const shown = idxs.slice(0, 80);
        const ids = idxs;
        return `
          <label class="bulk-approve-item">
            <input type="checkbox" class="bulk-approve-check" data-bulk-idx="${i}" checked onchange="updateBulkApproveSummary()">
            <div class="bulk-approve-body">
              ${ctx}
              <strong>${esc(pr.description || pr.actionId)}</strong>
              <span class="muted small mono">${action.actionType === 'connector' ? `⇄ ${esc(connectorName(action.connector))} · ${esc(action.executionMode || 'batch')}` : action.actionType === 'agent' ? `⚑ ${esc(aiEngineName(action.agent?.engine))} · ${esc(action.agent?.workDirectory || '-')}` : `${esc(action.scriptEngine || 'powershell')} · ${esc(action.executionMode || 'batch')}`} · ${esc(t('pipe.recordsCountUnit', { n: e.targets.length }))}</span>
              <details class="bulk-approve-details" onclick="event.stopPropagation()">
                <summary class="small">${esc(t('pipe.bulkApproveDetails'))}</summary>
                <div class="bulk-approve-records small mono">${shown.map(ri => `<button type="button" class="bulk-approve-rec" title="${esc(allRecs[ri].execution?.routeLabel || '')}" onclick="event.preventDefault(); openPipelineRecordDetail(${ri}, [${idxs.join(',')}])">${esc(allRecs[ri].source || allRecs[ri].recordId)}</button>`).join('')}${ids.length > shown.length ? `<span class="muted">… +${ids.length - shown.length}</span>` : ''}</div>
                <pre class="code-pre" style="max-height:200px;">${esc(action.actionType === 'connector' ? connectorConfirmText(action, pr.scriptPreview) : action.actionType === 'agent' ? `# allowedTools: ${(action.agent?.allowedTools || []).join(', ')}\n\n${action.agent?.task || ''}` : (action.script || ''))}</pre>
              </details>
            </div>
          </label>`;
      }).join('');
    }
    const all = document.getElementById('bulkApproveToggleAll');
    if (all) all.checked = true;
    updateBulkApproveSummary();
    openModalById('bulkApproveModal');
  }

  function toggleBulkApproveAll(checked) {
    document.querySelectorAll('#bulkApproveList .bulk-approve-check').forEach(cb => { cb.checked = checked; });
    updateBulkApproveSummary();
  }

  function selectedBulkEntries() {
    const entries = pState.bulkApprove || [];
    return [...document.querySelectorAll('#bulkApproveList .bulk-approve-check')]
      .filter(cb => cb.checked)
      .map(cb => entries[Number(cb.dataset.bulkIdx)])
      .filter(Boolean);
  }

  function updateBulkApproveSummary() {
    const total = (pState.bulkApprove || []).length;
    const sel = selectedBulkEntries();
    const records = sel.reduce((n, e) => n + e.targets.length, 0);
    const summary = document.getElementById('bulkApproveSummary');
    if (summary) summary.textContent = t('pipe.bulkApproveSummary', { n: sel.length, total, records });
    const all = document.getElementById('bulkApproveToggleAll');
    if (all) {
      all.checked = sel.length === total;
      all.indeterminate = sel.length > 0 && sel.length < total;
    }
    const btn = document.getElementById('bulkApproveRunBtn');
    if (btn) {
      btn.textContent = t('pipe.bulkApproveRun', { n: sel.length });
      btn.disabled = sel.length === 0;
    }
  }

  async function executeBulkApprove() {
    const sel = selectedBulkEntries();
    if (!sel.length) return;
    closeModal('bulkApproveModal');
    pState.bulkApprove = null;
    let ok = 0;
    let failed = 0;
    for (const e of sel) {
      // Re-resolve targets from the latest records: an earlier step may have updated them.
      const idSet = new Set(e.targets.map(r => r.recordId));
      const targets = (pState.runResult?.records || []).filter(r => idSet.has(r.recordId));
      const success = await executePostActionDirect(e.action, targets, e.parentActionId, { silent: true, branchId: e.branchId || null, approvesPending: true });
      if (success) ok++; else failed++;
    }
    showToast(t('pipe.bulkApproveDone', { ok, failed }), failed > 0);
  }

  /** null when the step cannot be run from here: another pipeline's result, or a step deleted since the run.
      Reviews still has the definition the run used. */
  function resolvePendingEntry(idx) {
    const pr = flowRun()?.postActionResults?.[idx];
    if (!pr) return null;
    const found = findPipelinePostActionById(pr.actionId);
    const action = found?.action;
    if (!action) return null;
    const idSet = new Set(pr.targetRecordIds || []);
    const targets = (pState.runResult?.records || []).filter(r => idSet.has(r.recordId));
    return { idx, pr, action, targets, parentActionId: found?.parent?.id || null, branchId: pr.branchId || found?.branch?.id || null };
  }

  /* Logs */
  function showRunError(message) {
    renderPipelineLogs({ logs: [{ level: 'error', timestamp: new Date().toISOString(), stage: '', message }] });
    switchPipelineSubTab('logs');
  }

  function renderPipelineLogs(result = pState.runResult || pState.previewResult) {
    const list = document.getElementById('pipeLogsList');
    const countEl = document.getElementById('pipeLogCount');
    const logs = result?.logs || [];
    setDrawerCount(countEl, logs.length);
    if (!list) return;
    if (!logs.length) {
      list.innerHTML = `<div class="muted small" style="padding:12px;">-</div>`;
      return;
    }
    list.innerHTML = logs.map(l => {
      const cls = l.level === 'error' ? 'pipe-log-error' : l.level === 'warn' ? 'pipe-log-warn' : '';
      return `<div class="pipe-log-row ${cls}">
        <span class="muted">${esc(formatShortTime(l.timestamp))}</span>
        <span>${esc((l.level || 'info').toUpperCase())}</span>
        <span class="muted">${esc(l.stage)}</span>
        <span>${esc(l.message)}</span>
      </div>`;
    }).join('');
  }

  /* Pipeline Flow Diagram (SVG) */
  /* ===== Studio: vertical canvas + inspector + drawer (Phase 2 / 3) ===== */

  const LANE_COLOR = {
    danger: 'var(--danger-fg)',
    warn: 'var(--warn-fg)',
    success: 'var(--success-fg)',
    info: 'var(--accent-fg)',
    purple: 'var(--purple-fg)'
  };

  function parentPathOf(path) {
    const s = String(path || '');
    const i = s.lastIndexOf('.');
    return i < 0 ? '' : s.slice(0, i);
  }

  function pathDepth(path) {
    if (path === '' || path == null) return 0;
    const parsed = parseBranchPath(path);
    if (parsed) return parsed.rest ? parsed.rest.split('.').length : 0;
    return String(path).split('.').length;
  }

  function profileKeyForParent(parentPath) {
    if (!parentPath) return pState.pipeline.profileKey || '';
    if (isBranchNodePath(parentPath)) return getBranchByPath(parentPath)?.profileKey || '';
    return getActionByPath(parentPath)?.targetProfileKey || '';
  }

  function profileDisplayName(key) {
    if (!key) return '';
    return getProfileByKey(key)?.name
      || getAllProfileItems().find(it => it.key === key)?.name
      || key.split('/').pop();
  }

  function ancestorProfilesOf(path) {
    const set = new Set();
    const parsed = parseBranchPath(path);
    if (parsed) {
      const b = getBranchByPath(path);
      if (b?.profileKey) set.add(b.profileKey);
      const segs = parsed.rest ? parsed.rest.split('.').filter(Boolean) : [];
      for (let i = 1; i <= segs.length; i++) {
        const a = getActionByPath(`b${parsed.branchIdx}.${segs.slice(0, i).join('.')}`);
        if (a?.actionType === 'profile' && a.targetProfileKey) set.add(a.targetProfileKey);
      }
      return set;
    }
    if (pState.pipeline.profileKey) set.add(pState.pipeline.profileKey);
    const segs = String(path || '').split('.').filter(s => s !== '');
    for (let i = 1; i <= segs.length; i++) {
      const a = getActionByPath(segs.slice(0, i).join('.'));
      if (a?.actionType === 'profile' && a.targetProfileKey) set.add(a.targetProfileKey);
    }
    return set;
  }

  function findActionPathById(actionId) {
    let found = '';
    const walk = (list, prefix) => {
      (list || []).forEach((a, i) => {
        if (found) return;
        const p = prefix ? `${prefix}.${i}` : String(i);
        if (a.id === actionId) { found = p; return; }
        walk(a.postActions, p);
      });
    };
    if (isBranchedPipeline()) {
      (pState.pipeline.branches || []).forEach((b, bi) => {
        if (!found) walk(b.postActions, `b${bi}`);
      });
    }
    if (!found) walk(pState.pipeline.postActions, '');
    return found;
  }

  function countProfileUses() {
    const uses = new Map();
    const add = k => { if (k) uses.set(k, (uses.get(k) || 0) + 1); };
    const walk = list => (list || []).forEach(a => {
      if (a.enabled !== false && a.actionType === 'profile') add(a.targetProfileKey);
      walk(a.postActions);
    });
    if (isBranchedPipeline()) {
      (pState.pipeline.branches || []).forEach(b => {
        if (b.enabled !== false && b.profileKey) add(b.profileKey);
        walk(b.postActions);
      });
    } else {
      add(pState.pipeline.profileKey);
    }
    walk(pState.pipeline.postActions);
    return uses;
  }

  function lowerCountMap(obj) {
    const m = new Map();
    for (const [k, v] of Object.entries(obj || {})) m.set(String(k).toLowerCase(), v);
    return m;
  }

  /** Route counts for the fan under parentPath ('' = the pipeline's own profile, 'b0' = branch 0). */
  function routeCountsFor(parentPath) {
    const run = flowRun();
    if (!run) return null;
    if (!parentPath) return lowerCountMap(run.routeCounts);
    if (isBranchNodePath(parentPath)) {
      const branch = getBranchByPath(parentPath);
      if (!branch) return null;
      const summary = (run.branchSummaries || []).find(s => (s.branchId || '').toLowerCase() === (branch.id || '').toLowerCase());
      if (summary?.routeCounts) return lowerCountMap(summary.routeCounts);
      const m = new Map();
      for (const r of run.records || []) {
        if ((r.branchId || '').toLowerCase() !== (branch.id || '').toLowerCase()) continue;
        const rid = (r.execution?.route || '').toLowerCase();
        if (rid) m.set(rid, (m.get(rid) || 0) + 1);
      }
      return m;
    }
    const act = getActionByPath(parentPath);
    if (!act) return null;
    const m = new Map();
    for (const r of run.records || []) {
      const c = (r.chainedResults || []).find(x => x.actionId === act.id);
      const rid = (c?.execution?.route || '').toLowerCase();
      if (rid) m.set(rid, (m.get(rid) || 0) + 1);
    }
    return m;
  }

  function branchRecordCountFor(branchId) {
    if (!branchId) return null;
    const idLow = branchId.toLowerCase();
    const run = flowRun();
    if (run?.hasBranches) {
      const s = (run.branchSummaries || []).find(x => (x.branchId || '').toLowerCase() === idLow);
      if (s) return s.recordCount || 0;
      return (run.records || []).filter(r => (r.branchId || '').toLowerCase() === idLow).length;
    }
    const pre = pState.previewResult;
    if (pre?.success && (pre.records || []).length) {
      return pre.records.filter(r => (r.branchId || '').toLowerCase() === idLow).length;
    }
    return null;
  }

  // The server's preview for a held step is English (CLI, MCP and saved runs read it), so the screen words its own.
  window.postPreviewText = pr => {
    if (pr.status !== 'pending_approval') return pr.outputPreview || '';
    const n = pr.targetRecordCount ?? pr.targetRecordIds?.length;
    return n == null ? t('pipe.pendingPreviewNoCount') : t('pipe.pendingPreview', { n });
  };

  function postResultEntryFor(actionId, branchId = null) {
    const list = flowRun()?.postActionResults || [];
    for (let i = list.length - 1; i >= 0; i--) {
      if (list[i].actionId === actionId && (branchId == null || String(list[i].branchId || '').toLowerCase() === String(branchId || '').toLowerCase())) {
        return { pr: list[i], idx: i };
      }
    }
    return null;
  }

  function postResultFor(actionId, branchId = null) {
    return postResultEntryFor(actionId, branchId)?.pr || null;
  }

  function isCanvasBranchOpen(act, path) {
    const id = ensureActionId(act, path);
    if (pState.canvasOpen.has(id)) return true;
    if (pState.canvasClosed.has(id)) return false;
    if (pState.canvasDetail) return true;
    // Rule B: the first level of chaining is open, deeper branches start closed.
    return pathDepth(path) - pathDepth(pState.canvasRoot) <= 1;
  }

  function togglePipelineCanvasBranch(path) {
    const act = getActionByPath(path);
    if (!act) return;
    const id = ensureActionId(act, path);
    const open = isCanvasBranchOpen(act, path);
    pState.canvasOpen.delete(id);
    pState.canvasClosed.delete(id);
    (open ? pState.canvasClosed : pState.canvasOpen).add(id);
    renderPipelineCanvas();
  }

  function enterPipelineCanvas(path) {
    const act = path ? getActionByPath(path) : null;
    if (path && (!act || act.actionType !== 'profile' || !act.targetProfileKey)) return;
    pState.canvasRoot = path || '';
    pState.centerPending = true;
    if (path) {
      ensurePipelineProfilesLoaded();
      selectPipelineNode('action', path);
    } else {
      renderPipelineCanvas();
    }
  }

  /* ---------- selection ---------- */

  function selKey(sel) {
    if (!sel) return '';
    if (sel.kind === 'step') return `step:${sel.step}`;
    if (sel.kind === 'branch') return `branch:${sel.path}`;
    if (sel.kind === 'action') return `action:${sel.path}`;
    if (sel.kind === 'route') return `route:${sel.parentPath}|${(sel.routeId || '').toLowerCase()}`;
    if (sel.kind === 'complete') return `complete:${sel.parentPath}`;
    return '';
  }

  function selectPipelineNode(kind, a = '', b = '') {
    pState.userPicked = true;
    if (kind === 'step') pState.sel = { kind, step: a || 'decision' };
    else if (kind === 'branch') pState.sel = { kind, path: String(a) };
    else if (kind === 'action') pState.sel = { kind, path: String(a) };
    else if (kind === 'route') pState.sel = { kind, parentPath: String(a || ''), routeId: b || '' };
    else if (kind === 'complete') pState.sel = { kind, parentPath: String(a || '') };
    if (pState.fullscreen) setPipelineFullscreen(false);
    applyPipelineSelection();
  }

  function validateSelection() {
    const sel = pState.sel;
    if (!sel) { pState.sel = { kind: 'step', step: 'decision' }; return; }
    if (sel.kind === 'branch' && !getBranchByPath(sel.path)) {
      pState.sel = { kind: 'step', step: 'decision' };
    } else if (sel.kind === 'action' && !getActionByPath(sel.path)) {
      pState.sel = { kind: 'step', step: isBranchedPipeline() ? 'decision' : 'post' };
    } else if ((sel.kind === 'route' || sel.kind === 'complete') && sel.parentPath) {
      if (isBranchNodePath(sel.parentPath)) {
        if (!getBranchByPath(sel.parentPath)) pState.sel = { kind: 'step', step: 'decision' };
      } else if (!getActionByPath(sel.parentPath)) {
        pState.sel = { kind: 'step', step: 'post' };
      }
    }
  }

  function applyPipelineSelection() {
    validateSelection();
    const sel = pState.sel;
    const stepOf = sel.kind === 'step' ? sel.step : 'post';
    markChoice('.pipe-focus-steps button', 'stepNav', stepOf);
    document.querySelectorAll('#pipeSubPanel-setup .pipe-acc-card').forEach(c => {
      c.classList.toggle('is-insp-active', c.dataset.accStep === stepOf);
    });
    renderStep3DecisionUi();
    renderInspectorHead();
    renderPostActionsEditor();
    renderPipelineCanvas();
    const node = document.querySelector(`#pipeCanvas [data-node="${CSS.escape(selKey(sel))}"]`);
    node?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    const insp = document.getElementById('pipeInspector');
    insp?.scrollTo?.({ top: 0 });
    // When the layout is stacked (narrow window), the inspector sits below the canvas: bring it into view.
    if (insp && pState.view === 'canvas' && pState.userPicked && window.matchMedia('(max-width: 1100px)').matches) {
      insp.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
    pState.userPicked = false;
  }

  function renderInspectorHead() {
    const head = document.getElementById('pipeInspHead');
    if (!head) return;
    const sel = pState.sel || { kind: 'step', step: 'decision' };
    let kicker = '';
    let title = '';
    let ctx = '';
    if (sel.kind === 'step') {
      const map = {
        input: ['STEP 1', t('pipe.inputHeading')],
        preprocess: ['STEP 2', t('pipe.step2Title')],
        decision: ['STEP 3', isBranchedPipeline() ? t('pipe.modeBranched') : t('pipe.step3Title')],
        post: ['STEP 4', t('pipe.step4Title')]
      };
      [kicker, title] = map[sel.step] || map.decision;
    } else if (sel.kind === 'branch') {
      const b = getBranchByPath(sel.path);
      const parsed = parseBranchPath(sel.path);
      const idxLabel = b?.condition?.isDefault ? t('pipe.branchDefaultBadge') : t('pipe.branchOrder', { n: (parsed?.branchIdx ?? 0) + 1 });
      kicker = `${t('pipe.inspBranch')} · ${idxLabel}`;
      title = b ? (b.label || b.id || '-') : '';
      const condSum = b ? formatBranchConditionSummary(b.condition) : '';
      const dest = b ? branchDestText(b) : '';
      ctx = `<span class="pipe-post-ctx"><code>${esc(condSum)}</code> <span class="pipe-post-ctx-sep">→</span> ${esc(dest)}</span>`;
    } else if (sel.kind === 'action') {
      const act = getActionByPath(sel.path);
      kicker = t('pipe.inspAction');
      title = act ? (act.description || nodeTitleFor(act)) : '';
      ctx = act ? inspectorContextHtml(parentPathOf(sel.path), act) : '';
    } else if (sel.kind === 'route') {
      const prof = getProfileByKey(profileKeyForParent(sel.parentPath));
      const r = (prof?.routes || []).find(x => x.id.toLowerCase() === sel.routeId.toLowerCase());
      kicker = t('pipe.inspRoute');
      title = r?.label || sel.routeId || t('pipe.triggerRoute');
      const b = isBranchNodePath(sel.parentPath) ? getBranchByPath(sel.parentPath) : null;
      const bCrumb = b ? `<button type="button" class="btn-link small" onclick="selectPipelineNode('branch', '${jsAttr(esc(sel.parentPath))}')">${esc(b.label || b.id)}</button> <span class="pipe-post-ctx-sep">›</span> ` : '';
      ctx = `<span class="pipe-post-ctx">${bCrumb}${esc(profileDisplayName(profileKeyForParent(sel.parentPath)) || '-')}</span>`;
    } else if (sel.kind === 'complete') {
      kicker = t('pipe.inspRoute');
      const b = isBranchNodePath(sel.parentPath) ? getBranchByPath(sel.parentPath) : null;
      title = branchSkipsAi(b) ? t('pipe.branchSkipLane') : (!sel.parentPath && isBranchedPipeline() ? t('pipe.branchGlobalComplete') : t('pipe.laneCompleteTitle'));
      const bCrumb = b ? `<button type="button" class="btn-link small" onclick="selectPipelineNode('branch', '${jsAttr(esc(sel.parentPath))}')">${esc(b.label || b.id)}</button>` : esc(isBranchedPipeline() ? t('pipe.modeBranched') : (profileDisplayName(profileKeyForParent(sel.parentPath)) || '-'));
      ctx = `<span class="pipe-post-ctx">${bCrumb}</span>`;
    }
    head.innerHTML = `
      <span class="pipe-insp-kicker">${esc(kicker)}</span>
      <h2 class="pipe-insp-title">${esc(title)}</h2>
      ${ctx ? `<div class="pipe-insp-ctx">${ctx}</div>` : ''}`;
  }

  function inspectorContextHtml(parentPath, act) {
    const parsed = parseBranchPath(parentPath);
    const branch = parsed ? getBranchByPath(parentPath) : null;
    const parentAct = (parentPath && !isBranchNodePath(parentPath)) ? getActionByPath(parentPath) : null;
    const crumbs = [];
    if (branch) {
      const bp = `b${parsed.branchIdx}`;
      crumbs.push(`<button type="button" class="btn-link small" onclick="selectPipelineNode('branch', '${bp}')">${esc(branch.label || branch.id)}</button>`);
      const restSegs = parsed.rest ? parsed.rest.split('.').filter(Boolean) : [];
      for (let i = 1; i <= restSegs.length; i++) {
        const a = getActionByPath(`b${parsed.branchIdx}.${restSegs.slice(0, i).join('.')}`);
        if (a) crumbs.push(esc(profileDisplayName(a.targetProfileKey)));
      }
    } else {
      const segs = String(parentPath || '').split('.').filter(s => s !== '');
      crumbs.push(esc(isBranchedPipeline() ? t('pipe.branchGlobalComplete') : (profileDisplayName(pState.pipeline.profileKey) || '-')));
      for (let i = 1; i <= segs.length; i++) {
        const a = getActionByPath(segs.slice(0, i).join('.'));
        if (a) crumbs.push(esc(profileDisplayName(a.targetProfileKey)));
      }
    }
    const last = postRouteContextHtml(parentAct, act, branch);
    return crumbs.length > 1
      ? `<span class="pipe-post-ctx">${crumbs.slice(0, -1).join(' <span class="pipe-post-ctx-sep">›</span> ')} <span class="pipe-post-ctx-sep">›</span></span> ${last}`
      : last;
  }

  function nodeTitleFor(act) {
    if (!act) return '';
    if (act.actionType === 'profile') {
      return `↗ ${profileDisplayName(act.targetProfileKey) || t('pipe.cvPickProfile')}`;
    }
    if (act.actionType === 'script') {
      const eng = act.scriptEngine === 'python' ? 'Python' : act.scriptEngine === 'pwsh' ? 'pwsh' : 'PowerShell';
      return `⚙ ${eng}`;
    }
    if (act.actionType === 'llm') return `✦ ${t('pipe.actLlm')} · ${aiEngineName(act.llm?.engine)}`;
    if (act.actionType === 'agent') return `⚑ ${t('pipe.actAgent')} · ${aiEngineName(act.agent?.engine)}`;
    if (act.actionType === 'connector') return `⇄ ${connectorName(act.connector)}`;
    return `• ${t('pipe.actNone')}`;
  }

  /* ---------- Step 3: conditional branches (no AI) ---------- */

  const NUMERIC_BRANCH_OPS = new Set(['gte', 'gt', 'lte', 'lt']);

  /* Mirrors RouteEvaluator.MatchesInput: a missing operator is eq with a stringValue, otherwise gte. */
  function branchLeafOperator(leaf) {
    return String(leaf?.operator || (leaf?.stringValue != null ? 'eq' : 'gte')).toLowerCase();
  }

  function isNestedBranchCond(c) {
    return !!(c && ((Array.isArray(c.all) && c.all.length) || (Array.isArray(c.any) && c.any.length)));
  }

  function isNumericBranchOp(op) {
    return NUMERIC_BRANCH_OPS.has(String(op || '').toLowerCase());
  }

  /**
   * What a branch condition can read: the fields of a record, then its JSON input.
   * After a preprocessing test or a run these are the real ones; before that, what the definitions say.
   */
  function branchInputOptions() {
    const p = pState.pipeline;
    const run = pState.previewResult || pState.runResult;
    const records = (run?.records || []).slice(0, 50);
    const later = new Set(run === pState.runResult ? aiProducedFields() : []); // written after the branches
    const samples = records.map(r => Object.fromEntries(Object.entries(r.fields || {}).filter(([k]) => !later.has(k))));
    // An input that a branch wrote with its own template did not exist when the branches were decided.
    const rewritten = new Set((p.branches || []).filter(b => b.contextTemplate || b.contextKind).map(b => b.id));
    for (const r of records) {
      if (r.contextKind !== 'json' || rewritten.has(r.branchId)) continue;
      try { samples.push(JSON.parse(r.contextText)); } catch { /* cut short */ }
    }
    const llm = p.preprocess?.llm;
    const schemas = [llm?.enabled && llm.outputSchema, ...(p.branches || []).map(b =>  getProfileByKey(b.profileKey)?.inputSchema)];
    const options = collectInputItems({ schemas, samples, dotted: true });
    if (records.length) {
      options.items = options.items.filter(x => x.seen);
    } else {
      const known = new Set(options.items.flatMap(x => x.path.split('.')));
      for (const f of inferUpstreamRecordFields().fields) {
        if (!known.has(f) && !aiProducedFields().includes(f)) options.items.push({ path: f, group: '', types: [], values: [], description: '' });
      }
      options.items.sort((a, b) => !!a.group - !!b.group);
      options.foot = t('pipe.branchFieldsGuessed');
      options.guess = true;
    }
    for (const [path, type] of [['_source', 'string'], ['_recordId', 'string'], ['_index', 'number']]) {
      if (!findInputItem(options, path)) options.items.push({ path, group: '', types: [type], values: [], description: t(`pipe.branchField.${path}`) });
    }
    return options;
  }

  const branchLeafAt = (idx, itemIdx) => {
    const cond = pState.pipeline.branches[idx].condition;
    const mode = branchCondModeOf(cond);
    return mode === 'single' ? cond : cond[mode][itemIdx];
  };

  pickSources.branch = {
    items: () => branchInputOptions(),
    pick(input, item) {
      const { branch, term } = input.dataset;
      const scope = input.closest('#pipeInspector') ? '#pipeInspector ' : '';
      updatePipelineBranchCondLeaf(Number(branch), Number(term), 'input', item.path);
      const leaf = branchLeafAt(Number(branch), Number(term));
      fitInputComparison(leaf, item);
      renderStep3DecisionUi();
      renderPostActionsEditor();
      renderPipelineCanvas();
      updatePipelineDirtyUi();
      focusAfterPick(document.querySelector(`${scope}[data-pick="branch"][data-branch="${branch}"][data-term="${term}"]`), '.pipe-cond-row', leaf);
    }
  };

  function branchValueHtml(branchIdx, itemIdx, leaf, options) {
    const op = branchLeafOperator(leaf);
    const handler = `updatePipelineBranchCondLeaf(${branchIdx}, ${itemIdx}, 'rawValue', this.value)`;
    const value = String((isNumericBranchOp(op) ? leaf?.value : leaf?.stringValue ?? leaf?.value) ?? '');
    if (isNumericBranchOp(op)) return `<input class="input input-sm mono" data-compare-value type="number" step="any" value="${esc(value)}" placeholder="0" oninput="${handler}" />`;
    return inputValueHtml(findInputItem(options, leaf?.input), value, 'input input-sm mono', handler, ['eq', 'neq'].includes(op));
  }

  const branchNoteHtml = (leaf, options) => inputNoteHtml(options, leaf?.input, options.guess ? '' : t('pipe.branchFieldUnseen'));

  function formatLeafConditionSummary(c) {
    if (!c) return t('pipe.branchCondEmpty');
    if (c.isDefault) return t('pipe.branchDefaultBadge');
    const path = (c.input || '').trim();
    if (!path) return t('pipe.branchCondEmpty');
    const op = (c.operator || (c.stringValue != null ? 'eq' : 'gte')).toLowerCase();
    const sym = { eq: '=', neq: '≠', contains: '∋', not_contains: '∌', gte: '>=', gt: '>', lte: '<=', lt: '<' }[op] || op;
    const val = c.stringValue != null ? `"${c.stringValue}"` : (c.value != null ? String(c.value) : '');
    return `${path} ${sym} ${val}`;
  }

  function formatBranchConditionSummary(cond) {
    if (!cond) return t('pipe.branchCondEmpty');
    if (cond.isDefault) return t('pipe.branchDefaultLabel');
    if (Array.isArray(cond.all) && cond.all.length) {
      if (cond.all.length === 1) return formatLeafConditionSummary(cond.all[0]);
      return `AND (${cond.all.length}): ${cond.all.slice(0, 2).map(formatLeafConditionSummary).join(' & ')}${cond.all.length > 2 ? ' …' : ''}`;
    }
    if (Array.isArray(cond.any) && cond.any.length) {
      if (cond.any.length === 1) return formatLeafConditionSummary(cond.any[0]);
      return `OR (${cond.any.length}): ${cond.any.slice(0, 2).map(formatLeafConditionSummary).join(' | ')}${cond.any.length > 2 ? ' …' : ''}`;
    }
    return formatLeafConditionSummary(cond);
  }

  function branchCondModeOf(cond) {
    if (!cond) return 'single';
    if (cond.isDefault) return 'default';
    if (Array.isArray(cond.all) && cond.all.length) return 'all';
    if (Array.isArray(cond.any) && cond.any.length) return 'any';
    return 'single';
  }

  function makeUniqueBranchId(base) {
    const existing = new Set((pState.pipeline.branches || []).map(b => (b.id || '').toLowerCase()));
    if (!existing.has(base.toLowerCase())) return base;
    for (let i = 2; i < 1000; i++) {
      const cand = `${base}-${i}`;
      if (!existing.has(cand.toLowerCase())) return cand;
    }
    return `${base}-${Date.now().toString(36)}`;
  }

  function setPipelineDecisionMode(mode) {
    const p = pState.pipeline;
    if (mode === 'branched') {
      if (!isBranchedPipeline(p)) {
        const routeActs = (p.postActions || []).filter(a => (a.trigger || 'route') === 'route');
        const completeActs = (p.postActions || []).filter(a => a.trigger === 'complete');
        p.branches = [
          {
            id: 'default',
            label: t('pipe.branchDefaultLabel'),
            color: 'info',
            enabled: true,
            condition: { isDefault: true },
            profileKey: p.profileKey || null,
            ...(p.profileKey ? {} : { needsProfile: true }),
            postActions: routeActs
          }
        ];
        p.postActions = completeActs;
        pState.sel = { kind: 'step', step: 'decision' };
      }
    } else {
      if (isBranchedPipeline(p)) {
        const firstAi = (p.branches || []).find(b => b.profileKey) || p.branches[0];
        if (p.branches.length > 1 && !confirm(t('pipe.branchConfirmSingle'))) return;
        p.profileKey = firstAi?.profileKey || p.profileKey || '';
        const mergedActs = [...(firstAi?.postActions || []), ...(p.postActions || []).filter(a => a.trigger === 'complete')];
        delete p.branches;
        p.postActions = mergedActs;
        pState.resultBranchFilter = '';
        pState.sel = { kind: 'step', step: 'decision' };
      }
    }
    pState.previewBranchesStale = true;
    refreshProfileSelects();
    applyPipelineSelection();
    updateStepSummaries();
    updatePipelineDirtyUi();
    ensurePipelineProfilesLoaded();
  }

  function addPipelineBranch(skipAi = false) {
    const p = pState.pipeline;
    p.branches = p.branches || [];
    const n = p.branches.length + 1;
    const isDefaultPos = p.branches.findIndex(b => b.condition?.isDefault);
    const id = makeUniqueBranchId(skipAi ? 'direct-skip' : `branch-${n}`);
    const newBranch = {
      id,
      label: skipAi ? t('pipe.branchNewSkipLabel') : t('pipe.branchNewLabel', { n }),
      color: skipAi ? 'success' : (['info', 'warn', 'purple', 'danger'][p.branches.length % 4]),
      enabled: true,
      condition: { input: '', operator: 'eq', stringValue: '' },
      profileKey: null,
      ...(skipAi ? {} : { needsProfile: true }),
      postActions: []
    };
    let insertAt;
    if (isDefaultPos >= 0) {
      p.branches.splice(isDefaultPos, 0, newBranch);
      insertAt = isDefaultPos;
    } else {
      p.branches.push(newBranch);
      insertAt = p.branches.length - 1;
    }
    pState.previewBranchesStale = true;
    pState.sel = { kind: 'branch', path: `b${insertAt}` };
    applyPipelineSelection();
    updateStepSummaries();
    updatePipelineDirtyUi();
  }

  function removePipelineBranch(idx) {
    const p = pState.pipeline;
    if (!Array.isArray(p.branches) || idx < 0 || idx >= p.branches.length) return;
    p.branches.splice(idx, 1);
    if (p.branches.length === 0) {
      delete p.branches;
    }
    if (pState.canvasRoot) {
      const parsedRoot = parseBranchPath(pState.canvasRoot);
      if (parsedRoot && parsedRoot.branchIdx === idx) pState.canvasRoot = '';
      else if (parsedRoot && parsedRoot.branchIdx > idx) {
        const bi = parsedRoot.branchIdx - 1;
        pState.canvasRoot = parsedRoot.rest ? `b${bi}.${parsedRoot.rest}` : `b${bi}`;
      }
    }
    pState.previewBranchesStale = true;
    pState.sel = { kind: 'step', step: 'decision' };
    pState.trail = null;
    applyPipelineSelection();
    updateStepSummaries();
    updatePipelineDirtyUi();
  }

  function movePipelineBranch(idx, delta) {
    const branches = pState.pipeline.branches;
    if (!Array.isArray(branches)) return;
    const next = idx + delta;
    if (!canMoveBranch(idx, delta)) return;
    const [item] = branches.splice(idx, 1);
    branches.splice(next, 0, item);
    const swapPath = p => {
      const parsed = parseBranchPath(p);
      if (!parsed) return p;
      const newBi = parsed.branchIdx === idx ? next : parsed.branchIdx === next ? idx : parsed.branchIdx;
      return parsed.rest ? `b${newBi}.${parsed.rest}` : `b${newBi}`;
    };
    if (pState.sel?.path) pState.sel = { ...pState.sel, path: swapPath(pState.sel.path) };
    if (pState.sel?.parentPath) pState.sel = { ...pState.sel, parentPath: swapPath(pState.sel.parentPath) };
    if (pState.canvasRoot) pState.canvasRoot = swapPath(pState.canvasRoot);
    pState.previewBranchesStale = true;
    applyPipelineSelection();
    updatePipelineDirtyUi();
  }

  function updatePipelineBranchField(idx, field, val) {
    const b = pState.pipeline.branches?.[idx];
    if (!b) return;
    if (field === 'note') {
      if (String(val || '').trim()) b.note = val;
      else delete b.note;
    } else if (field === 'contextKind' || field === 'contextTemplate') {
      if (String(val || '').trim()) b[field] = val;
      else delete b[field];
    } else if (field === 'profileKey') {
      b.profileKey = val || null;
      if (val) delete b.needsProfile;
      else b.needsProfile = true;
      if (val) ensurePipelineProfilesLoaded();
    } else {
      b[field] = val;
    }
    if (field === 'label' || field === 'id' || field === 'color' || field === 'enabled' || field === 'profileKey') {
      renderInspectorHead();
      const typing = (field === 'label' || field === 'id') && document.activeElement instanceof HTMLInputElement;
      const boxEl = document.getElementById('pipeBranchesBox');
      if (typing && boxEl && boxEl.contains(document.activeElement)) {
        // The focused input lives inside the list box (outline view): rebuilding it would drop focus after one character,
        // so patch only the dependent label in place.
        const item = boxEl.querySelectorAll('.pipe-branch-list > .pipe-branch-item')[idx];
        const badge = item?.querySelector('.pipe-branch-item-head .badge[class*="badge-"]');
        if (badge) badge.textContent = b.label || b.id || '-';
      } else {
        renderStep3DecisionUi();
      }
      if (field === 'profileKey' || field === 'color' || field === 'enabled') renderPostActionsEditor();
    }
    pState.previewBranchesStale = true;
    renderPipelineCanvas();
    updateStepSummaries();
    updatePipelineDirtyUi();
  }

  function setPipelineBranchTargetMode(idx, mode) {
    const b = pState.pipeline.branches?.[idx];
    if (!b) return;
    if (mode === 'skip') {
      b.profileKey = null;
      delete b.needsProfile;
      (b.postActions || []).forEach(a => {
        if ((a.trigger || 'route') === 'route') {
          a.trigger = 'complete';
          a.routeId = '';
        }
      });
    } else {
      if (!b.profileKey) b.needsProfile = true;
    }
    pState.previewBranchesStale = true;
    applyPipelineSelection();
    updateStepSummaries();
    updatePipelineDirtyUi();
  }

  function setPipelineBranchCondMode(idx, mode) {
    const b = pState.pipeline.branches?.[idx];
    if (!b) return;
    const prev = b.condition || {};
    const existingLeaf = () => {
      if (prev.input) return { input: prev.input, operator: branchLeafOperator(prev), ...(prev.value != null ? { value: prev.value } : { stringValue: prev.stringValue ?? '' }) };
      const firstChild = (prev.all || prev.any || [])[0];
      if (firstChild?.input) return cloneJson(firstChild);
      return { input: '', operator: 'eq', stringValue: '' };
    };
    if (mode === 'default') {
      b.condition = { isDefault: true };
    } else if (mode === 'single') {
      b.condition = existingLeaf();
    } else if (mode === 'all' || mode === 'any') {
      const items = Array.isArray(prev.all) && prev.all.length ? cloneJson(prev.all)
        : Array.isArray(prev.any) && prev.any.length ? cloneJson(prev.any)
          : [existingLeaf(), { input: '', operator: 'eq', stringValue: '' }];
      b.condition = mode === 'all' ? { all: items } : { any: items };
    }
    pState.pipeline.branches = defaultBranchesLast(pState.pipeline.branches);
    const moved = pState.pipeline.branches.indexOf(b);
    if (moved !== idx) {
      pState.sel = { kind: 'branch', path: `b${moved}` };
      pState.canvasRoot = '';
    }
    pState.previewBranchesStale = true;
    applyPipelineSelection();
    updatePipelineDirtyUi();
  }

  function updatePipelineBranchCondLeaf(idx, itemIdx, field, val) {
    const b = pState.pipeline.branches?.[idx];
    if (!b) return;
    b.condition = b.condition || { input: '', operator: 'eq', stringValue: '' };
    const mode = branchCondModeOf(b.condition);
    let leaf;
    if (mode === 'all') {
      b.condition.all = b.condition.all || [];
      leaf = b.condition.all[itemIdx];
    } else if (mode === 'any') {
      b.condition.any = b.condition.any || [];
      leaf = b.condition.any[itemIdx];
    } else {
      leaf = b.condition;
    }
    if (!leaf || isNestedBranchCond(leaf)) return;
    if (!leaf.operator) leaf.operator = branchLeafOperator(leaf);

    if (field === 'input') {
      leaf.input = val;
      const options = branchInputOptions();
      document.querySelectorAll(`[data-pick="branch"][data-branch="${idx}"][data-term="${itemIdx}"]`).forEach(el => {
        const row = el.closest('.pipe-cond-row');
        row.querySelector('.pick-value').innerHTML = branchValueHtml(idx, itemIdx, leaf, options);
        row.querySelector('.pick-note').innerHTML = branchNoteHtml(leaf, options);
      });
    } else if (field === 'operator') {
      const prevVal = leaf.stringValue != null ? leaf.stringValue : (leaf.value != null ? String(leaf.value) : '');
      leaf.operator = val;
      if (isNumericBranchOp(val)) {
        delete leaf.stringValue;
        const num = Number(prevVal);
        leaf.value = prevVal !== '' && Number.isFinite(num) ? num : 0;
      } else {
        delete leaf.value;
        leaf.stringValue = prevVal;
      }
      renderPostActionsEditor();
    } else if (field === 'rawValue') {
      if (isNumericBranchOp(leaf.operator)) {
        delete leaf.stringValue;
        const num = Number(val);
        leaf.value = val !== '' && Number.isFinite(num) ? num : 0;
      } else {
        delete leaf.value;
        leaf.stringValue = val;
      }
    }
    pState.previewBranchesStale = true;
    renderInspectorHead();
    if (pState.view !== 'outline') renderStep3DecisionUi();
    renderPipelineCanvas();
    updatePipelineDirtyUi();
  }

  function addPipelineBranchCondItem(idx) {
    const b = pState.pipeline.branches?.[idx];
    if (!b?.condition) return;
    const mode = branchCondModeOf(b.condition);
    const list = mode === 'all' ? b.condition.all : mode === 'any' ? b.condition.any : null;
    if (!list) return;
    list.push({ input: '', operator: 'eq', stringValue: '' });
    pState.previewBranchesStale = true;
    renderStep3DecisionUi();
    renderPostActionsEditor();
    renderPipelineCanvas();
    updatePipelineDirtyUi();
  }

  function removePipelineBranchCondItem(idx, itemIdx) {
    const b = pState.pipeline.branches?.[idx];
    if (!b?.condition) return;
    const mode = branchCondModeOf(b.condition);
    const list = mode === 'all' ? b.condition.all : mode === 'any' ? b.condition.any : null;
    if (!list || list.length <= 1) return;
    list.splice(itemIdx, 1);
    pState.previewBranchesStale = true;
    renderStep3DecisionUi();
    renderPostActionsEditor();
    renderPipelineCanvas();
    updatePipelineDirtyUi();
  }

  function isPipelineBranchSectionOpen(branch, branchPath, list) {
    const id = `branch:${branch?.id || branchPath}`;
    if (pState.canvasOpen.has(id)) return true;
    if (pState.canvasClosed.has(id)) return false;
    if (list) return false;
    if (pState.canvasDetail) return true;
    const count = (pState.pipeline.branches || []).length;
    const hasActs = (branch?.postActions || []).length > 0;
    return count <= 3 || hasActs;
  }

  function togglePipelineBranchSection(branchPath) {
    const branch = getBranchByPath(branchPath);
    if (!branch) return;
    const id = `branch:${branch.id || branchPath}`;
    const open = isPipelineBranchSectionOpen(branch, branchPath, !!document.querySelector('#pipeStudio.is-list:not(.is-fullscreen)'));
    pState.canvasOpen.delete(id);
    pState.canvasClosed.delete(id);
    (open ? pState.canvasClosed : pState.canvasOpen).add(id);
    renderPipelineCanvas();
  }

  function renderStep3DecisionUi() {
    const branched = isBranchedPipeline();
    document.getElementById('pipeModeSingleBtn')?.classList.toggle('is-active', !branched);
    document.getElementById('pipeModeBranchBtn')?.classList.toggle('is-active', branched);
    document.getElementById('pipeSingleDecisionBox')?.classList.toggle('hidden', branched);
    const box = document.getElementById('pipeBranchesBox');
    if (!box) return;
    box.classList.toggle('hidden', !branched);
    if (!branched) {
      box.innerHTML = '';
      return;
    }
    const branches = pState.pipeline.branches || [];
    const selectedBranchPath = pState.sel?.kind === 'branch'
      ? pState.sel.path
      : (pState.view === 'outline' && branches.length ? 'b0' : '');
    const rows = branches.map((b, i) => {
      const bp = `b${i}`;
      const isSel = selectedBranchPath === bp;
      const condTxt = formatBranchConditionSummary(b.condition);
      const isSkip = branchSkipsAi(b);
      const destBadge = isSkip
        ? `<span class="badge">${esc(t('pipe.branchSkipBadge'))}</span>`
        : `<span class="badge badge-purple judge-mark">${esc(profileDisplayName(b.profileKey) || t('pipe.chkNoProfile'))}</span>`;
      const orderLbl = b.condition?.isDefault ? t('pipe.branchDefaultBadge') : `#${i + 1}`;
      const cnt = branchRecordCountFor(b.id);
      const inlineEditor = (pState.view === 'outline' && isSel)
        ? `<div class="pipe-branch-inline-edit" style="margin:6px 0 8px;">${renderBranchInspectorHtml(bp)}</div>`
        : '';
      return `
        <div class="pipe-branch-item ${isSel ? 'is-selected' : ''} ${b.enabled === false ? 'is-disabled' : ''}" tabindex="0" role="button" aria-pressed="${isSel}" onclick="selectPipelineNode('branch', '${bp}')">
          <div class="pipe-branch-item-main">
            <div class="pipe-branch-item-head">
              <span class="pipe-branch-order">${esc(orderLbl)}</span>
              <span class="badge badge-${esc(b.color || 'info')}">${esc(b.label || b.id || '-')}</span>
              ${destBadge}
              ${cnt != null ? `<span class="pc-count ${cnt ? '' : 'is-zero'}">${esc(t('pipe.recordsCountUnit', { n: cnt }))}</span>` : ''}
            </div>
            <span class="pipe-branch-cond-chip" title="${esc(condTxt)}">${esc(condTxt)}</span>
          </div>
          <div class="pipe-branch-item-actions" onclick="event.stopPropagation()">
            ${branchMoveButtonsHtml(i, 'icon-btn')}
            <button type="button" class="icon-btn" title="${esc(t('pipe.branchDelete'))}" aria-label="${esc(t('pipe.branchDelete'))}" onclick="removePipelineBranch(${i})">✕</button>
          </div>
        </div>${inlineEditor}`;
    }).join('');

    box.innerHTML = `
      <p class="muted small" style="margin:0;">${esc(t('pipe.branchesHint'))}</p>
      <div class="pipe-branch-list">${rows}</div>
      <div class="pipe-branch-add-row">
        <button type="button" class="btn btn-default btn-sm" onclick="addPipelineBranch(false)">${esc(t('pipe.branchAddAi'))}</button>
        <button type="button" class="btn btn-default btn-sm" onclick="addPipelineBranch(true)">${esc(t('pipe.branchAddSkip'))}</button>
      </div>`;
  }

  function renderBranchCondLeafRowHtml(branchIdx, itemIdx, leaf, removable) {
    if (isNestedBranchCond(leaf)) {
      return `
      <div class="pipe-cond-row">
        <div class="muted small" style="grid-column: 1 / -1;"><code>${esc(formatBranchConditionSummary(leaf))}</code> · ${esc(t('routes.nestedJsonOnly'))}</div>
        ${removable ? `<button type="button" class="icon-btn" onclick="removePipelineBranchCondItem(${branchIdx}, ${itemIdx})" aria-label="${esc(t('common.delete'))}" title="${esc(t('common.delete'))}">✕</button>` : '<span></span>'}
      </div>`;
    }
    const op = branchLeafOperator(leaf);
    const options = branchInputOptions();
    const ops = [
      ['eq', t('pipe.opEq')],
      ['neq', t('pipe.opNeq')],
      ['contains', t('pipe.opContains')],
      ['not_contains', t('pipe.opNotContains')],
      ['gte', t('pipe.opGte')],
      ['gt', t('pipe.opGt')],
      ['lte', t('pipe.opLte')],
      ['lt', t('pipe.opLt')]
    ];
    return `
      <div class="pipe-cond-row">
        <input class="input input-sm mono" data-pick="branch" data-branch="${branchIdx}" data-term="${itemIdx}" ${PICK_ATTRS} aria-label="${esc(t('pipe.branchCondField'))}" value="${esc(leaf?.input || '')}" title="${esc(leaf?.input || '')}" placeholder="${esc(t('routes.pathPh'))}" oninput="updatePipelineBranchCondLeaf(${branchIdx}, ${itemIdx}, 'input', this.value)" />
        <select class="input input-sm" onchange="updatePipelineBranchCondLeaf(${branchIdx}, ${itemIdx}, 'operator', this.value)">
          ${ops.map(([k, lbl]) => `<option value="${k}" ${op === k ? 'selected' : ''}>${esc(lbl)}</option>`).join('')}
        </select>
        <span class="pick-value">${branchValueHtml(branchIdx, itemIdx, leaf, options)}</span>
        ${removable ? `<button type="button" class="icon-btn" onclick="removePipelineBranchCondItem(${branchIdx}, ${itemIdx})" aria-label="${esc(t('common.delete'))}" title="${esc(t('common.delete'))}">✕</button>` : '<span></span>'}
        <div class="pick-note">${branchNoteHtml(leaf, options)}</div>
      </div>`;
  }

  function renderBranchInspectorHtml(branchPath) {
    const parsed = parseBranchPath(branchPath);
    const b = getBranchByPath(branchPath);
    if (!parsed || !b) return '';
    const idx = parsed.branchIdx;
    const branches = pState.pipeline.branches || [];
    const cond = b.condition || { input: '', operator: 'eq', stringValue: '' };
    const condMode = branchCondModeOf(cond);
    const isSkip = branchSkipsAi(b);
    const profiles = getAllProfileItems();
    const profileOpts = profiles.map(it => `<option value="${esc(it.key)}" ${it.key === b.profileKey ? 'selected' : ''}>${esc(it.name || it.key)} (${esc(it.key)})</option>`).join('');
    const colors = ['info', 'success', 'warn', 'danger', 'purple'];
    const hasNestedCompound = (cond.all || cond.any || []).some(c => (c.all && c.all.length) || (c.any && c.any.length));

    let condBodyHtml = '';
    if (condMode === 'single') {
      condBodyHtml = `
        <div class="muted small">${esc(t('pipe.branchCondField'))}</div>
        ${renderBranchCondLeafRowHtml(idx, 0, cond, false)}`;
    } else if (condMode === 'all' || condMode === 'any') {
      const items = condMode === 'all' ? (cond.all || []) : (cond.any || []);
      condBodyHtml = `
        ${hasNestedCompound ? `<p class="muted small" style="margin:0;">${esc(t('pipe.branchCondComplexNote'))}</p>` : ''}
        <div class="muted small">${esc(t('pipe.branchCondField'))}</div>
        <div class="pipe-cond-list">
          ${items.map((c, ci) => renderBranchCondLeafRowHtml(idx, ci, c, items.length > 1)).join('')}
        </div>
        <div><button type="button" class="btn btn-default btn-sm" onclick="addPipelineBranchCondItem(${idx})">${esc(t('pipe.branchCondAddItem'))}</button></div>`;
    } else {
      condBodyHtml = `<p class="muted small" style="margin:0;">${esc(t('pipe.branchDefaultLabel'))}</p>`;
    }

    const bProf = b.profileKey ? getProfileByKey(b.profileKey) : null;
    const bRoutes = bProf?.routes || [];
    const acts = b.postActions || [];
    let postQuickHtml = '';
    if (isSkip) {
      postQuickHtml = `
        ${acts.length
          ? `<div class="pipe-insp-lane">${acts.map((a, ai) => `
              <button type="button" class="pipe-insp-lane-item ${a.enabled === false ? 'is-disabled' : ''}" onclick="selectPipelineNode('action', '${branchPath}.${ai}')">
                <span class="pc-node-title">${esc(nodeTitleFor(a))}</span>
                <span class="muted small">${esc(a.description || '')}</span>
              </button>`).join('')}</div>`
          : `<p class="muted small" style="margin:0;">${esc(t('pipe.inspRouteEmpty'))}</p>`}
        <div class="pipe-insp-add">
          <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('complete', '', '${branchPath}', 'script')">${esc(t('pipe.cvAddScript'))}</button>
          <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('complete', '', '${branchPath}', 'profile')">${esc(t('pipe.cvAddProfile'))}</button>
          <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('complete', '', '${branchPath}', 'llm')">${esc(t('pipe.cvAddLlm'))}</button>
          <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('complete', '', '${branchPath}', 'agent')">${esc(t('pipe.cvAddAgent'))}</button>
          <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('complete', '', '${branchPath}', 'connector')">${esc(t('pipe.cvAddConnector'))}</button>
        </div>`;
    } else {
      const routeItems = bRoutes.map(r => {
        const n = acts.filter(a => (a.trigger || 'route') === 'route' && (a.routeId || '').toLowerCase() === r.id.toLowerCase()).length;
        return `<button type="button" class="pipe-insp-lane-item" onclick="selectPipelineNode('route', '${branchPath}', '${jsAttr(esc(r.id))}')">
          <span><span class="badge badge-${esc(r.color || 'info')}">${esc(r.label || r.id)}</span></span>
          <span class="muted small">${n ? esc(t('pipe.actionCount', { n })) : esc(t('pipe.cvRecordOnly'))}</span>
        </button>`;
      }).join('');
      const nComplete = acts.filter(a => a.trigger === 'complete').length;
      postQuickHtml = `
        <div class="pipe-insp-lane">
          ${routeItems}
          <button type="button" class="pipe-insp-lane-item" onclick="selectPipelineNode('complete', '${branchPath}')">
            <span><span class="badge badge-purple">${esc(t('pipe.laneCompleteTitle'))}</span></span>
            <span class="muted small">${nComplete ? esc(t('pipe.actionCount', { n: nComplete })) : '-'}</span>
          </button>
        </div>`;
    }

    const overrideOpen = !!(b.contextKind || b.contextTemplate);
    const bCount = branchRecordCountFor(b.id) || 0;
    const branchJumpHtml = (bCount > 0 && pState.runResult?.records?.length)
      ? `<div class="pipe-insp-jump-bar">
          <span class="muted small mono">${esc(t('pipe.recordsCountUnit', { n: bCount }))}</span>
          <button type="button" class="btn btn-default btn-xs" onclick="jumpToPipelineResults('${jsAttr(esc(b.id || ''))}', '')">${esc(t('pipe.viewFilteredResults', { n: bCount }))}</button>
        </div>`
      : '';
    return `
      <div class="pipe-branch-editor">
        <div class="pipe-branch-editor-bar">
          <button type="button" class="btn btn-default btn-sm" onclick="selectPipelineNode('step', 'decision')">← ${esc(t('pipe.modeBranched'))}</button>
          <div class="pipe-branch-item-actions">
            <label class="checkbox-inline small">
              <input type="checkbox" ${b.enabled !== false ? 'checked' : ''} onchange="updatePipelineBranchField(${idx}, 'enabled', this.checked)" />
              <span>${esc(t('pipe.branchEnabled'))}</span>
            </label>
            ${branchMoveButtonsHtml(idx, 'btn btn-default btn-sm')}
            <button type="button" class="btn btn-default btn-sm" title="${esc(t('pipe.branchDelete'))}" aria-label="${esc(t('pipe.branchDelete'))}" onclick="removePipelineBranch(${idx})">✕</button>
          </div>
        </div>
        ${branchJumpHtml}

        <div class="form-grid-2">
          <label class="field">
            <span>${esc(t('pipe.branchLabel'))}</span>
            <input class="input input-sm" value="${esc(b.label || '')}" oninput="updatePipelineBranchField(${idx}, 'label', this.value)" />
          </label>
          <label class="field">
            <span>${esc(t('pipe.branchId'))}</span>
            <input class="input input-sm mono" value="${esc(b.id || '')}" oninput="updatePipelineBranchField(${idx}, 'id', this.value)" />
          </label>
        </div>

        <div class="field" role="group" aria-label="${esc(t('pipe.branchColor'))}">
          <span>${esc(t('pipe.branchColor'))}</span>
          <div class="color-swatches">
            ${colors.map(c => {
              const on = (b.color || 'info') === c;
              const name = esc(t(`swatch.${c}`));
              return `<button type="button" class="swatch swatch-${c} ${on ? 'active' : ''}" title="${name}" aria-label="${name}" aria-pressed="${on}" onclick="updatePipelineBranchField(${idx}, 'color', '${c}')"></button>`;
            }).join('')}
          </div>
        </div>

        <div class="pipe-branch-section">
          <span class="pipe-branch-section-title">${esc(t('pipe.branchCondHeading'))}</span>
          <select class="input input-sm" onchange="setPipelineBranchCondMode(${idx}, this.value)">
            <option value="single" ${condMode === 'single' ? 'selected' : ''}>${esc(t('pipe.branchCondSingle'))}</option>
            <option value="all" ${condMode === 'all' ? 'selected' : ''}>${esc(t('pipe.branchCondAll'))}</option>
            <option value="any" ${condMode === 'any' ? 'selected' : ''}>${esc(t('pipe.branchCondAny'))}</option>
            <option value="default" ${condMode === 'default' ? 'selected' : ''}>${esc(t('pipe.branchCondDefault'))}</option>
          </select>
          ${condBodyHtml}
        </div>

        <div class="pipe-branch-section">
          <span class="pipe-branch-section-title">${esc(t('pipe.branchTargetHeading'))}</span>
          <div class="pipe-mode-seg" role="tablist">
            <button type="button" class="pipe-mode-seg-btn ${!isSkip ? 'is-active' : ''}" onclick="setPipelineBranchTargetMode(${idx}, 'ai')">${esc(t('pipe.branchTargetAi'))}</button>
            <button type="button" class="pipe-mode-seg-btn ${isSkip ? 'is-active' : ''}" onclick="setPipelineBranchTargetMode(${idx}, 'skip')">${esc(t('pipe.branchTargetSkip'))}</button>
          </div>
          ${isSkip ? `
            <div class="pipe-branch-skip-callout">${esc(t('pipe.branchSkipDesc'))}</div>
          ` : `
            <label class="field">
              <span>${esc(t('pipe.targetProfile'))}</span>
              <span class="input-with-btn">
                <select class="input input-sm mono" onchange="updatePipelineBranchField(${idx}, 'profileKey', this.value)">
                  <option value="">${esc(t('pipe.pickProfile'))}</option>
                  ${profileOpts}
                </select>
                ${b.profileKey ? `<button class="btn btn-default btn-sm" type="button" onclick="openPipelineProfile('${jsAttr(esc(b.profileKey))}')">${esc(t('pipe.openProfile'))}</button>` : ''}
              </span>
            </label>
            <details class="pipe-branch-override" ${overrideOpen ? 'open' : ''}>
              <summary>${esc(t('pipe.branchOverrideSummary'))}</summary>
              <label class="field">
                <span>${esc(t('pipe.branchOverrideKind'))}</span>
                <select class="input input-sm" onchange="updatePipelineBranchField(${idx}, 'contextKind', this.value)">
                  <option value="" ${!b.contextKind ? 'selected' : ''}>${esc(t('pipe.branchOverrideInherit'))}</option>
                  <option value="text" ${b.contextKind === 'text' ? 'selected' : ''}>text</option>
                  <option value="json" ${b.contextKind === 'json' ? 'selected' : ''}>json</option>
                </select>
              </label>
              <label class="field">
                <span>${esc(t('pipe.branchOverrideTpl'))}</span>
                <textarea class="input input-sm mono" rows="3" data-tpl-field="" placeholder="{{_json}} / {{body}}" oninput="updatePipelineBranchField(${idx}, 'contextTemplate', this.value)">${esc(b.contextTemplate || '')}</textarea>
              </label>
            </details>
            <div class="input-match" data-input-match="${idx}"></div>
          `}
        </div>

        <div class="pipe-branch-section">
          <span class="pipe-branch-section-title">${esc(t('pipe.branchPostHeading'))}</span>
          ${postQuickHtml}
        </div>
        ${memoFieldHtml('note', b.note, `oninput="updatePipelineBranchField(${idx}, 'note', this.value)"`)}
      </div>`;
  }

  /* ---------- inspector: post-action content ---------- */

  function renderInspectorPostResultHtml(act, actionPath) {
    const aid = ensureActionId(act, actionPath);
    const entry = postResultEntryFor(aid, branchIdForPath(actionPath));
    if (!entry) return '';
    const { pr, idx } = entry;
    const badgeCls = pr.status === 'ok' ? 'badge-pass' : pr.status === 'pending_approval' ? 'badge-warn' : pr.status === 'skipped' ? '' : 'badge-fail';
    const statusTxt = pr.status === 'pending_approval' ? t('pipe.pendingApproval') : String(pr.status || '').toUpperCase();
    const outText = pr.outputText || window.postPreviewText(pr);
    const pathsHtml = renderOutputPathsHtml(outText);
    const aiMeta = [
      pr.costUsd != null ? `$${Number(pr.costUsd).toFixed(4)}` : '',
      pr.durationMs ? `${(pr.durationMs / 1000).toFixed(1)} s` : ''
    ].filter(Boolean).join(' · ');
    const noOutput = !outText && !pr.errorMessage && !pr.workDirectory && pr.status === 'ok';
    return `
      <div class="pipe-insp-result ${pr.status === 'pending_approval' ? 'is-pending' : pr.status === 'error' ? 'is-error' : ''}">
        <div class="pipe-insp-result-head">
          <div class="pipe-insp-result-meta">
            <span class="pipe-insp-result-label">${esc(t('pipe.inspLastResult'))}</span>
            <span class="badge ${badgeCls}">${esc(statusTxt)}</span>
            <span class="muted small mono">${esc(t('pipe.recordsCountUnit', { n: pr.targetRecordCount }))}</span>
          </div>
          <div class="panel-head-actions">
            ${pr.status === 'pending_approval'
              ? approveButtonHtml(idx, 'btn-xs')
              : ''}
            <button class="btn btn-ghost btn-xs" type="button" onclick="openPostActionResult(${idx})">${esc(t('pipe.inspOpenPostTab'))}</button>
          </div>
        </div>
        ${(pr.actionType === 'llm' || pr.actionType === 'agent') && aiMeta ? `<div class="muted small mono">${esc(aiMeta)}</div>` : ''}
        ${pr.workDirectory ? `<div class="pipe-output-path-row muted small mono"><span class="pipe-output-path-text" title="${esc(pr.workDirectory)}">${esc(t('pipe.agentRunDir'))}: ${esc(pr.workDirectory)}</span><span class="pipe-output-path-actions"><button type="button" class="btn btn-default btn-xs" data-path="${esc(pr.workDirectory)}" onclick="openPostOutputPath(this, true)">${esc(t('pipe.revealFolder'))}</button></span></div>` : ''}
        ${pathsHtml}
        ${outText ? `<pre class="code-pre pipe-insp-result-pre">${esc(outText)}</pre>` : ''}
        ${noOutput ? `<div class="muted small">${esc(t('pipe.inspNoOutput'))}</div>` : ''}
        ${pr.errorMessage ? `<div class="small" style="color:var(--danger-fg);">${esc(pr.errorMessage)}</div>` : ''}
        ${['agent', 'llm', 'connector'].includes(pr.actionType) && pr.logs?.length ? `<details class="small"><summary class="muted">${esc(t('pipe.aiLogs'))} (${pr.logs.length})</summary><pre class="code-pre pipe-insp-result-pre">${esc(pr.logs.join('\n'))}</pre></details>` : ''}
      </div>`;
  }

  function renderInspectorPostHtml() {
    const sel = pState.sel || {};
    const profiles = getAllProfileItems();
    if (sel.kind === 'branch') {
      return renderBranchInspectorHtml(sel.path);
    }
    if (sel.kind === 'action') {
      const act = getActionByPath(sel.path);
      if (!act) return '';
      const parentPath = parentPathOf(sel.path);
      const parentBranch = isBranchNodePath(parentPath) ? getBranchByPath(parentPath) : null;
      const routes = getProfileByKey(profileKeyForParent(parentPath))?.routes || [];
      const isRoute = (act.trigger || 'route') === 'route';
      const unmatched = !branchSkipsAi(parentBranch) && isRoute && routes.length && !routes.some(r => r.id.toLowerCase() === (act.routeId || '').toLowerCase());
      return renderInspectorPostResultHtml(act, sel.path)
        + renderPostActionCardHtml(act, sel.path, routes, profiles, !!unmatched, pathDepth(parentPath), ancestorProfilesOf(parentPath), { inspector: true });
    }
    if (sel.kind === 'route' || sel.kind === 'complete') {
      const parentPath = sel.parentPath || '';
      const parentBranch = isBranchNodePath(parentPath) ? getBranchByPath(parentPath) : null;
      const parentAct = (parentPath && !parentBranch) ? getActionByPath(parentPath) : null;
      const list = parentBranch ? (parentBranch.postActions || []) : parentAct ? (parentAct.postActions || []) : (pState.pipeline.postActions || []);
      const isComplete = sel.kind === 'complete';
      const isAiSkipBranch = branchSkipsAi(parentBranch);
      const prof = getProfileByKey(profileKeyForParent(parentPath));
      const r = isComplete ? null : (prof?.routes || []).find(x => x.id.toLowerCase() === (sel.routeId || '').toLowerCase());
      const counts = routeCountsFor(parentPath);
      const cnt = !isComplete && counts ? (counts.get((sel.routeId || '').toLowerCase()) || 0) : null;
      const lane = list
        .map((a, i) => ({ a, path: parentPath ? `${parentPath}.${i}` : String(i) }))
        .filter(({ a }) => isComplete
          ? (isAiSkipBranch ? true : a.trigger === 'complete')
          : (a.trigger || 'route') === 'route' && (a.routeId || '').toLowerCase() === (sel.routeId || '').toLowerCase());
      const trig = isComplete ? 'complete' : 'route';
      const rid = jsAttr(esc(isComplete ? '' : (sel.routeId || '')));
      const pp = jsAttr(esc(parentPath));
      const completeBadgeTxt = isAiSkipBranch ? t('pipe.branchSkipLane') : (!parentPath && isBranchedPipeline() ? t('pipe.branchGlobalComplete') : t('pipe.laneCompleteTitle'));
      return `
        <div class="pipe-insp-route">
          <div class="pipe-insp-route-head">
            ${isComplete
              ? `<span class="badge ${isAiSkipBranch ? `badge-${esc(parentBranch?.color || 'info')}` : 'badge-purple'}">${esc(completeBadgeTxt)}</span>`
              : `<span class="badge badge-${esc(r?.color || 'info')}">${esc(r?.label || sel.routeId)}</span> <code class="pipe-route-id-code">${esc(sel.routeId)}</code>`}
            ${cnt != null ? `<span class="pc-count">${esc(t('pipe.recordsCountUnit', { n: cnt }))}</span>` : ''}
          </div>
          ${(!isComplete && cnt > 0 && pState.runResult?.records?.length && !parentAct) ? `
            <div class="pipe-insp-jump-bar">
              <span class="muted small mono">${esc(t('pipe.recordsCountUnit', { n: cnt }))}</span>
              <button type="button" class="btn btn-default btn-xs" onclick="jumpToPipelineResults('${jsAttr(esc(parentBranch?.id || ''))}', '${jsAttr(esc(sel.routeId || ''))}')">${esc(t('pipe.viewFilteredResults', { n: cnt }))}</button>
            </div>` : ''}
          ${r?.description ? `<p class="muted small">${esc(r.description)}</p>` : ''}
          ${r?.note ? `<div class="pipe-memo-readonly"><span class="pipe-insp-sub">${esc(t('memo.profileRoute'))}</span><p class="small">${esc(r.note)}</p></div>` : ''}
          <div class="pipe-insp-sub">${esc(t('pipe.inspLaneActions'))}</div>
          ${lane.length
            ? `<div class="pipe-insp-lane">${lane.map(({ a, path }) => `
                <button type="button" class="pipe-insp-lane-item ${a.enabled === false ? 'is-disabled' : ''}" onclick="selectPipelineNode('action', '${jsAttr(esc(path))}')">
                  <span class="pc-node-title">${esc(nodeTitleFor(a))}</span>
                  <span class="muted small">${esc(a.description || '')}</span>
                </button>`).join('')}</div>`
            : `<p class="muted small">${esc(t(isComplete ? 'pipe.laneCompleteEmpty' : 'pipe.inspRouteEmpty'))}</p>`}
          <div class="pipe-insp-add">
            <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('${trig}', '${rid}', '${pp}', 'script')">${esc(t('pipe.cvAddScript'))}</button>
            <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('${trig}', '${rid}', '${pp}', 'profile')">${esc(t('pipe.cvAddProfile'))}</button>
            <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('${trig}', '${rid}', '${pp}', 'llm')">${esc(t('pipe.cvAddLlm'))}</button>
            <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('${trig}', '${rid}', '${pp}', 'agent')">${esc(t('pipe.cvAddAgent'))}</button>
            <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('${trig}', '${rid}', '${pp}', 'connector')">${esc(t('pipe.cvAddConnector'))}</button>
          </div>
        </div>`;
    }
    // STEP 4 overview
    if (isBranchedPipeline()) {
      const branches = pState.pipeline.branches || [];
      const bRows = branches.map((b, bi) => {
        const n = (b.postActions || []).length;
        return `<button type="button" class="pipe-insp-lane-item" onclick="selectPipelineNode('branch', 'b${bi}')">
          <span><span class="badge badge-${esc(b.color || 'info')}">${esc(b.label || b.id)}</span></span>
          <span class="muted small">${n ? esc(t('pipe.actionCount', { n })) : esc(t('pipe.cvRecordOnly'))}</span>
        </button>`;
      }).join('');
      const nGlobal = (pState.pipeline.postActions || []).filter(a => a.trigger === 'complete').length;
      return `
        <div class="pipe-insp-route">
          <div class="pipe-insp-sub">${esc(t('pipe.inspPostOverview'))}</div>
          <div class="pipe-insp-lane">${bRows}
            <button type="button" class="pipe-insp-lane-item" onclick="selectPipelineNode('complete', '')">
              <span><span class="badge badge-purple">${esc(t('pipe.branchGlobalComplete'))}</span></span>
              <span class="muted small">${nGlobal ? esc(t('pipe.actionCount', { n: nGlobal })) : '-'}</span>
            </button>
          </div>
        </div>`;
    }
    const routes = getProfileByKey(pState.pipeline.profileKey)?.routes || [];
    const acts = pState.pipeline.postActions || [];
    const rows = routes.map(r => {
      const n = acts.filter(a => (a.trigger || 'route') === 'route' && (a.routeId || '').toLowerCase() === r.id.toLowerCase()).length;
      return `<button type="button" class="pipe-insp-lane-item" onclick="selectPipelineNode('route', '', '${jsAttr(esc(r.id))}')">
        <span><span class="badge badge-${esc(r.color || 'info')}">${esc(r.label || r.id)}</span></span>
        <span class="muted small">${n ? esc(t('pipe.actionCount', { n })) : esc(t('pipe.cvRecordOnly'))}</span>
      </button>`;
    }).join('');
    const nComplete = acts.filter(a => a.trigger === 'complete').length;
    return `
      <div class="pipe-insp-route">
        <div class="pipe-insp-sub">${esc(t('pipe.inspPostOverview'))}</div>
        <div class="pipe-insp-lane">${rows}
          <button type="button" class="pipe-insp-lane-item" onclick="selectPipelineNode('complete', '')">
            <span><span class="badge badge-purple">${esc(t('pipe.laneCompleteTitle'))}</span></span>
            <span class="muted small">${nComplete ? esc(t('pipe.actionCount', { n: nComplete })) : '-'}</span>
          </button>
        </div>
      </div>`;
  }

  /* ---------- canvas ---------- */

  function issuesByNode(issues) {
    const m = new Map();
    for (const it of issues) {
      const k = selKey(it.node);
      const prev = m.get(k);
      if (!prev || (prev === 'warn' && it.level === 'error')) m.set(k, it.level);
    }
    return m;
  }

  function canvasIssueDot(level) {
    return level ? `<span class="pc-issue is-${level}" title="${esc(t('pipe.chkTitle'))}">${level === 'error' ? '!' : '⚠'}</span>` : '';
  }

  function stepNodeHtml(step, sub, title, kicker, opts = {}) {
    const key = `step:${step}`;
    const selected = selKey(pState.sel) === key;
    return `
      <button type="button" class="pc-node pc-step ${selected ? 'is-selected' : ''} ${opts.warn ? 'is-warn' : ''} ${opts.accent ? 'is-accent' : ''} ${opts.ai ? 'is-ai' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('step', '${step}')">
        <span class="pc-node-kicker${step === 'decision' ? ' judge-mark' : ''}">${esc(kicker)}</span>
        <span class="pc-node-title">${esc(title)}</span>
        ${sub ? `<span class="pc-node-sub">${esc(sub)}</span>` : ''}
        ${opts.meta ? `<span class="pc-node-meta">${opts.meta}</span>` : ''}
        ${memoHtml(stepNoteOf(step))}
        ${canvasIssueDot(opts.issue)}
      </button>`;
  }

  function detailOpSym(op) {
    const o = String(op || 'gte').toLowerCase();
    return { eq: '=', neq: '≠', gte: '≥', gt: '>', lte: '≤', lt: '<', contains: '∋', not_contains: '∌' }[o] || o;
  }

  function schemaDescAt(schema, path) {
    if (!schema || !path) return '';
    let cur = schema;
    for (const seg of String(path).split('.')) {
      cur = cur?.properties?.[seg];
      if (!cur) return '';
    }
    return cur?.description || '';
  }

  function condTreeHtml(c, th, warnTh, meta = {}, depth = 0) {
    if (!c || c.isDefault) return `<span class="pc-cond-default">${esc(t('pipe.detailDefault'))}</span>`;
    if (depth > 8) return '<span class="pc-cond-leaf">…</span>';
    const hasAll = Array.isArray(c.all) && c.all.length > 0;
    const hasAny = Array.isArray(c.any) && c.any.length > 0;
    if (hasAll || hasAny) {
      const blocks = [];
      if (hasAll) {
        blocks.push(`<div class="pc-cond-group is-and"><span class="pc-cond-logic is-and">AND</span><div class="pc-cond-items">${c.all.map(ch => `<div class="pc-cond-item">${condTreeHtml(ch, th, warnTh, meta, depth + 1)}</div>`).join('')}</div></div>`);
      }
      if (hasAny) {
        blocks.push(`<div class="pc-cond-group is-or"><span class="pc-cond-logic is-or">OR</span><div class="pc-cond-items">${c.any.map(ch => `<div class="pc-cond-item">${condTreeHtml(ch, th, warnTh, meta, depth + 1)}</div>`).join('')}</div></div>`);
      }
      if (c.question || c.input) {
        blocks.push(condTreeHtml({ ...c, all: undefined, any: undefined }, th, warnTh, meta, depth + 1));
      }
      return blocks.join('');
    }
    if (c.input) {
      const op = detailOpSym(c.operator || (c.stringValue != null ? 'eq' : 'gte'));
      const val = c.stringValue != null ? `"${c.stringValue}"` : String(c.value ?? 0);
      const rawPath = String(c.input).trim();
      const parts = rawPath.split('.');
      const leafName = parts.pop() || rawPath;
      const prefix = parts.length ? parts.join('.') : 'in';
      const desc = schemaDescAt(meta.prof?.inputSchema, rawPath);
      const tip = desc ? `input.${rawPath} — ${desc}` : `input.${rawPath}`;
      const varKey = `in:${rawPath.toLowerCase()}`;
      return `<span class="pc-cond-leaf"><span class="pc-var-pill is-input" data-var="${esc(varKey)}" title="${esc(tip)}"><span class="pc-var-prefix">${esc(prefix)}</span><span class="pc-var-name">${esc(leafName)}</span></span> <span class="pc-cond-op">${esc(op)}</span> <span class="pc-cond-val">${esc(val)}</span></span>`;
    }
    const qName = c.question || 'primary';
    const qObj = (meta.prof?.questions || []).find(x => (x.name || '').toLowerCase() === qName.toLowerCase());
    const qKind = qObj?.kind === 'boolean' ? 'bool' : qObj?.kind === 'choice' ? 'choice' : qObj?.kind === 'score' ? 'score' : 'q';
    const f = String(c.field || '').toLowerCase();
    const metric = ['confidence', 'margin', 'tied'].includes(f) ? `.${f}` : '';
    const scope = meta.scope || 'root';
    const varKey = `q:${scope}|${qName.toLowerCase()}`;
    const tip = qObj?.description ? `${qName} (${qKind}) — ${qObj.description}` : `${qName} (${qKind})`;
    const varHtml = `<span class="pc-var-pill is-q is-${esc(qKind)}" data-var="${esc(varKey)}" title="${esc(tip)}"><span class="pc-var-dot"></span><span class="pc-var-name">${esc(qName)}</span>${metric ? `<span class="pc-var-metric">${esc(metric)}</span>` : ''}</span>`;
    if (c.useProfileThreshold) {
      return `<span class="pc-cond-leaf">${varHtml} <span class="pc-cond-op">≥</span> <span class="pc-cond-val">${th.toFixed(2)}</span><span class="pc-cond-badge">Gate</span></span>`;
    }
    if (c.useProfileWarnThreshold) {
      return `<span class="pc-cond-leaf">${varHtml} <span class="pc-cond-op">≥</span> <span class="pc-cond-val">${warnTh.toFixed(2)}</span><span class="pc-cond-badge is-warn">Warn</span></span>`;
    }
    const op = detailOpSym(c.operator || (c.stringValue != null ? 'eq' : 'gte'));
    const val = c.stringValue != null ? `"${c.stringValue}"` : String(c.value ?? 0);
    return `<span class="pc-cond-leaf">${varHtml} <span class="pc-cond-op">${esc(op)}</span> <span class="pc-cond-val">${esc(val)}</span></span>`;
  }

  function detailPreprocessNodesHtml(p, issue) {
    const srcType = p.input?.sourceType || 'folder';
    const preOn = !!p.preprocess?.enabled || srcType === 'script';
    const preLlmOn = !!p.preprocess?.llm?.enabled;
    const tplOn = !!p.preprocess?.contextTemplate?.trim();
    const selected = selKey(pState.sel) === 'step:preprocess';
    const isJa = (document.documentElement.lang || '').startsWith('ja');
    const nodes = [];
    if (preOn) {
      nodes.push({
        kicker: `2a · ${t('pipe.srcScript')}`,
        title: p.preprocess?.engine || 'powershell',
        sub: '',
        ai: false
      });
    }
    if (preLlmOn) {
      const outs = Object.keys(p.preprocess?.llm?.outputSchema?.properties || {});
      nodes.push({
        kicker: `✦ 2b · LLM`,
        title: aiEngineName(p.preprocess?.llm?.engine || 'claude'),
        sub: outs.length ? `→ ${outs.join(', ')}` : '',
        ai: true
      });
    }
    if (tplOn) {
      const vars = [...new Set([...(p.preprocess.contextTemplate.matchAll(/\{\{\s*([a-zA-Z0-9_.-]+)\s*\}\}/g))].map(m => m[1]))];
      nodes.push({
        kicker: `2c · ${isJa ? 'テンプレート' : 'Template'}`,
        title: isJa ? 'AI 入力テンプレート' : 'AI input template',
        sub: vars.length ? vars.slice(0, 4).map(v => `{{${v}}}`).join(' ') + (vars.length > 4 ? ` +${vars.length - 4}` : '') : '',
        ai: false
      });
    }
    if (!nodes.length) {
      return stepNodeHtml('preprocess', t('pipe.step2Direct'), t('pipe.cvPreOff'), `2 · ${t('pipe.cvPre')}`, { issue });
    }
    return nodes.map((n, i) => `
      ${i > 0 ? wireHtml('', 'is-arrow') : ''}
      <button type="button" class="pc-node pc-step pc-substep ${n.ai ? 'is-ai' : ''} ${selected ? 'is-selected' : ''}" data-node="step:preprocess" ${i === 0 ? 'data-var-src-input="1"' : ''} onclick="selectPipelineNode('step', 'preprocess')">
        <span class="pc-node-kicker">${esc(n.kicker)}</span>
        <span class="pc-node-title">${esc(n.title)}</span>
        ${n.sub ? `<span class="pc-node-sub mono">${esc(n.sub)}</span>` : ''}
        ${i === 0 ? canvasIssueDot(issue) : ''}
      </button>`).join('');
  }

  function detailQuestionsStageHtml(prof, onClickJs, scope) {
    const qs = prof?.questions || [];
    if (!qs.length) return '';
    const cards = qs.map(q => {
      const kind = q.kind === 'boolean' ? 'bool' : q.kind === 'choice' ? 'choice' : q.kind === 'score' ? 'score' : (q.kind || 'q');
      let sub = '';
      if (q.kind === 'choice' && Array.isArray(q.options) && q.options.length) {
        sub = q.options.map(o => o.value).join(' / ');
      } else if (q.kind === 'score') {
        sub = `${q.min ?? 1} .. ${q.max ?? 5}`;
      }
      const varKey = `q:${scope || 'root'}|${(q.name || '').toLowerCase()}`;
      return `<button type="button" class="pc-q-node is-${esc(kind)}" data-var-src="${esc(varKey)}" onclick="${onClickJs}" title="${esc(q.description || q.name || '')}">
        <span class="pc-q-node-top">
          <span class="pc-q-kind is-${esc(kind)}">${esc(kind)}</span>
          ${q.isPrimary ? '<span class="pc-q-star" title="Primary">★</span>' : ''}
        </span>
        <span class="pc-q-node-name">${esc(q.name || '')}</span>
        ${sub ? `<span class="pc-q-node-sub">${esc(sub)}</span>` : ''}
      </button>`;
    }).join('');
    return `
      ${wireHtml('', 'is-spine is-arrow')}
      <div class="pc-q-stage">
        <div class="pc-q-stage-row">${cards}</div>
      </div>`;
  }

  function detailActionNodeHtml(act, path, ctx) {
    const aid = ensureActionId(act, path);
    const key = `action:${path}`;
    const selected = selKey(pState.sel) === key;
    const enabled = act.enabled !== false;
    const type = act.actionType || 'none';
    const pr = postResultFor(aid, branchIdForPath(path));
    const needsApproval = enabled && (type === 'script' || type === 'agent' || type === 'connector') && act.requireConfirmation !== false;
    const metas = [];
    if (!enabled) metas.push(`<span class="pc-tag">${esc(t('pipe.disabledBadge'))}</span>`);
    if (type === 'llm' && act.executionMode === 'per-item') {
      const outs = [act.llm?.outputField, ...Object.keys(act.llm?.outputSchema?.properties || {})].filter(Boolean);
      if (outs.length) metas.push(`<span class="pc-tag mono">→ ${esc(outs.slice(0, 2).join(', '))}${outs.length > 2 ? ` +${outs.length - 2}` : ''}</span>`);
    }
    if (type === 'agent') {
      metas.push(`<span class="pc-tag">${esc(aiEngineName(act.agent?.engine))}</span>`);
      const outs = [act.agent?.outputField || 'agentOutput', ...Object.keys(act.agent?.outputSchema?.properties || {})];
      metas.push(`<span class="pc-tag mono">→ ${esc(outs.slice(0, 2).join(', '))}${outs.length > 2 ? ` +${outs.length - 2}` : ''}</span>`);
    }
    if (pr) {
      const cls = pr.status === 'ok' ? 'is-ok' : pr.status === 'pending_approval' ? 'is-pending' : pr.status === 'skipped' ? '' : 'is-error';
      const txt = pr.status === 'pending_approval' ? t('pipe.pendingApproval') : pr.status.toUpperCase();
      metas.push(`<span class="pc-status ${cls}">${esc(txt)} · ${esc(t('pipe.recordsCountUnit', { n: pr.targetRecordCount }))}</span>`);
    }
    const onTrail = pState.trail?.paths.has(path);

    const approveHtml = needsApproval
      ? `<span class="pc-hwire"></span>
         <button type="button" class="pc-approve-node" onclick="selectPipelineNode('action', '${jsAttr(esc(path))}')" title="${esc(t('pipe.cvConfirm'))}">
           <span class="pc-approve-icon">👤</span>
           <span>${esc(t('pipe.cvConfirm'))}</span>
         </button>`
      : '';

    let nestedHtml = '';
    if (type === 'profile' && act.targetProfileKey) {
      const depthHere = pathDepth(path);
      const kids = act.postActions || [];
      const childRoutes = getProfileByKey(act.targetProfileKey)?.routes || [];
      const branchCount = childRoutes.length || kids.length;
      if (ctx.ancestors.has(act.targetProfileKey)) {
        nestedHtml = `<div class="pc-note is-warn">⚠ ${esc(t('pipe.cvCycle'))}</div>`;
      } else if (depthHere >= MAX_NESTED_DEPTH) {
        nestedHtml = `<div class="pc-note">${esc(t('pipe.nestedDepthLimit', { max: MAX_NESTED_DEPTH }))}</div>`;
      } else {
        const open = isCanvasBranchOpen(act, path);
        const safe = esc(path);
        const bar = `
          <div class="pc-branch-bar">
            <button type="button" class="pc-mini" onclick="togglePipelineCanvasBranch('${jsAttr(safe)}')">${esc(open ? t('pipe.cvBranchClose') : t('pipe.cvBranchOpen', { n: branchCount }))}</button>
            <button type="button" class="pc-mini" title="${esc(t('pipe.cvEnterTitle'))}" onclick="enterPipelineCanvas('${jsAttr(safe)}')">${esc(t('pipe.cvEnter'))}</button>
          </div>`;
        if (open) {
          const nextAnc = new Set(ctx.ancestors);
          nextAnc.add(act.targetProfileKey);
          nestedHtml = `${bar}<div class="pc-dt-nested">${detailRouteDecisionTreeHtml(kids, act.targetProfileKey, path, { ...ctx, ancestors: nextAnc, headerClick: `selectPipelineNode('action', '${jsAttr(safe)}')` })}</div>`;
        } else {
          nestedHtml = bar;
        }
      }
    }

    return `
      ${approveHtml}
      <span class="pc-hwire"></span>
      <div class="pc-dt-act-item">
        <button type="button" class="pc-node pc-act pc-dt-act is-${esc(type)} ${enabled ? '' : 'is-disabled'} ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('action', '${jsAttr(esc(path))}')">
          <span class="pc-node-title">${esc(nodeTitleFor(act))}</span>
          ${metas.length ? `<span class="pc-node-meta">${metas.join('')}</span>` : ''}
          ${canvasIssueDot(ctx.issues.get(key))}
        </button>
        ${nestedHtml}
      </div>`;
  }

  function detailRouteDecisionTreeHtml(actions, profileKey, prefix, ctx) {
    const prof = getProfileByKey(profileKey);
    const routes = prof?.routes || [];
    const counts = routeCountsFor(prefix);
    const indexed = (actions || []).map((act, idx) => ({ act, idx, path: prefix ? `${prefix}.${idx}` : String(idx) }));
    const th = Number(prof?.threshold ?? 0.75);
    const wb = Number(prof?.warnBand ?? 0.15);
    const warnTh = Math.max(0, th - wb);
    const qClick = ctx.headerClick || `selectPipelineNode('step', 'decision')`;

    const scope = prefix || 'root';
    const qStage = detailQuestionsStageHtml(prof, qClick, scope);
    const stepsHtml = routes.map((r, ri) => {
      const lane = indexed.filter(({ act }) => (act.trigger || 'route') === 'route' && (act.routeId || '').toLowerCase() === r.id.toLowerCase());
      const key = `route:${prefix}|${r.id.toLowerCase()}`;
      const selected = selKey(pState.sel) === key;
      const onTrail = pState.trail?.routes.has(`${prefix}|${r.id.toLowerCase()}`);
      const cnt = counts ? (counts.get(r.id.toLowerCase()) || 0) : null;
      const laneColor = LANE_COLOR[r.color] || 'var(--fg-subtle)';
      const isDef = !!r.condition?.isDefault;
      const isLast = ri === routes.length - 1;
      const logOnly = (document.documentElement.lang || '').startsWith('ja') ? '記録のみ' : 'Log only';

      const gateBtn = isDef
        ? `<button type="button" class="pc-gate-node is-default ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('route', '${jsAttr(esc(prefix))}', '${jsAttr(esc(r.id))}')">
            <span class="pc-gate-kicker">Default</span>
            <span class="pc-cond-default">${esc(t('pipe.detailDefault'))}</span>
          </button>`
        : `<button type="button" class="pc-gate-node ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('route', '${jsAttr(esc(prefix))}', '${jsAttr(esc(r.id))}')">
            <span class="pc-gate-kicker"><span class="pc-diamond">◆</span> #${ri + 1}</span>
            <span class="pc-cond-box">${condTreeHtml(r.condition, th, warnTh, { scope, prof })}</span>
          </button>`;

      const outcomeBtn = `<button type="button" class="pc-dt-outcome ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" onclick="selectPipelineNode('route', '${jsAttr(esc(prefix))}', '${jsAttr(esc(r.id))}')">
        <span class="pc-chip-dot" style="background:${laneColor}"></span>
        <span class="pc-dt-outcome-label">${esc(r.label || r.id)}</span>
        ${cnt != null ? `<span class="pc-count ${cnt ? '' : 'is-zero'}">${esc(t('pipe.recordsCountUnit', { n: cnt }))}</span>` : (!lane.length ? `<span class="pc-chip-state">${esc(logOnly)}</span>` : '')}
      </button>`;

      const actsHtml = lane.map(({ act, path }) => detailActionNodeHtml(act, path, ctx)).join('');
      const addBtn = `<span class="pc-hwire is-ghost"></span><button type="button" class="pc-add pc-dt-add" title="${esc(t('pipe.cvAdd'))}" aria-haspopup="menu" onclick="openAddActionMenu(event, 'route', '${jsAttr(esc(r.id))}', '${jsAttr(esc(prefix))}')">+</button>`;

      return `
        <div class="pc-dt-step ${isLast ? 'is-last' : ''}" style="--lane:${laneColor}">
          <div class="pc-dt-gate-col">
            ${gateBtn}
            ${!isLast ? `<div class="pc-dt-no-wire"><span class="pc-edge-badge is-no">NO</span></div>` : ''}
          </div>
          <div class="pc-dt-yes-branch">
            <span class="pc-hwire is-yes">${isDef ? '' : '<span class="pc-edge-badge is-yes">YES</span>'}</span>
            ${outcomeBtn}
            ${actsHtml}
            ${addBtn}
          </div>
        </div>`;
    }).join('');

    const completeActs = indexed.filter(({ act }) => act.trigger === 'complete');
    const cKey = `complete:${prefix}`;
    const completeHtml = completeActs.length
      ? `<div class="pc-dt-complete" style="--lane:var(--purple-fg)">
          <button type="button" class="pc-dt-outcome is-complete ${selKey(pState.sel) === cKey ? 'is-selected' : ''}" data-node="${esc(cKey)}" onclick="selectPipelineNode('complete', '${jsAttr(esc(prefix))}')">
            <span class="badge badge-purple">${esc(t('pipe.laneCompleteTitle'))}</span>
          </button>
          ${completeActs.map(({ act, path }) => detailActionNodeHtml(act, path, ctx)).join('')}
          <span class="pc-hwire is-ghost"></span>
          <button type="button" class="pc-add pc-dt-add" title="${esc(t('pipe.cvAdd'))}" aria-haspopup="menu" onclick="openAddActionMenu(event, 'complete', '', '${jsAttr(esc(prefix))}')">+</button>
        </div>`
      : '';

    return `
      <div class="pc-dt-wrap">
        ${qStage}
        ${routes.length ? `${wireHtml('', 'is-spine is-arrow')}<div class="pc-dt">${stepsHtml}</div>` : ''}
        ${completeHtml}
      </div>`;
  }

  function detailBranchedDecisionTreeHtml(p, ctx) {
    const branches = p.branches || [];
    const stepsHtml = branches.map((b, bi) => {
      const bp = `b${bi}`;
      const key = `branch:${bp}`;
      const selected = selKey(pState.sel) === key;
      const onTrail = pState.trail?.branches?.has(bp);
      const isSkip = branchSkipsAi(b);
      const laneColor = LANE_COLOR[b.color] || 'var(--fg-subtle)';
      const isDef = !!b.condition?.isDefault;
      const isLast = bi === branches.length - 1;
      const cnt = branchRecordCountFor(b.id);
      const prof = b.profileKey ? getProfileByKey(b.profileKey) : null;
      const nodeTitle = isSkip ? t('pipe.branchSkipTitle') : (prof?.name || profileDisplayName(b.profileKey) || t('pipe.chkNoProfile'));

      const gateBtn = isDef
        ? `<button type="button" class="pc-gate-node is-default ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('branch', '${bp}')">
            <span class="pc-gate-kicker">${esc(t('pipe.branchDefaultBadge'))} · ${esc(b.label || b.id || '-')}</span>
            <span class="pc-cond-default">${esc(t('pipe.branchDefaultLabel'))}</span>
          </button>`
        : `<button type="button" class="pc-gate-node ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('branch', '${bp}')">
            <span class="pc-gate-kicker"><span class="pc-diamond">◆</span> #${bi + 1} · ${esc(b.label || b.id || '-')} ${cnt != null ? `<span class="pc-count">${esc(t('pipe.recordsCountUnit', { n: cnt }))}</span>` : ''}</span>
            <span class="pc-cond-box">${condTreeHtml(b.condition, 0.75, 0.6, { scope: bp, prof })}</span>
          </button>`;

      const targetBtn = `<button type="button" class="pc-node pc-dt-act ${isSkip ? 'is-skip-ai' : 'is-ai'} ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('branch', '${bp}')">
        <span class="pc-node-kicker${isSkip ? '' : ' judge-mark'}">${esc(`3 · ${t(isSkip ? 'pipe.branchSkipKicker' : 'pipe.cvDecision')}`)}</span>
        <span class="pc-node-title">${esc(nodeTitle)}</span>
        ${canvasIssueDot(ctx.issues.get(key))}
      </button>`;

      let afterHtml = '';
      if (isSkip) {
        const acts = (b.postActions || []).map((act, idx) => ({ act, path: `${bp}.${idx}` }));
        afterHtml = acts.map(({ act, path }) => detailActionNodeHtml(act, path, { ...ctx, ancestors: new Set() })).join('')
          + `<span class="pc-hwire is-ghost"></span><button type="button" class="pc-add pc-dt-add" aria-haspopup="menu" onclick="openAddActionMenu(event, 'complete', '', '${bp}')">+</button>`;
      } else if (b.profileKey) {
        const bAnc = new Set([b.profileKey]);
        afterHtml = `<div class="pc-dt-nested">${detailRouteDecisionTreeHtml(b.postActions || [], b.profileKey, bp, { ...ctx, ancestors: bAnc, headerClick: `selectPipelineNode('branch', '${bp}')` })}</div>`;
      }

      return `
        <div class="pc-dt-step ${isLast ? 'is-last' : ''}" style="--lane:${laneColor}">
          <div class="pc-dt-gate-col">
            ${gateBtn}
            ${!isLast ? `<div class="pc-dt-no-wire"><span class="pc-edge-badge is-no">NO</span></div>` : ''}
          </div>
          <div class="pc-dt-yes-branch">
            <span class="pc-hwire is-yes">${isDef ? '' : '<span class="pc-edge-badge is-yes">YES</span>'}</span>
            <div class="pc-dt-act-item">
              ${targetBtn}
              ${!isSkip && afterHtml ? afterHtml : ''}
            </div>
            ${isSkip ? afterHtml : ''}
          </div>
        </div>`;
    }).join('');

    const globalCompleteActs = (p.postActions || []).map((act, idx) => ({ act, idx, path: String(idx) })).filter(({ act }) => act.trigger === 'complete');
    const cKey = 'complete:';
    const globalHtml = globalCompleteActs.length
      ? `<div class="pc-dt-complete" style="--lane:var(--purple-fg)">
          <button type="button" class="pc-dt-outcome is-complete ${selKey(pState.sel) === cKey ? 'is-selected' : ''}" data-node="${esc(cKey)}" onclick="selectPipelineNode('complete', '')">
            <span class="badge badge-purple">${esc(t('pipe.branchGlobalComplete'))}</span>
          </button>
          ${globalCompleteActs.map(({ act, path }) => detailActionNodeHtml(act, path, { ...ctx, ancestors: new Set() })).join('')}
        </div>`
      : '';

    return `<div class="pc-dt-wrap">${wireHtml('', 'is-spine is-arrow')}<div class="pc-dt">${stepsHtml}</div>${globalHtml}</div>`;
  }

  function wireHtml(label = '', cls = '') {
    return `<div class="pc-wire ${cls}">${label ? `<span class="pc-wire-label">${esc(label)}</span>` : ''}</div>`;
  }

  function actionNodeHtml(act, path, ctx) {
    const aid = ensureActionId(act, path);
    const key = `action:${path}`;
    const selected = selKey(pState.sel) === key;
    const enabled = act.enabled !== false;
    const type = act.actionType || 'none';
    const pr = postResultFor(aid, branchIdForPath(path));
    const uses = type === 'profile' && act.targetProfileKey ? (ctx.uses.get(act.targetProfileKey) || 0) : 0;
    const metas = [];
    if (!enabled) metas.push(`<span class="pc-tag">${esc(t('pipe.disabledBadge'))}</span>`);
    if (type === 'script') {
      metas.push(`<span class="pc-tag">${esc(act.executionMode === 'per-item' ? t('pipe.modePerItem') : t('pipe.modeBatch'))}</span>`);
      if (act.requireConfirmation !== false) metas.push(`<span class="pc-tag is-confirm">${esc(t('pipe.cvConfirm'))}</span>`);
    }
    if (type === 'llm') {
      metas.push(`<span class="pc-tag">${esc(act.executionMode === 'per-item' ? t('pipe.llmModePerItem') : t('pipe.llmModeBatch'))}</span>`);
      if (act.executionMode === 'per-item') {
        const schemaFields = Object.keys(act.llm?.outputSchema?.properties || {});
        const outs = act.llm?.outputSchema
          ? [act.llm?.outputField, ...schemaFields].filter(Boolean)
          : [act.llm?.outputField || 'llmOutput'];
        if (outs.length) metas.push(`<span class="pc-tag mono" title="${esc(outs.join(', '))}">→ ${esc(outs.length > 2 ? `${outs.slice(0, 2).join(', ')} +${outs.length - 2}` : outs.join(', '))}</span>`);
      }
    }
    if (type === 'agent') {
      metas.push(`<span class="pc-tag">${esc(aiEngineName(act.agent?.engine))}</span>`);
      if (act.requireConfirmation !== false) metas.push(`<span class="pc-tag is-confirm">${esc(t('pipe.cvConfirm'))}</span>`);
      const agentOuts = [act.agent?.outputField || 'agentOutput', ...Object.keys(act.agent?.outputSchema?.properties || {})];
      metas.push(`<span class="pc-tag mono" title="${esc(agentOuts.join(', '))}">→ ${esc(agentOuts.length > 2 ? `${agentOuts.slice(0, 2).join(', ')} +${agentOuts.length - 2}` : agentOuts.join(', '))}</span>`);
    }
    if (type === 'connector') {
      if (connectorHasMode(act.connector?.id)) metas.push(`<span class="pc-tag">${esc(act.executionMode === 'per-item' ? t('cf.modePerItem') : t('cf.modeBatch'))}</span>`);
      if (act.requireConfirmation !== false) metas.push(`<span class="pc-tag is-confirm">${esc(t('pipe.cvConfirm'))}</span>`);
    }
    if (uses > 1) metas.push(`<span class="pc-tag is-reuse" title="${esc(t('pipe.cvReuseTitle'))}">${esc(t('pipe.cvReuse', { n: uses }))}</span>`);
    let resultLineHtml = '';
    if (pr) {
      const cls = pr.status === 'ok' ? 'is-ok' : pr.status === 'pending_approval' ? 'is-pending' : pr.status === 'skipped' ? '' : 'is-error';
      const txt = pr.status === 'pending_approval' ? t('pipe.pendingApproval') : pr.status.toUpperCase();
      metas.push(`<span class="pc-status ${cls}">${esc(txt)} · ${esc(t('pipe.recordsCountUnit', { n: pr.targetRecordCount }))}</span>`);
      if (pr.errorMessage) {
        resultLineHtml = `<span class="pc-result-line is-error" title="${esc(pr.errorMessage)}">⚠ ${esc(pr.errorMessage)}</span>`;
      } else {
        const outText = pr.outputText || window.postPreviewText(pr);
        const outPaths = extractFilePathsFromOutput(outText);
        if (outPaths.length) {
          const firstBase = outPaths[0].split(/[\\/]/).pop() || outPaths[0];
          const suffix = outPaths.length > 1 ? ` +${outPaths.length - 1}` : '';
          resultLineHtml = `<span class="pc-result-line is-file mono" title="${esc(outPaths.join('\n'))}">📄 ${esc(firstBase)}${esc(suffix)}</span>`;
        } else if (outText && (type === 'script' || type === 'agent' || type === 'connector' || (type === 'llm' && act.executionMode === 'batch'))) {
          const lastLine = outText.split(/\r?\n/).map(s => s.trim()).filter(Boolean).pop() || '';
          if (lastLine) {
            resultLineHtml = `<span class="pc-result-line mono" title="${esc(lastLine)}">${esc(lastLine)}</span>`;
          }
        }
      }
    }
    const onTrail = pState.trail?.paths.has(path);

    let below = '';
    if (type === 'profile' && act.targetProfileKey) {
      const depthHere = pathDepth(path);
      const kids = act.postActions || [];
      const childRoutes = getProfileByKey(act.targetProfileKey)?.routes || [];
      const branchCount = childRoutes.length || kids.length;
      if (ctx.ancestors.has(act.targetProfileKey)) {
        below = `<div class="pc-note is-warn">⚠ ${esc(t('pipe.cvCycle'))}</div>`;
      } else if (depthHere >= MAX_NESTED_DEPTH) {
        below = `<div class="pc-note">${esc(t('pipe.nestedDepthLimit', { max: MAX_NESTED_DEPTH }))}</div>`;
      } else {
        const open = isCanvasBranchOpen(act, path);
        const safe = esc(path);
        below = `
          <div class="pc-branch-bar">
            <button type="button" class="pc-mini" onclick="togglePipelineCanvasBranch('${jsAttr(safe)}')">${esc(open ? t('pipe.cvBranchClose') : t('pipe.cvBranchOpen', { n: branchCount }))}</button>
            <button type="button" class="pc-mini" title="${esc(t('pipe.cvEnterTitle'))}" onclick="enterPipelineCanvas('${jsAttr(safe)}')">${esc(t('pipe.cvEnter'))}</button>
          </div>`;
        if (open) {
          const nextAnc = new Set(ctx.ancestors);
          nextAnc.add(act.targetProfileKey);
          below += `<div class="pc-sub">${fanHtml(kids, act.targetProfileKey, path, { ...ctx, ancestors: nextAnc, fanTitle: true })}</div>`;
        }
      }
    }

    const safeParent = jsAttr(esc(parentPathOf(path)));
    const safeActPath = jsAttr(esc(path));
    return `
      <div class="pc-act-wrap" data-drag-path="${esc(path)}"
        ondragover="onPipelineCanvasDragOver(event, '${safeParent}')"
        ondrop="onPipelineCanvasDrop(event, 'action', '${safeActPath}')">
        ${wireHtml()}
        <button type="button" class="pc-node pc-act is-${esc(type)} ${enabled ? '' : 'is-disabled'} ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}" draggable="true"
          ondragstart="onPipelineCanvasDragStart(event, '${safeActPath}')" ondragend="onPipelineCanvasDragEnd(event)"
          onclick="selectPipelineNode('action', '${safeActPath}')">
          <span class="pc-node-title">${esc(nodeTitleFor(act))}</span>
          ${act.description ? `<span class="pc-node-sub">${esc(act.description)}</span>` : ''}
          ${metas.length ? `<span class="pc-node-meta">${metas.join('')}</span>` : ''}
          ${resultLineHtml}
          ${memoHtml(act.note)}
          ${canvasIssueDot(ctx.issues.get(key))}
        </button>
        ${below}
      </div>`;
  }

  function laneColumnHtml(headHtml, color, actions, prefix, ctx, addTrigger, addRouteId, dropKind, dropRouteId) {
    const pp = jsAttr(esc(prefix));
    return `
      <div class="pc-col" style="--lane:${color}">
        <div class="pc-col-head"
          ondragover="onPipelineCanvasDragOver(event, '${pp}')"
          ondrop="onPipelineCanvasDrop(event, '${dropKind}', '${pp}', '${jsAttr(esc(dropRouteId))}')">${headHtml}</div>
        ${actions.map(({ act, path }) => actionNodeHtml(act, path, ctx)).join('')}
        <div class="pc-col-foot">
          ${wireHtml('', 'is-ghost')}
          <button type="button" class="pc-add" title="${esc(t('pipe.cvAdd'))}" aria-haspopup="menu" onclick="openAddActionMenu(event, '${addTrigger}', '${jsAttr(esc(addRouteId))}', '${pp}')">${esc(t('pipe.cvAdd'))}</button>
        </div>
      </div>`;
  }

  function fanHtml(actions, profileKey, prefix, ctx) {
    const prof = getProfileByKey(profileKey);
    const routes = prof?.routes || [];
    const counts = routeCountsFor(prefix);
    const indexed = (actions || []).map((act, idx) => ({ act, idx, path: prefix ? `${prefix}.${idx}` : String(idx) }));
    const routeIds = new Set(routes.map(r => r.id.toLowerCase()));
    const cols = [];
    const chips = [];

    const routeHead = (r, key) => {
      const cnt = counts ? (counts.get(r.id.toLowerCase()) || 0) : null;
      const selected = selKey(pState.sel) === key;
      const onTrail = pState.trail?.routes.has(`${prefix}|${r.id.toLowerCase()}`);
      return `<button type="button" class="pc-route ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('route', '${jsAttr(esc(prefix))}', '${jsAttr(esc(r.id))}')">
        <span class="badge badge-${esc(r.color || 'info')}">${esc(r.label || r.id)}</span>
        ${cnt != null ? `<span class="pc-count ${cnt ? '' : 'is-zero'}">${esc(t('pipe.recordsCountUnit', { n: cnt }))}</span>` : ''}
        ${r.note ? `<span class="pc-memo-mark" title="${esc(r.note)}">✎</span>` : ''}
      </button>`;
    };

    if (routes.length) {
      for (const r of routes) {
        const lane = indexed.filter(({ act }) => (act.trigger || 'route') === 'route' && (act.routeId || '').toLowerCase() === r.id.toLowerCase());
        const key = `route:${prefix}|${r.id.toLowerCase()}`;
        if (lane.length) {
          cols.push(laneColumnHtml(routeHead(r, key), LANE_COLOR[r.color] || 'var(--fg-subtle)', lane, prefix, ctx, 'route', r.id, 'route', r.id));
        } else {
          // Rule A: routes without actions collapse into chips.
          const cnt = counts ? (counts.get(r.id.toLowerCase()) || 0) : null;
          const selected = selKey(pState.sel) === key;
          const onTrail = pState.trail?.routes.has(`${prefix}|${r.id.toLowerCase()}`);
          const logOnly = (document.documentElement.lang || '').startsWith('ja') ? '記録のみ' : 'Log only';
          chips.push(`
            <div class="pc-chip ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}"
              ondragover="onPipelineCanvasDragOver(event, '${jsAttr(esc(prefix))}')"
              ondrop="onPipelineCanvasDrop(event, 'route', '${jsAttr(esc(prefix))}', '${jsAttr(esc(r.id))}')">
              <button type="button" class="pc-chip-main" onclick="selectPipelineNode('route', '${jsAttr(esc(prefix))}', '${jsAttr(esc(r.id))}')">
                <span class="pc-chip-top">
                  <span class="pc-chip-dot" style="background:${LANE_COLOR[r.color] || 'var(--fg-muted)'}"></span>
                  <span class="pc-chip-label">${esc(r.label || r.id)}</span>
                  ${r.note ? `<span class="pc-memo-mark" title="${esc(r.note)}">✎</span>` : ''}
                  <span class="pc-chip-state">${cnt != null ? esc(String(cnt)) : esc(logOnly)}</span>
                </span>
              </button>
              <button type="button" class="pc-chip-add" title="${esc(t('pipe.cvAdd'))}" aria-haspopup="menu" onclick="openAddActionMenu(event, 'route', '${jsAttr(esc(r.id))}', '${jsAttr(esc(prefix))}')">+</button>
            </div>`);
        }
      }
      const unmatched = indexed.filter(({ act }) => (act.trigger || 'route') === 'route' && !routeIds.has((act.routeId || '').toLowerCase()));
      if (unmatched.length) {
        const head = `<span class="pc-route is-static"><span class="badge badge-warn">${esc(t('pipe.laneUnmatchedTitle'))}</span></span>`;
        cols.push(laneColumnHtml(head, 'var(--warn-fg)', unmatched, prefix, ctx, 'route', '', 'none', ''));
      }
    } else {
      const routeActs = indexed.filter(({ act }) => (act.trigger || 'route') === 'route');
      if (routeActs.length) {
        const head = `<span class="pc-route is-static"><span class="badge">${esc(t('pipe.cvNoRoutes'))}</span></span>`;
        cols.push(laneColumnHtml(head, 'var(--fg-subtle)', routeActs, prefix, ctx, 'route', '', 'none', ''));
      }
    }

    const completeActs = indexed.filter(({ act }) => act.trigger === 'complete');
    const cKey = `complete:${prefix}`;
    if (completeActs.length) {
      const selected = selKey(pState.sel) === cKey;
      const head = `<button type="button" class="pc-route is-complete ${selected ? 'is-selected' : ''}" data-node="${esc(cKey)}" onclick="selectPipelineNode('complete', '${jsAttr(esc(prefix))}')"><span class="badge badge-purple">${esc(t('pipe.laneCompleteTitle'))}</span></button>`;
      cols.push(laneColumnHtml(head, 'var(--purple-fg)', completeActs, prefix, ctx, 'complete', '', 'complete', ''));
    }

    if (chips.length) {
      cols.push(`
        <div class="pc-col pc-col-chips" style="--lane:var(--border-strong)">
          <div class="pc-chips">${chips.join('')}</div>
        </div>`);
    }

    const completeBtn = completeActs.length ? '' : `
      <button type="button" class="pc-add-complete ${selKey(pState.sel) === cKey ? 'is-selected' : ''}" data-node="${esc(cKey)}"
        title="${esc(t('pipe.cvAddCompleteTitle'))}"
        ondragover="onPipelineCanvasDragOver(event, '${jsAttr(esc(prefix))}')"
        ondrop="onPipelineCanvasDrop(event, 'complete', '${jsAttr(esc(prefix))}', '')"
        aria-haspopup="menu" onclick="openAddActionMenu(event, 'complete', '', '${jsAttr(esc(prefix))}')">${esc(t('pipe.cvAddComplete'))}</button>`;
    const title = ctx.fanTitle ? `<div class="pc-fan-title">${esc(t('pipe.cvFanTitle', { profile: profileDisplayName(profileKey) || '-' }))}</div>` : '';
    return `<div class="pc-fan-wrap">${title}<div class="pc-fan ${cols.length === 1 ? 'is-single' : ''}">${cols.join('')}</div>${completeBtn}</div>`;
  }

  function skipBranchActionsHtml(branch, branchPath, ctx, laneColor) {
    const acts = (branch.postActions || []).map((act, idx) => ({ act, idx, path: `${branchPath}.${idx}` }));
    const cKey = `complete:${branchPath}`;
    const selected = selKey(pState.sel) === cKey;
    const bColor = branch.color || 'info';
    const head = `<button type="button" class="pc-route ${selected ? 'is-selected' : ''}" data-node="${esc(cKey)}" onclick="selectPipelineNode('complete', '${jsAttr(esc(branchPath))}')"><span class="badge badge-${esc(bColor)}">${esc(t('pipe.branchSkipLane'))}</span></button>`;
    if (!acts.length) {
      return `
        <div class="pc-branch-sub">
          <div class="pc-col-foot">
            <span class="muted small" style="margin-bottom:4px;">${esc(t('pipe.cvRecordOnly'))}</span>
            <button type="button" class="pc-add" aria-haspopup="menu" onclick="openAddActionMenu(event, 'complete', '', '${jsAttr(esc(branchPath))}')">${esc(t('pipe.cvAdd'))}</button>
          </div>
        </div>`;
    }
    return `
      <div class="pc-branch-sub">
        <div class="pc-fan is-single">
          ${laneColumnHtml(head, laneColor || 'var(--fg-subtle)', acts, branchPath, ctx, 'complete', '', 'complete', '')}
        </div>
      </div>`;
  }

  function renderBranchedCanvasBody(p, ctx) {
    const branches = p.branches || [];
    const cols = branches.map((b, bi) => {
      const bp = `b${bi}`;
      const key = `branch:${bp}`;
      const selected = selKey(pState.sel) === key;
      const onTrail = pState.trail?.branches?.has(bp);
      const isSkip = branchSkipsAi(b);
      const laneColor = LANE_COLOR[b.color] || 'var(--fg-subtle)';
      const orderLbl = b.condition?.isDefault ? t('pipe.branchDefaultBadge') : `#${bi + 1}`;
      const condSum = formatBranchConditionSummary(b.condition);
      const cnt = branchRecordCountFor(b.id);
      const prof = b.profileKey ? getProfileByKey(b.profileKey) : null;
      const qs = prof?.questions?.length || 0;
      const nodeTitle = isSkip ? t('pipe.branchSkipTitle') : (prof?.name || profileDisplayName(b.profileKey) || t('pipe.chkNoProfile'));
      const nodeSub = isSkip
        ? (b.description || t('pipe.branchSkipDesc'))
        : (b.profileKey ? `${b.profileKey}${qs ? ` · ${t('pipe.cvQuestions', { n: qs })}` : ''}` : t('pipe.chkNoProfile'));
      const metas = [];
      if (b.enabled === false) metas.push(`<span class="pc-tag">${esc(t('pipe.disabledBadge'))}</span>`);
      if (b.contextTemplate) metas.push(`<span class="pc-tag">template</span>`);
      if (!isSkip && b.enabled !== false) metas.push(window.inputMatch.tag(bi));
      const uses = !isSkip && b.profileKey ? (ctx.uses.get(b.profileKey) || 0) : 0;
      if (uses > 1) metas.push(`<span class="pc-tag is-reuse" title="${esc(t('pipe.cvReuseTitle'))}">${esc(t('pipe.cvReuse', { n: uses }))}</span>`);

      const open = isPipelineBranchSectionOpen(b, bp, ctx.list);
      const subCount = isSkip ? (b.postActions || []).length : ((prof?.routes?.length || 0) || (b.postActions || []).length);
      let below = ctx.list ? '' : `
        <div class="pc-branch-bar">
          <button type="button" class="pc-mini" onclick="togglePipelineBranchSection('${bp}')">${esc(open ? t('pipe.cvBranchClose') : t('pipe.cvBranchOpen', { n: subCount }))}</button>
        </div>`;
      if (open) {
        if (isSkip) {
          below += skipBranchActionsHtml(b, bp, { ...ctx, ancestors: new Set() }, laneColor);
        } else {
          const bAnc = new Set();
          if (b.profileKey) bAnc.add(b.profileKey);
          below += `<div class="pc-branch-sub">${fanHtml(b.postActions || [], b.profileKey || '', bp, { ...ctx, ancestors: bAnc, fanTitle: false })}</div>`;
        }
      }

      if (ctx.list) {
        const toggle = t(open ? 'pipe.listHideActions' : 'pipe.listShowActions');
        const label = b.label || b.id || '-';
        return `<div class="pc-list-branch" style="--lane:${laneColor}">
          <div class="pc-list-row">
            <button type="button" class="pc-list-target ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}"
              data-node="${esc(key)}" onclick="selectPipelineNode('branch', '${bp}')" title="${esc(condSum)}">
              <span class="pc-branch-cond-top">
                <span class="pipe-branch-order">${esc(orderLbl)}</span>
                <strong>${esc(label)}</strong>
                ${cnt != null ? `<span class="pc-count">${esc(t('pipe.recordsCountUnit', { n: cnt }))}</span>` : ''}
                ${metas.join('')}
              </span>
              <span class="pc-list-cond">${esc(condSum)}</span>
              <span class="pc-list-dest">${esc(isSkip ? t('pipe.branchSkipBadge') : nodeTitle)}</span>
              ${canvasIssueDot(ctx.issues.get(key))}
            </button>
            <button type="button" class="pc-list-toggle" aria-expanded="${open}" aria-label="${esc(label + ' · ' + toggle)}"
              onclick="togglePipelineBranchSection('${bp}')">
              <svg width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" aria-hidden="true"><path d="m6 3 5 5-5 5"/></svg>
              ${esc(toggle)}
            </button>
          </div>
          ${below}
        </div>`;
      }

      return `
        <div class="pc-col pc-branch-col" style="--lane:${laneColor}">
          <div class="pc-col-head">
            <button type="button" class="pc-branch-cond-pill ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" onclick="selectPipelineNode('branch', '${bp}')" title="${esc(condSum)}">
              <span class="pc-branch-cond-top">
                <span class="pipe-branch-order">${esc(orderLbl)}</span>
                <span class="badge badge-${esc(b.color || 'info')}">${esc(b.label || b.id || '-')}</span>
                ${cnt != null ? `<span class="pc-count ${cnt ? '' : 'is-zero'}">${esc(t('pipe.recordsCountUnit', { n: cnt }))}</span>` : ''}
              </span>
              <span class="pc-branch-cond-expr">${esc(condSum)}</span>
            </button>
          </div>
          ${wireHtml()}
          <button type="button" class="pc-node pc-branch-node ${isSkip ? 'is-skip-ai' : 'is-ai'} ${b.enabled === false ? 'is-disabled' : ''} ${!isSkip && !b.profileKey ? 'is-warn' : ''} ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('branch', '${bp}')">
            <span class="pc-node-kicker${isSkip ? '' : ' judge-mark'}">${esc(`3 · ${t(isSkip ? 'pipe.branchSkipKicker' : 'pipe.cvDecision')}`)}</span>
            <span class="pc-node-title">${esc(nodeTitle)}</span>
            ${nodeSub ? `<span class="pc-node-sub">${esc(nodeSub)}</span>` : ''}
            ${metas.length ? `<span class="pc-node-meta">${metas.join('')}</span>` : ''}
            ${memoHtml(b.note)}
            ${canvasIssueDot(ctx.issues.get(key))}
          </button>
          ${below}
        </div>`;
    });

    cols.push(`
      <div class="pc-col pc-branch-add-col" style="--lane:var(--border-strong)">
        <div class="pc-branch-add-box">
          <button type="button" class="pc-add" onclick="addPipelineBranch(false)">${esc(t('pipe.branchAddAi'))}</button>
          <button type="button" class="pc-add" onclick="addPipelineBranch(true)">${esc(t('pipe.branchAddSkip'))}</button>
        </div>
      </div>`);

    const globalCompleteActs = (p.postActions || [])
      .map((act, idx) => ({ act, idx, path: String(idx) }))
      .filter(({ act }) => act.trigger === 'complete');
    const cKey = 'complete:';
    const globalHtml = globalCompleteActs.length
      ? `<div class="pc-global-complete-wrap">
          <span class="pc-global-complete-label">${esc(t('pipe.branchGlobalComplete'))}</span>
          <div class="pc-fan is-single">
            ${laneColumnHtml(
              `<button type="button" class="pc-route is-complete ${selKey(pState.sel) === cKey ? 'is-selected' : ''}" data-node="${esc(cKey)}" onclick="selectPipelineNode('complete', '')"><span class="badge badge-purple">${esc(t('pipe.branchGlobalComplete'))}</span></button>`,
              'var(--purple-fg)', globalCompleteActs, '', { ...ctx, ancestors: new Set() }, 'complete', '', 'complete', '')}
          </div>
        </div>`
      : `<div class="pc-global-complete-wrap">
          <button type="button" class="pc-add-complete ${selKey(pState.sel) === cKey ? 'is-selected' : ''}" data-node="${esc(cKey)}" aria-haspopup="menu" onclick="openAddActionMenu(event, 'complete', '', '')">${esc(t('pipe.cvAddComplete'))}</button>
        </div>`;

    if (ctx.list) {
      const add = cols.pop();
      return `<div class="pc-list-tree">
        <div class="pc-list-rule">${esc(t('pipe.listBranchRule'))}</div>
        <div class="pc-list-choices">${cols.join('')}</div>
        ${add}${globalHtml}
      </div>`;
    }
    return `<div class="pc-fan-wrap"><div class="pc-fan pc-branch-fan ${cols.length === 1 ? 'is-single' : ''}">${cols.join('')}</div>${globalHtml}</div>`;
  }

  function renderPipelineCanvas(previewHost = null) {
    const host = previewHost || document.getElementById('pipeCanvas');
    if (!host) return;
    const p = pState.pipeline;
    let rootAct = pState.canvasRoot ? getActionByPath(pState.canvasRoot) : null;
    if (pState.canvasRoot && (!rootAct || rootAct.actionType !== 'profile' || !rootAct.targetProfileKey)) {
      pState.canvasRoot = '';
      rootAct = null;
    }
    const issues = collectPipelineIssues();
    const isList = !previewHost && !!host.closest('.is-list:not(.is-fullscreen)');
    const ctx = { uses: countProfileUses(), issues: issuesByNode(issues), ancestors: new Set(),
      list: isList, detail: !previewHost && !!pState.canvasDetail && !isList };
    const run = flowRun();
    let html = '';

    if (!rootAct) {
      const srcType = p.input?.sourceType || 'folder';
      const srcName = { folder: t('pipe.srcFolder'), files: t('pipe.srcFiles'), script: t('pipe.srcScript'), 'previous-run': t('pipe.srcPrev'), connector: t('pipe.srcConnector') }[srcType] || srcType;
      let inSub = '';
      if (srcType === 'folder') inSub = pState.inlineFiles.length ? t('pipe.stagedFiles', { n: pState.inlineFiles.length }) : p.input?.folderPath || t('pipe.folderMissing');
      else if (srcType === 'files') inSub = t('pipe.srcFiles') + ` (${(p.input?.filePaths?.length || 0) + pState.inlineFiles.length})`;
      else if (srcType === 'previous-run') inSub = p.input?.previousRunId || '-';
      else if (srcType === 'connector') inSub = [connectorName(p.input?.connector), p.input?.connector?.settings?.path].filter(Boolean).join(' · ');
      else inSub = t('pipe.scriptSourceShort');
      const preOn = !!p.preprocess?.enabled || srcType === 'script';
      const preLlmOn = !!p.preprocess?.llm?.enabled;
      const preParts = [];
      if (preOn) preParts.push(p.preprocess?.engine || 'powershell');
      if (preLlmOn) preParts.push(`LLM (${p.preprocess?.llm?.engine || 'claude'})`);
      if (p.preprocess?.contextTemplate) preParts.push('template');
      const preSub = preParts.length ? preParts.join(' + ') : t('pipe.step2Direct');
      const preActive = preOn || preLlmOn;
      const recCount = run?.totalRecords ?? pState.previewResult?.recordCount ?? null;

      if (isBranchedPipeline(p)) {
        const bCount = (p.branches || []).filter(b => b.enabled !== false).length;
        const hubKey = 'step:decision';
        const hubSel = selKey(pState.sel) === hubKey;
        html += `<div class="pc-trunk">
          ${stepNodeHtml('input', inSub, srcName, `1 · ${t('pipe.cvInput')}`, { issue: ctx.issues.get('step:input'), meta: p.input?.newOnly?.enabled ? `<span class="pc-tag">${esc(t('pipe.cvNewOnly'))}</span>` : '' })}
          ${wireHtml(recCount != null ? t('pipe.recordsCountUnit', { n: recCount }) : '')}
          ${ctx.detail
            ? detailPreprocessNodesHtml(p, ctx.issues.get('step:preprocess'))
            : stepNodeHtml('preprocess', preSub, preActive ? t('pipe.cvPreOn') : t('pipe.cvPreOff'), `${preLlmOn ? '✦ ' : ''}2 · ${t('pipe.cvPre')}`, { ai: preLlmOn, issue: ctx.issues.get('step:preprocess') })}
          ${wireHtml()}
          <button type="button" class="pc-node pc-step is-router ${hubSel ? 'is-selected' : ''} ${bCount === 0 ? 'is-warn' : ''}" data-node="${hubKey}" onclick="selectPipelineNode('step', 'decision')">
            <span class="pc-node-kicker">${esc(t('pipe.branchHubKicker'))}</span>
            <span class="pc-node-title">${esc(t('pipe.branchHubTitle', { n: bCount }))}</span>
            <span class="pc-node-sub">${esc(t('pipe.branchHubSub'))}</span>
            ${memoHtml(stepNoteOf('decision'))}
            ${canvasIssueDot(ctx.issues.get('step:decision'))}
          </button>
          ${ctx.detail ? '' : wireHtml('', 'is-fan-in')}
        </div>`;
        html += ctx.detail ? detailBranchedDecisionTreeHtml(p, ctx) : renderBranchedCanvasBody(p, ctx);
      } else {
        const prof = getProfileByKey(p.profileKey);
        const qs = prof?.questions?.length || 0;
        const decSub = p.profileKey ? `${p.profileKey}${qs ? ` · ${t('pipe.cvQuestions', { n: qs })}` : ''}` : t('pipe.pickProfileSub');
        const uses = ctx.uses.get(p.profileKey) || 0;
        const decMeta = uses > 1 ? `<span class="pc-tag is-reuse" title="${esc(t('pipe.cvReuseTitle'))}">${esc(t('pipe.cvReuse', { n: uses }))}</span>` : '';
        const matchMeta = p.profileKey ? window.inputMatch.tag(null) : '';
        const ancestors = new Set();
        if (p.profileKey) ancestors.add(p.profileKey);
        html += `<div class="pc-trunk">
          ${stepNodeHtml('input', inSub, srcName, `1 · ${t('pipe.cvInput')}`, { issue: ctx.issues.get('step:input'), meta: p.input?.newOnly?.enabled ? `<span class="pc-tag">${esc(t('pipe.cvNewOnly'))}</span>` : '' })}
          ${wireHtml(recCount != null ? t('pipe.recordsCountUnit', { n: recCount }) : '')}
          ${ctx.detail
            ? detailPreprocessNodesHtml(p, ctx.issues.get('step:preprocess'))
            : stepNodeHtml('preprocess', preSub, preActive ? t('pipe.cvPreOn') : t('pipe.cvPreOff'), `${preLlmOn ? '✦ ' : ''}2 · ${t('pipe.cvPre')}`, { ai: preLlmOn, issue: ctx.issues.get('step:preprocess') })}
          ${wireHtml()}
          ${stepNodeHtml('decision', decSub, prof?.name || profileDisplayName(p.profileKey) || t('pipe.pickProfile'), `3 · ${t('pipe.cvDecision')}`, { ai: true, warn: !p.profileKey, meta: matchMeta + decMeta, issue: ctx.issues.get('step:decision') })}
          ${ctx.detail ? '' : wireHtml('', 'is-fan-in')}
        </div>`;
        html += ctx.detail
          ? detailRouteDecisionTreeHtml(p.postActions || [], p.profileKey, '', { ...ctx, ancestors })
          : fanHtml(p.postActions || [], p.profileKey, '', { ...ctx, ancestors });
      }
    } else {
      const path = pState.canvasRoot;
      const key = `action:${path}`;
      html += `<div class="pc-trunk">
        <button type="button" class="pc-node pc-act is-profile is-ai ${selKey(pState.sel) === key ? 'is-selected' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('action', '${jsAttr(esc(path))}')">
          <span class="pc-node-kicker judge-mark">${esc(t('pipe.cvEntered'))}</span>
          <span class="pc-node-title">${esc(nodeTitleFor(rootAct))}</span>
          ${rootAct.description ? `<span class="pc-node-sub">${esc(rootAct.description)}</span>` : ''}
          ${memoHtml(rootAct.note)}
        </button>
        ${ctx.detail ? '' : wireHtml('', 'is-fan-in')}
      </div>`;
      const anc = ancestorProfilesOf(path);
      html += ctx.detail
        ? detailRouteDecisionTreeHtml(rootAct.postActions || [], rootAct.targetProfileKey, path, { ...ctx, ancestors: anc, headerClick: `selectPipelineNode('action', '${jsAttr(esc(path))}')` })
        : fanHtml(rootAct.postActions || [], rootAct.targetProfileKey, path, { ...ctx, ancestors: anc, fanTitle: true });
    }

    host.innerHTML = ctx.detail ? `<div class="pc-detail-root">${html}</div>` : html;
    if (previewHost) return;
    window.inputMatch.refresh();
    applyCanvasZoom(host);
    const enabled = {
      script: p.preprocess?.enabled || p.input?.sourceType === 'script',
      llm: p.preprocess?.llm?.enabled,
      template: p.preprocess?.contextTemplate?.trim()
    };
    document.querySelectorAll('.pre-tabs button').forEach(btn => {
      const on = !!enabled[btn.dataset.pre];
      btn.classList.toggle('configured', on);
      btn.title = t(on ? 'pipe.preTabOn' : 'pipe.preTabOff');
    });
    renderTemplateFieldChips();
    renderStepNoteFields();
    // Keep the trunk centred until the user scrolls the canvas themselves (profiles load later and widen it).
    if (pState.centerPending) {
      const scroll = document.getElementById('pipeCanvasScroll');
      const trunk = host.querySelector('.pc-trunk');
      if (scroll && trunk) {
        scroll.scrollTop = 0;
        if (isFlowLr()) {
          // Left to right: fit the width only, so extra branches scroll down instead of
          // shrinking. Below 90% the nodes fold to two lines first; if even that does
          // not fit at a readable size, a flow nobody has chosen the diagram for yet
          // opens in the list view instead of shrinking. Picking Flow, or switching
          // the direction, is choosing the diagram: it then stays, folded, scrolling.
          const fitW = () => Math.floor((scroll.clientWidth - 16) / measureCanvas(host, pState.canvasCompact).w * 100) / 100;
          pState.canvasCompact = false;
          pState.zoom = Math.min(1, fitW());
          if (pState.canvasDetail) {
            if (pState.zoom < ZOOM_MIN) pState.zoom = ZOOM_MIN;
            applyCanvasZoom(host);
          } else {
            if (pState.zoom < ZOOM_MIN) {
              pState.canvasCompact = true;
              pState.zoom = Math.min(1, fitW());
            }
            if (pState.zoom < ZOOM_MIN) {
              pState.zoom = ZOOM_MIN;
              applyCanvasZoom(host);
              if (pState.listSettledKey !== `${pState.currentKey}|${pState.canvasRoot}|${pState.flowDir}`) openCanvasInList();
            } else {
              applyCanvasZoom(host);
            }
          }
          updateZoomLabel();
          scroll.scrollLeft = 0;
        }
        const tr = trunk.getBoundingClientRect();
        const sr = scroll.getBoundingClientRect();
        if (isFlowLr()) scroll.scrollTop += (tr.top + tr.height / 2) - (sr.top + scroll.clientHeight / 2);
        else scroll.scrollLeft += (tr.left + tr.width / 2) - (sr.left + scroll.clientWidth / 2);
      }
    }
    renderCanvasCrumbs();
    renderPrecheck(issues);
    installDetailVarTrace(host);
    if (ctx.detail && (pState.pinnedVar || pState.hoveredVar)) requestAnimationFrame(applyVarTrace);
    requestAnimationFrame(updatePipelineMinimap);
  }

  function installDetailVarTrace(host) {
    if (!host || host.dataset.varTraceReady) return;
    host.dataset.varTraceReady = '1';
    host.addEventListener('mouseover', e => {
      if (!pState.canvasDetail) return;
      const el = e.target.closest('[data-var], [data-var-src]');
      const key = el ? (el.getAttribute('data-var') || el.getAttribute('data-var-src') || '') : '';
      if (key === pState.hoveredVar) return;
      pState.hoveredVar = key;
      applyVarTrace();
    });
    host.addEventListener('mouseout', e => {
      if (!pState.hoveredVar) return;
      const to = e.relatedTarget?.closest?.('[data-var], [data-var-src]');
      const toKey = to ? (to.getAttribute('data-var') || to.getAttribute('data-var-src') || '') : '';
      if (toKey === pState.hoveredVar) return;
      pState.hoveredVar = toKey;
      applyVarTrace();
    });
    host.addEventListener('click', e => {
      if (!pState.canvasDetail) return;
      const pill = e.target.closest('.pc-var-pill[data-var]');
      if (pill) {
        e.stopPropagation();
        e.preventDefault();
        const key = pill.getAttribute('data-var') || '';
        pState.pinnedVar = pState.pinnedVar === key ? '' : key;
        applyVarTrace();
        return;
      }
      if (pState.pinnedVar && !e.target.closest('[data-var-src]')) {
        pState.pinnedVar = '';
        applyVarTrace();
      }
    });
  }

  function applyVarTrace() {
    const host = document.getElementById('pipeCanvas');
    if (!host) return;
    host.querySelectorAll('.is-var-hot, .is-var-linked, .is-var-pinned').forEach(el => {
      el.classList.remove('is-var-hot', 'is-var-linked', 'is-var-pinned');
    });
    let svg = host.querySelector(':scope > .pc-var-links');
    const active = pState.canvasDetail ? (pState.hoveredVar || pState.pinnedVar) : '';
    host.classList.toggle('is-var-tracing', !!active);
    if (!active) {
      if (svg) svg.innerHTML = '';
      return;
    }
    const isPinned = !!pState.pinnedVar && active === pState.pinnedVar;
    const targets = [...host.querySelectorAll('.pc-var-pill[data-var]')].filter(el => el.getAttribute('data-var') === active);
    let src = null;
    if (active.startsWith('q:')) {
      src = [...host.querySelectorAll('[data-var-src]')].find(el => el.getAttribute('data-var-src') === active) || null;
    } else if (active.startsWith('in:')) {
      src = host.querySelector('[data-var-src-input="1"]') || host.querySelector('[data-node="step:input"]');
    }
    if (src) {
      src.classList.add('is-var-hot');
      if (isPinned) src.classList.add('is-var-pinned');
    }
    for (const el of targets) {
      el.classList.add('is-var-hot');
      if (isPinned) el.classList.add('is-var-pinned');
      el.closest('.pc-gate-node')?.classList.add('is-var-linked');
    }

    if (!svg) {
      svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
      svg.setAttribute('class', 'pc-var-links');
      svg.setAttribute('aria-hidden', 'true');
      host.appendChild(svg);
    }
    const cr = host.getBoundingClientRect();
    const w = host.scrollWidth || host.offsetWidth || 1;
    const h = host.scrollHeight || host.offsetHeight || 1;
    const sxScale = (cr.width / (host.offsetWidth || 1)) || 1;
    const syScale = (cr.height / (host.offsetHeight || 1)) || 1;
    svg.setAttribute('width', String(w));
    svg.setAttribute('height', String(h));
    svg.setAttribute('viewBox', `0 0 ${w} ${h}`);

    const rectOf = el => {
      const r = el.getBoundingClientRect();
      return {
        x: (r.left - cr.left) / sxScale,
        y: (r.top - cr.top) / syScale,
        w: r.width / sxScale,
        h: r.height / syScale
      };
    };

    const isQ = active.startsWith('q:');
    const toneClass = isQ ? 'is-q' : 'is-input';
    const parts = [
      `<defs>
        <marker id="pcVarArrowQ" viewBox="0 0 8 8" refX="6" refY="4" markerWidth="6" markerHeight="6" orient="auto">
          <path d="M0,1 L7,4 L0,7 z" class="pc-var-arrow is-q"></path>
        </marker>
        <marker id="pcVarArrowIn" viewBox="0 0 8 8" refX="6" refY="4" markerWidth="6" markerHeight="6" orient="auto">
          <path d="M0,1 L7,4 L0,7 z" class="pc-var-arrow is-input"></path>
        </marker>
      </defs>`
    ];

    if (src && targets.length) {
      const sr = rectOf(src);
      const marker = isQ ? 'url(#pcVarArrowQ)' : 'url(#pcVarArrowIn)';
      for (const el of targets) {
        const tr = rectOf(el);
        let x1, y1, x2, y2, cx1, cy1, cx2, cy2;
        if (isQ) {
          // Question node -> variable pill: curve down from bottom of question node to left/top of pill
          x1 = sr.x + sr.w / 2;
          y1 = sr.y + sr.h;
          x2 = tr.x;
          y2 = tr.y + tr.h / 2;
          const dy = Math.max(32, Math.abs(y2 - y1) * 0.45);
          cx1 = x1;
          cy1 = y1 + dy;
          cx2 = x2 - Math.min(72, Math.max(28, Math.abs(x2 - x1) * 0.45));
          cy2 = y2;
        } else {
          // Input / preprocess -> variable pill: sweep gently along the left margin so it doesn't cross text
          x1 = sr.x;
          y1 = sr.y + sr.h / 2;
          x2 = tr.x;
          y2 = tr.y + tr.h / 2;
          const bend = Math.min(110, Math.max(44, Math.abs(y2 - y1) * 0.18));
          const leftX = Math.min(x1, x2) - bend;
          cx1 = leftX;
          cy1 = y1 + (y2 - y1) * 0.2;
          cx2 = leftX;
          cy2 = y2 - (y2 - y1) * 0.15;
        }
        parts.push(`<circle class="pc-var-origin ${toneClass}" cx="${x1.toFixed(1)}" cy="${y1.toFixed(1)}" r="3.5"></circle>`);
        parts.push(`<path class="pc-var-curve ${toneClass}" d="M ${x1.toFixed(1)} ${y1.toFixed(1)} C ${cx1.toFixed(1)} ${cy1.toFixed(1)}, ${cx2.toFixed(1)} ${cy2.toFixed(1)}, ${x2.toFixed(1)} ${y2.toFixed(1)}" marker-end="${marker}"></path>`);
      }
    }
    svg.innerHTML = parts.join('');
  }

  function renderCanvasCrumbs() {
    const el = document.getElementById('pipeCanvasCrumbs');
    if (!el) return;
    const parts = [`<button type="button" class="pipe-crumb ${pState.canvasRoot ? '' : 'is-current'}" onclick="enterPipelineCanvas('')">${esc(t('pipe.cvRoot'))}</button>`];
    const segs = String(pState.canvasRoot || '').split('.').filter(s => s !== '');
    for (let i = 1; i <= segs.length; i++) {
      const path = segs.slice(0, i).join('.');
      if (isBranchNodePath(path)) {
        const b = getBranchByPath(path);
        if (!b) continue;
        const cur = i === segs.length;
        parts.push(`<span class="pipe-crumb-sep">›</span><button type="button" class="pipe-crumb ${cur ? 'is-current' : ''}" onclick="enterPipelineCanvas(''); selectPipelineNode('branch', '${jsAttr(esc(path))}')">${esc(b.label || b.id)}</button>`);
        continue;
      }
      const a = getActionByPath(path);
      if (!a) continue;
      const cur = i === segs.length;
      parts.push(`<span class="pipe-crumb-sep">›</span><button type="button" class="pipe-crumb ${cur ? 'is-current' : ''}" onclick="enterPipelineCanvas('${jsAttr(esc(path))}')">↗ ${esc(profileDisplayName(a.targetProfileKey))}</button>`);
    }
    if (pState.trail) {
      parts.push(`<span class="pipe-trail-pill">${esc(t('pipe.trailOnCanvas', { id: pState.trail.label }))} <button type="button" class="pc-mini" aria-label="${esc(t('common.close'))}" title="${esc(t('common.close'))}" onclick="clearPipelineTrail()">✕</button></span>`);
    }
    el.innerHTML = parts.join('');
  }

  /* ---------- minimap (rule D) ---------- */

  function updatePipelineMinimap() {
    const scroll = document.getElementById('pipeCanvasScroll');
    const host = document.getElementById('pipeCanvas');
    const map = document.getElementById('pipeMinimap');
    const inner = document.getElementById('pipeMinimapInner');
    const view = document.getElementById('pipeMinimapView');
    if (!scroll || !host || !map || !inner || !view) return;
    if (host.closest('.is-list:not(.is-fullscreen)')) return;
    const sw = scroll.scrollWidth;
    const sh = scroll.scrollHeight;
    // Only worth showing when a real part of the flow is out of view (the frame would cover <90% of the map).
    const overflow = scroll.clientWidth / sw < 0.9 || scroll.clientHeight / sh < 0.9;
    map.classList.toggle('hidden', !overflow || pState.view !== 'canvas');
    if (!overflow) return;
    const scale = Math.min(150 / sw, 90 / sh);
    pState.minimapScale = scale;
    map.style.width = `${Math.ceil(sw * scale)}px`;
    map.style.height = `${Math.ceil(sh * scale)}px`;
    inner.innerHTML = host.innerHTML;
    inner.style.width = `${Math.ceil(sw / pState.zoom)}px`;
    inner.style.transform = `scale(${scale * pState.zoom})`;
    placeMinimapView();
  }

  /** Position the viewport rectangle inside the minimap, clamped so its border never gets clipped. */
  function placeMinimapView() {
    const scroll = document.getElementById('pipeCanvasScroll');
    const map = document.getElementById('pipeMinimap');
    const view = document.getElementById('pipeMinimapView');
    const scale = pState.minimapScale;
    if (!scroll || !map || !view || !scale) return;
    const mapW = map.clientWidth;
    const mapH = map.clientHeight;
    const w = Math.min(mapW, scroll.clientWidth * scale);
    const h = Math.min(mapH, scroll.clientHeight * scale);
    view.style.width = `${w}px`;
    view.style.height = `${h}px`;
    view.style.left = `${Math.max(0, Math.min(mapW - w, scroll.scrollLeft * scale))}px`;
    view.style.top = `${Math.max(0, Math.min(mapH - h, scroll.scrollTop * scale))}px`;
  }

  function onPipelineMinimapClick(ev) {
    const map = document.getElementById('pipeMinimap');
    const scroll = document.getElementById('pipeCanvasScroll');
    if (!map || !scroll || !pState.minimapScale) return;
    const rect = map.getBoundingClientRect();
    const x = (ev.clientX - rect.left) / pState.minimapScale;
    const y = (ev.clientY - rect.top) / pState.minimapScale;
    scroll.scrollTo({ left: x - scroll.clientWidth / 2, top: y - scroll.clientHeight / 2 });
  }

  /* ---------- drag to reorder / move between routes ---------- */

  function onPipelineCanvasDragStart(ev, path) {
    ev.stopPropagation();
    pState.dragPath = path;
    ev.dataTransfer.effectAllowed = 'move';
    try { ev.dataTransfer.setData('text/plain', path); } catch { /* ignore */ }
    ev.currentTarget.classList.add('is-dragging');
  }

  function onPipelineCanvasDragEnd(ev) {
    ev.currentTarget?.classList?.remove('is-dragging');
    pState.dragPath = null;
    document.querySelectorAll('#pipeCanvas .is-drop-target').forEach(el => el.classList.remove('is-drop-target'));
  }

  function onPipelineCanvasDragOver(ev, parentPath) {
    if (pState.dragPath == null) return;
    if (parentPathOf(pState.dragPath) !== parentPath) return;
    ev.preventDefault();
    ev.stopPropagation();
    ev.dataTransfer.dropEffect = 'move';
    document.querySelectorAll('#pipeCanvas .is-drop-target').forEach(el => el.classList.remove('is-drop-target'));
    ev.currentTarget.classList.add('is-drop-target');
  }

  function onPipelineCanvasDrop(ev, kind, target, routeId = '') {
    const from = pState.dragPath;
    pState.dragPath = null;
    document.querySelectorAll('#pipeCanvas .is-drop-target').forEach(el => el.classList.remove('is-drop-target'));
    if (from == null) return;
    ev.preventDefault();
    ev.stopPropagation();
    const parent = parentPathOf(from);
    const { list, idx } = getActionListAndIndex(from);
    if (!list || idx < 0) return;
    const act = list[idx];
    let newPath = from;
    if (kind === 'action') {
      if (parentPathOf(target) !== parent || target === from) return;
      const toIdx = Number(String(target).split('.').pop());
      const toAct = list[toIdx];
      list.splice(idx, 1);
      const insertAt = list.indexOf(toAct);
      list.splice(insertAt < 0 ? list.length : insertAt, 0, act);
      act.trigger = toAct.trigger || 'route';
      act.routeId = toAct.routeId || '';
      newPath = parent ? `${parent}.${list.indexOf(act)}` : String(list.indexOf(act));
    } else if (kind === 'route' || kind === 'complete') {
      if (target !== parent) return;
      act.trigger = kind === 'complete' ? 'complete' : 'route';
      act.routeId = kind === 'complete' ? '' : routeId;
    } else {
      return;
    }
    pState.sel = { kind: 'action', path: newPath };
    applyPipelineSelection();
    updateStepperBadges();
    updatePipelineDirtyUi();
  }


  /* ---------- zoom / pan / fullscreen ---------- */

  // Never shrink below 90%: at that point the nodes fold to two lines (canvasCompact)
  // with their text counter-scaled back to at least 12px, and a flow that still does
  // not fit opens in the list view instead of becoming unreadable.
  const ZOOM_MIN = 0.9;
  const ZOOM_MAX = 1.6;

  function applyCanvasZoom(host = document.getElementById('pipeCanvas')) {
    if (!host) return;
    host.style.zoom = String(pState.zoom);
    host.classList.toggle('is-compact', !!pState.canvasCompact);
    host.style.setProperty('--pc-zoom', String(pState.zoom));
  }

  /* A flow too wide to read at 90% even folded opens in the list view. The choice is
     not saved as the user's view preference, and picking Flow again afterwards (or
     switching the direction) stays on the diagram (folded, scrolling) for this pipeline. */
  function openCanvasInList() {
    const studio = document.getElementById('pipeStudio');
    if (!studio || studio.classList.contains('is-list')) return;
    pState.listSettledKey = `${pState.currentKey}|${pState.canvasRoot}|${pState.flowDir}`;
    setPipelineView('list', { persist: false });
    showToast(t('pipe.cvListInstead'));
  }

  function updateZoomLabel() {
    const el = document.getElementById('pipeZoomLabel');
    if (el) el.textContent = `${Math.round(pState.zoom * 100)}%`;
  }

  /** Change zoom keeping the content point under (clientX, clientY) fixed; defaults to the view centre. */
  function setPipelineZoom(z, clientX, clientY) {
    const scroll = document.getElementById('pipeCanvasScroll');
    const host = document.getElementById('pipeCanvas');
    if (!scroll || !host) return;
    const next = Math.min(ZOOM_MAX, Math.max(ZOOM_MIN, Math.round(z * 100) / 100));
    const prev = pState.zoom;
    if (next === prev) { updateZoomLabel(); return; }
    const sr = scroll.getBoundingClientRect();
    const ax = (clientX ?? sr.left + scroll.clientWidth / 2) - sr.left;
    const ay = (clientY ?? sr.top + scroll.clientHeight / 2) - sr.top;
    const cx = (scroll.scrollLeft + ax) / prev;
    const cy = (scroll.scrollTop + ay) / prev;
    pState.zoom = next;
    pState.canvasCompact = next <= ZOOM_MIN;
    applyCanvasZoom(host);
    scroll.scrollLeft = cx * next - ax;
    scroll.scrollTop = cy * next - ay;
    pState.centerPending = false;
    updateZoomLabel();
    requestAnimationFrame(updatePipelineMinimap);
  }

  function zoomPipelineCanvas(dir) {
    setPipelineZoom(pState.zoom * (dir > 0 ? 1.2 : 1 / 1.2));
  }

  function resetPipelineZoom() {
    pState.canvasCompact = false;
    applyCanvasZoom();
    setPipelineZoom(1);
  }

  function measureCanvas(host, compact = false) {
    host.style.zoom = '1';
    host.classList.toggle('is-compact', !!compact);
    // Folded text is counter-scaled by the zoom it will render at; measure with the
    // largest counter-scale (at the 90% floor) so the fit stays conservative.
    host.style.setProperty('--pc-zoom', compact ? String(ZOOM_MIN) : '1');
    host.style.minWidth = '0';
    host.style.minHeight = '0';
    const size = { w: host.scrollWidth, h: host.scrollHeight };
    host.style.minWidth = '';
    host.style.minHeight = '';
    return size;
  }

  /** The list view keeps its own layout, so the direction only applies to the diagram. */
  function isFlowLr() {
    return pState.flowDir === 'lr' && !document.querySelector('#pipeStudio.is-list:not(.is-fullscreen)');
  }

  function markFlowDir() {
    const studio = document.getElementById('pipeStudio');
    studio.classList.toggle('is-flow-lr', pState.flowDir === 'lr');
    studio.classList.toggle('is-detail', !!pState.canvasDetail);
    markChoice('#pipeFlowDir button', 'flowDir', pState.flowDir);
    const detailBtn = document.getElementById('pipeDetailBtn');
    if (detailBtn) {
      detailBtn.classList.toggle('active', !!pState.canvasDetail);
      detailBtn.setAttribute('aria-pressed', String(!!pState.canvasDetail));
    }
  }

  function togglePipelineCanvasDetail() {
    pState.canvasDetail = !pState.canvasDetail;
    pState.hoveredVar = '';
    pState.pinnedVar = '';
    localStorage.setItem('ds.pipeDetail', pState.canvasDetail ? '1' : '0');
    pState.canvasCompact = false;
    pState.centerPending = true;
    markFlowDir();
    renderPipelineCanvas();
  }

  function setPipelineFlowDir(dir) {
    pState.flowDir = dir === 'lr' ? 'lr' : 'tb';
    // Switching the direction is choosing the diagram in that direction, so the
    // too-wide fallback must not take it away and open the list instead.
    pState.listSettledKey = `${pState.currentKey}|${pState.canvasRoot}|${pState.flowDir}`;
    localStorage.setItem('ds.pipeFlowDir', pState.flowDir);
    pState.zoom = 1;
    pState.canvasCompact = false;
    pState.centerPending = true;
    markFlowDir();
    updateZoomLabel();
    renderPipelineCanvas();
  }

  function fitPipelineCanvas() {
    const scroll = document.getElementById('pipeCanvasScroll');
    const host = document.getElementById('pipeCanvas');
    if (!scroll || !host) return;
    // Measure the content itself at 100%: the canvas stretches to the viewport (min-width: 100%),
    // so measuring it while zoomed out would shrink the result a little more on every click.
    // If fitting would shrink below 90%, fold the nodes to two lines and measure again;
    // if it still does not fit at a readable size, open the list view instead.
    const fitZoom = compact => {
      const { w, h } = measureCanvas(host, compact);
      return Math.floor(Math.min(1, (scroll.clientWidth - 16) / w, (scroll.clientHeight - 16) / h) * 100) / 100;
    };
    pState.canvasCompact = false;
    pState.zoom = fitZoom(false);
    if (pState.canvasDetail) {
      if (pState.zoom < ZOOM_MIN) pState.zoom = ZOOM_MIN;
      applyCanvasZoom(host);
    } else {
      if (pState.zoom < ZOOM_MIN) {
        pState.canvasCompact = true;
        pState.zoom = fitZoom(true);
      }
      const tooWide = pState.zoom < ZOOM_MIN;
      if (tooWide) pState.zoom = ZOOM_MIN;
      applyCanvasZoom(host);
      if (tooWide) openCanvasInList();
    }
    scroll.scrollTop = isFlowLr() ? Math.max(0, (scroll.scrollHeight - scroll.clientHeight) / 2) : 0;
    scroll.scrollLeft = isFlowLr() ? 0 : Math.max(0, (scroll.scrollWidth - scroll.clientWidth) / 2);
    pState.centerPending = false;
    updateZoomLabel();
    requestAnimationFrame(updatePipelineMinimap);
  }

  function setPipelineFullscreen(on) {
    pState.fullscreen = !!on;
    document.getElementById('pipeStudio')?.classList.toggle('is-fullscreen', pState.fullscreen);
    document.body.classList.toggle('pipe-fullscreen-open', pState.fullscreen);
    const btn = document.getElementById('pipeFullscreenBtn');
    if (btn) {
      btn.title = t(pState.fullscreen ? 'pipe.cvExitFullscreen' : 'pipe.cvFullscreen');
      btn.setAttribute('aria-pressed', String(pState.fullscreen));
      btn.classList.toggle('is-on', pState.fullscreen);
    }
    if (document.getElementById('pipeStudio').classList.contains('is-list') && isBranchedPipeline()) {
      renderPipelineCanvas();
    }
    requestAnimationFrame(updatePipelineMinimap);
  }

  function togglePipelineFullscreen() {
    setPipelineFullscreen(!pState.fullscreen);
  }

  function installCanvasViewport() {
    const scroll = document.getElementById('pipeCanvasScroll');
    if (!scroll || scroll.dataset.viewportReady) return;
    scroll.dataset.viewportReady = '1';
    installResultsResize();
    // Only collapse auto-opened results when the editor needs the space.
    document.getElementById('pipeInspector').addEventListener('input', ev => {
      const pane = ev.currentTarget;
      if (pState.autoDrawer && !pState.abortController && pane.scrollHeight > pane.clientHeight) {
        setPipelineDrawerOpen(false);
      }
    });
    // Ctrl / Cmd + wheel (and trackpad pinch) zooms around the cursor; plain wheel scrolls as usual.
    scroll.addEventListener('wheel', ev => {
      if (!(ev.ctrlKey || ev.metaKey) || scroll.closest('.is-list:not(.is-fullscreen)')) return;
      ev.preventDefault();
      setPipelineZoom(pState.zoom * Math.exp(-ev.deltaY * 0.0025), ev.clientX, ev.clientY);
    }, { passive: false });
    // Drag on empty canvas space to pan.
    scroll.addEventListener('pointerdown', ev => {
      if (ev.button !== 0 && ev.button !== 1) return;
      if (ev.button === 0 && ev.target.closest('button, input, select, textarea, a, [draggable="true"], .pc-chip')) return;
      pState.pan = { x: ev.clientX, y: ev.clientY, l: scroll.scrollLeft, t: scroll.scrollTop, id: ev.pointerId };
      scroll.setPointerCapture(ev.pointerId);
      scroll.classList.add('is-panning');
      ev.preventDefault();
    });
    scroll.addEventListener('pointermove', ev => {
      const p = pState.pan;
      if (!p || p.id !== ev.pointerId) return;
      scroll.scrollLeft = p.l - (ev.clientX - p.x);
      scroll.scrollTop = p.t - (ev.clientY - p.y);
    });
    const endPan = ev => {
      if (!pState.pan || pState.pan.id !== ev.pointerId) return;
      pState.pan = null;
      scroll.classList.remove('is-panning');
    };
    scroll.addEventListener('pointerup', endPan);
    scroll.addEventListener('pointercancel', endPan);
    document.addEventListener('keydown', ev => {
      const studio = document.getElementById('pipeStudio');
      if (!studio.getClientRects().length || ev.isComposing || ev.repeat || ev.defaultPrevented) return;
      if (ev.ctrlKey && !ev.altKey && !ev.shiftKey && (ev.code === 'Backquote' || ev.key === '`')
          && !pState.fullscreen && !document.querySelector('.modal-backdrop:not(.hidden)')) {
        ev.preventDefault();
        togglePipelineDrawer();
        return;
      }
      if (ev.key !== 'Escape') return;
      if (!pState.fullscreen) {
        if (document.querySelector('#pipeDrawer.is-expanded') && !document.querySelector('.modal-backdrop:not(.hidden)')) {
          toggleResultsSize(false);
          return;
        }
        if (studio.classList.contains('is-focusing') && !document.querySelector('.modal-backdrop:not(.hidden)')) togglePipelineFocus();
        return;
      }
      if (document.querySelector('.modal-backdrop:not(.hidden)')) return;
      setPipelineFullscreen(false);
    });
    updateZoomLabel();
  }

  /* ---------- pre-run check ---------- */

  function collectPipelineIssues() {
    const p = pState.pipeline;
    const issues = [];
    const push = (level, text, node, scope = 'all') => issues.push({ level, text, node, scope });
    const srcType = p.input?.sourceType || 'folder';
    if (srcType === 'folder' && !p.input?.folderPath && !pState.inlineFiles.length) {
      push('error', t('pipe.chkNoFolder'), { kind: 'step', step: 'input' }, 'input');
    } else if (srcType === 'files' && !(p.input?.filePaths?.length) && !pState.inlineFiles.length) {
      push('error', t('pipe.chkNoFiles'), { kind: 'step', step: 'input' }, 'input');
    } else if (srcType === 'previous-run' && !p.input?.previousRunId) {
      push('error', t('pipe.chkNoPrevRun'), { kind: 'step', step: 'input' }, 'input');
    } else if (srcType === 'connector') {
      connectorIssueTexts(p.input?.connector, 'input').forEach(text => push('error', text, { kind: 'step', step: 'input' }, 'input'));
    }
    if ((srcType === 'script' || p.preprocess?.enabled) && !(p.preprocess?.script || '').trim()) {
      push('error', t('pipe.chkNoPreScript'), { kind: 'step', step: 'preprocess', field: 'script' }, 'input');
    }
    if (p.preprocess?.llm?.enabled && !(p.preprocess?.llm?.prompt || '').trim()) {
      push('error', t('pipe.chkNoPreLlmPrompt'), { kind: 'step', step: 'preprocess', field: 'prompt' }, 'input');
    }
    if (pState.preLlmSchemaInvalid) {
      push('error', t('pipe.chkBadPreLlmSchema'), { kind: 'step', step: 'preprocess', field: 'schema' }, 'input');
    }
    const items = getAllProfileItems();
    const walk = (list, profKey, prefix, ancestors, isSkip = false) => {
      const routes = getProfileByKey(profKey)?.routes || [];
      (list || []).forEach((a, i) => {
        const path = prefix ? `${prefix}.${i}` : String(i);
        if (a.enabled === false || (a.actionType || 'none') === 'none') return;
        const node = { kind: 'action', path };
        if (!isSkip && routes.length && (a.trigger || 'route') === 'route' && !routes.some(r => r.id.toLowerCase() === (a.routeId || '').toLowerCase())) {
          push('warn', t('pipe.chkRouteMismatch', { route: a.routeId || '(empty)' }), node);
        }
        if (a.actionType === 'profile') {
          if (!a.targetProfileKey) {
            push('error', t('pipe.chkNoTarget'), node);
          } else if (ancestors.has(a.targetProfileKey)) {
            push('error', t('pipe.chkCycle', { profile: profileDisplayName(a.targetProfileKey) }), node);
          } else if (items.length && !items.some(it => it.key === a.targetProfileKey)) {
            push('error', t('pipe.chkProfileMissing', { key: a.targetProfileKey }), node);
          } else {
            const next = new Set(ancestors);
            next.add(a.targetProfileKey);
            walk(a.postActions, a.targetProfileKey, path, next, false);
          }
        } else if (a.actionType === 'script' && !(a.script || '').trim()) {
          push('error', t('pipe.chkNoScriptAction'), node);
        } else {
          checkAiAction(a, node, push);
        }
      });
    };

    const condHasQuestion = c => {
      if (!c) return false;
      if (!c.input && c.question) return true;
      return [...(c.all || []), ...(c.any || [])].some(condHasQuestion);
    };
    const condIsEmpty = c => {
      if (!c) return true;
      if (c.isDefault) return false;
      if (Array.isArray(c.all) && c.all.length) return c.all.some(condIsEmpty);
      if (Array.isArray(c.any) && c.any.length) return c.any.some(condIsEmpty);
      return !(c.input || '').trim();
    };

    if (isBranchedPipeline(p)) {
      const branches = p.branches || [];
      const enabledBranches = branches.filter(b => b.enabled !== false);
      if (!enabledBranches.length) {
        push('error', t('pipe.chkNoEnabledBranch'), { kind: 'step', step: 'decision' });
      }
      const seenIds = new Set();
      branches.forEach((b, bi) => {
        const bp = `b${bi}`;
        const node = { kind: 'branch', path: bp };
        const name = b.label || b.id || `#${bi + 1}`;
        const idLow = (b.id || '').trim().toLowerCase();
        if (idLow) {
          if (seenIds.has(idLow)) push('error', t('pipe.chkBranchDupId', { id: b.id }), node);
          else seenIds.add(idLow);
        }
        if (b.enabled === false) return;
        if (condIsEmpty(b.condition)) {
          push('warn', t('pipe.chkBranchNoCond', { name }), node);
        } else if (condHasQuestion(b.condition)) {
          push('error', t('pipe.chkBranchQuestionRef', { name }), node);
        }
        const anc = new Set();
        if (b.profileKey) {
          if (items.length && !items.some(it => it.key === b.profileKey)) {
            push('error', t('pipe.chkBranchMissingProfile', { name, key: b.profileKey }), node);
          }
          anc.add(b.profileKey);
        } else if (b.needsProfile) {
          push('error', t('pipe.chkBranchNoProfile', { name }), node);
        }
        walk(b.postActions, b.profileKey || '', bp, anc, branchSkipsAi(b));
      });
      // Walk top-level complete actions preserving original indexes for accurate node paths:
      (p.postActions || []).forEach((a, i) => {
        if (a.trigger !== 'complete' || a.enabled === false || (a.actionType || 'none') === 'none') return;
        const path = String(i);
        const node = { kind: 'action', path };
        if (a.actionType === 'profile') {
          if (!a.targetProfileKey) push('error', t('pipe.chkNoTarget'), node);
          else if (items.length && !items.some(it => it.key === a.targetProfileKey)) push('error', t('pipe.chkProfileMissing', { key: a.targetProfileKey }), node);
          else walk(a.postActions, a.targetProfileKey, path, new Set([a.targetProfileKey]), false);
        } else if (a.actionType === 'script' && !(a.script || '').trim()) {
          push('error', t('pipe.chkNoScriptAction'), node);
        } else {
          checkAiAction(a, node, push);
        }
      });
      return issues;
    }

    if (!p.profileKey) {
      push('error', t('pipe.chkNoProfile'), { kind: 'step', step: 'decision' });
    } else if (items.length && !items.some(it => it.key === p.profileKey)) {
      push('error', t('pipe.chkProfileMissing', { key: p.profileKey }), { kind: 'step', step: 'decision' });
    }
    const anc = new Set();
    if (p.profileKey) anc.add(p.profileKey);
    walk(p.postActions, p.profileKey, '', anc, false);
    return issues;
  }

  function renderPrecheck(issues = collectPipelineIssues()) {
    issues = [...issues, ...window.inputMatch.issues().map(i => ({ level: 'warn', ...i }))];
    const btn = document.getElementById('pipePrecheckBtn');
    const pop = document.getElementById('pipePrecheckPopover');
    if (!btn || !pop) return;
    const e = issues.filter(i => i.level === 'error').length;
    const w = issues.length - e;
    btn.className = `pipe-precheck ${e ? 'is-error' : w ? 'is-warn' : 'is-ok'}`;
    btn.textContent = issues.length ? t('pipe.chkSummary', { e, w }) : t('pipe.chkOk');
    pop.innerHTML = `
      <div class="pipe-precheck-title">${esc(t('pipe.chkTitle'))}</div>
      ${issues.length ? issues.map((it, i) => `
        <button type="button" class="pipe-precheck-item is-${it.level}" onclick="focusPipelineIssue(${i})">
          <span class="pc-issue is-${it.level}">${it.level === 'error' ? '!' : '⚠'}</span>
          <span>${esc(it.text)}</span>
        </button>`).join('') : `<p class="muted small">${esc(t('pipe.chkAllGood'))}</p>`}`;
    pState.lastIssues = issues;
  }

  function togglePrecheckPopover(force) {
    const pop = document.getElementById('pipePrecheckPopover');
    if (!pop) return;
    const open = force ?? pop.classList.contains('hidden');
    if (open) toggleResultsSize(false);
    if (open && pop.closest('.is-focusing')) togglePipelineFocus();
    pop.classList.toggle('hidden', !open);
  }

  function focusPipelineIssue(i) {
    const it = pState.lastIssues?.[i];
    if (!it) return;
    togglePrecheckPopover(false);
    if (pState.view !== 'canvas') setPipelineView('canvas');
    if (it.node.kind === 'branch') {
      pState.canvasRoot = '';
      selectPipelineNode('branch', it.node.path);
    } else if (it.node.kind === 'action') {
      // Make sure the node is visible: open the path and leave any unrelated "entered" view.
      const segs = it.node.path.split('.');
      if (pState.canvasRoot && !it.node.path.startsWith(pState.canvasRoot + '.') && it.node.path !== pState.canvasRoot) pState.canvasRoot = '';
      const bp = parseBranchPath(it.node.path);
      if (bp) {
        const b = getBranchByPath(`b${bp.branchIdx}`);
        if (b) { pState.canvasClosed.delete(`branch:${b.id || `b${bp.branchIdx}`}`); pState.canvasOpen.add(`branch:${b.id || `b${bp.branchIdx}`}`); }
      }
      for (let k = 1; k < segs.length; k++) {
        const ap = segs.slice(0, k).join('.');
        const a = getActionByPath(ap);
        if (a) { pState.canvasClosed.delete(a.id); pState.canvasOpen.add(ensureActionId(a, ap)); }
      }
      selectPipelineNode('action', it.node.path);
    } else {
      selectPipelineNode('step', it.node.step);
      if (it.node.field) {
        const field = it.node.field;
        showPreTab(field === 'script' ? 'script' : 'llm');
        if (field !== 'script') showLlmField(field);
        document.getElementById({ script: 'pipePreScript', prompt: 'pipePreLlmPrompt', schema: 'pipePreLlmOutputSchema' }[field]).focus();
      }
    }
    const node = document.querySelector(`#pipeCanvas [data-node="${CSS.escape(selKey(it.node))}"]`);
    if (node) flashElement(node);
  }

  /** Returns true when the run may proceed. */
  function guardPipelineRun(scope) {
    const issues = collectPipelineIssues();
    renderPrecheck(issues);
    const blocking = issues.filter(i => {
      if (i.level !== 'error') return false;
      if (scope === 'input') return i.scope === 'input';
      // "Decision" scope never runs post-actions, so their problems must not block it.
      if (scope === 'decision') return i.node.kind !== 'action';
      return true;
    });
    if (!blocking.length) return true;
    showToast(t('pipe.chkBlocked', { n: blocking.length }), true);
    // Open after the current click finishes, so the outside-click handler does not close it at once.
    setTimeout(() => togglePrecheckPopover(true), 0);
    return false;
  }

  /* ---------- view / drawer ---------- */

  function openPipelineDetails(event) {
    if (pState.emptyState || window.isUseSide?.()) return;
    event.preventDefault();
    event.stopPropagation();
    const menu = document.getElementById('pipelineMetaMenu');
    const more = document.querySelector('#pipelineWorkspace .pipe-more');
    const open = !menu.open;
    if (more) more.open = open;
    menu.open = open;
    if (open) document.getElementById('pipelineNameInput').focus();
  }

  function markChoice(selector, key, value) {
    document.querySelectorAll(selector).forEach(btn => {
      const active = btn.dataset[key] === value;
      btn.classList.toggle('active', active);
      btn.setAttribute('aria-pressed', String(active));
    });
  }

  function showPreTab(tab) {
    markChoice('.pre-tabs button', 'pre', tab);
    document.querySelectorAll('[data-pre-panel]').forEach(panel => {
      panel.classList.toggle('hidden', panel.dataset.prePanel !== tab);
    });
    if (tab === 'script') syncCodeHighlight(document.getElementById('pipePreScript'));
  }

  function showLlmField(field) {
    markChoice('.llm-tabs button', 'llm', field);
    document.querySelector('.llm-columns').dataset.field = field;
  }

  function togglePipelineFocus() {
    const studio = document.getElementById('pipeStudio');
    const on = studio.classList.toggle('is-focusing');
    const btn = document.getElementById('pipeFocus');
    btn.setAttribute('aria-pressed', String(on));
    const key = on ? 'pipe.exitFocus' : 'pipe.focus';
    btn.dataset.i18nTitle = btn.dataset.i18nAriaLabel = key;
    btn.title = t(key);
    btn.setAttribute('aria-label', btn.title);
    if (on) setPipelineDrawerOpen(false);
    else requestAnimationFrame(updatePipelineMinimap);
  }

  function setPipelineView(view, opts = {}) {
    // List uses the same selectable nodes and inspector as the diagram.
    pState.view = view === 'outline' ? 'outline' : 'canvas';
    const mode = view === 'list' ? 'list' : pState.view;
    if (opts.persist !== false) localStorage.setItem('ds.pipeView', mode);
    // Picking the diagram (not restoring it on open) settles the too-wide fallback
    // for this pipeline, so a later redraw cannot bounce it back to the list.
    if (mode !== 'list' && !opts.restore)
      pState.listSettledKey = `${pState.currentKey}|${pState.canvasRoot}|${pState.flowDir}`;
    const studio = document.getElementById('pipeStudio');
    studio.dataset.view = pState.view;
    studio.classList.toggle('is-list', mode === 'list');
    markFlowDir();
    if (pState.view === 'canvas') pState.centerPending = true;
    markChoice('.pipe-view-switch .mode-btn', 'view', mode);
    applyOpenStepsToDom();
    applyPipelineSelection();
  }

  function installResultsResize() {
    const drawer = document.getElementById('pipeDrawer');
    setupHeightResizer({
      handle: document.getElementById('pipeDrawerResize'), pane: drawer,
      container: drawer.parentElement, key: 'decision.pipelineResultsHeight', direction: -1,
      maxHeight: () => drawer.parentElement.clientHeight - 180,
      onDrag: () => { pState.autoDrawer = false; },
      onResize: () => requestAnimationFrame(updatePipelineMinimap)
    });
  }

  function toggleResultsSize(expand = !document.getElementById('pipeDrawer').classList.contains('is-expanded')) {
    document.getElementById('pipeDrawer').classList.toggle('is-expanded', expand);
    const btn = document.getElementById('pipeResultsExpand');
    btn.setAttribute('aria-pressed', String(expand));
    const key = expand ? 'pipe.restoreResults' : 'pipe.expandResults';
    btn.dataset.i18nTitle = btn.dataset.i18nAriaLabel = key;
    btn.title = t(key);
    btn.setAttribute('aria-label', btn.title);
  }

  function setPipelineDrawerOpen(open) {
    if (!open) toggleResultsSize(false);
    pState.autoDrawer = false;
    pState.drawerOpen = !!open;
    const d = document.getElementById('pipeDrawer');
    d?.classList.toggle('is-collapsed', !open);
    document.getElementById('pipeDrawerToggle')?.setAttribute('aria-expanded', String(!!open));
    if (open && (!pState.activeSubTab || pState.activeSubTab === 'setup')) switchPipelineSubTab('results');
  }

  function togglePipelineDrawer() {
    setPipelineDrawerOpen(!pState.drawerOpen);
    if (pState.drawerOpen) document.getElementById('pipeDrawer')?.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
  }

  /* ---------- template completion & sample ---------- */

  function templateFieldNames(forChain) {
    const set = new Set();
    const rec = pState.previewResult?.records?.[0] || pState.runResult?.records?.[0];
    Object.keys(rec?.fields || {}).forEach(k => set.add(k));
    (pState.runResult?.columns || []).forEach(c => set.add(c));
    document.querySelectorAll('#pipeFieldChips .pipe-field-chip').forEach(b => set.add(b.textContent.replace(/[{}]/g, '')));
    set.add('_source');
    if (forChain) ['_prevRoute', '_prevRouteLabel', '_prevProbability', '_prevProfileKey'].forEach(k => set.add(k));
    return [...set].filter(Boolean);
  }

  function tplTargetOf(el) {
    if (!el) return null;
    if (el.id === 'pipeContextTemplate' || el.dataset?.tplField !== undefined || el.dataset?.aiTplPath) return el;
    if (el.id === 'pipeCodeEditorTextarea' && (el.dataset?.modalEditorKind === 'template' || el.dataset?.modalEditorKind === 'post-template')) return el;
    return null;
  }

  function hideTplSuggest() {
    const box = document.getElementById('pipeTplSuggest');
    if (box) box.classList.add('hidden');
    pState.tplSuggest = null;
  }

  function updateTplSuggest(el) {
    const caret = el.selectionStart ?? el.value.length;
    const before = el.value.slice(0, caret);
    const m = /\{\{\s*([\w.\-]*)$/.exec(before);
    if (!m) { hideTplSuggest(); return; }
    const partial = m[1].toLowerCase();
    const pool = el.dataset?.aiTplPath !== undefined
      ? aiTemplateVars(getActionByPath(el.dataset.aiTplPath), el.dataset.aiTplPath).map(x => x.name)
      : templateFieldNames(!!el.dataset?.tplField);
    const names = pool.filter(n => n.toLowerCase().startsWith(partial)).slice(0, 12);
    if (!names.length) { hideTplSuggest(); return; }
    let box = document.getElementById('pipeTplSuggest');
    if (!box) {
      box = document.createElement('div');
      box.id = 'pipeTplSuggest';
      box.className = 'pipe-tpl-suggest hidden';
      box.setAttribute('role', 'listbox');
      document.body.appendChild(box);
    }
    pState.tplSuggest = { el, start: caret - m[0].length, end: caret, names, active: 0 };
    renderTplSuggest();
    const r = el.getBoundingClientRect();
    box.style.left = `${Math.max(8, r.left)}px`;
    box.style.top = `${Math.min(window.innerHeight - 40, r.bottom + 4)}px`;
    box.classList.remove('hidden');
  }

  function renderTplSuggest() {
    const s = pState.tplSuggest;
    const box = document.getElementById('pipeTplSuggest');
    if (!s || !box) return;
    box.innerHTML = s.names.map((n, i) =>
      `<button type="button" role="option" class="pipe-tpl-opt ${i === s.active ? 'is-active' : ''}" onmousedown="event.preventDefault(); chooseTplSuggest(${i})">{{${esc(n)}}}</button>`
    ).join('');
  }

  function chooseTplSuggest(i) {
    const s = pState.tplSuggest;
    if (!s) return;
    const name = s.names[i];
    const el = s.el;
    const token = `{{${name}}}`;
    const closeMatch = /^\s*\}\}/.exec(el.value.slice(s.end));
    const replaceEnd = s.end + (closeMatch ? closeMatch[0].length : 0);
    replaceTextUndoable(el, s.start, replaceEnd, token);
    hideTplSuggest();
  }

  function installTemplateAssist() {
    if (pState.tplAssistInstalled) return;
    pState.tplAssistInstalled = true;
    document.addEventListener('input', ev => {
      const el = tplTargetOf(ev.target);
      if (el) { updateTplSuggest(el); return; }
      const sc = scriptAssistTargetOf(ev.target);
      if (sc) {
        syncCodeHighlight(sc);
        updateScriptSuggest(sc);
      }
    });
    document.addEventListener('keydown', ev => {
      if (ev.isComposing || ev.keyCode === 229) return;
      const ss = pState.scriptSuggest;
      if (ss && ev.target === ss.el) {
        if (ev.key === 'ArrowDown' || ev.key === 'ArrowUp') {
          ev.preventDefault();
          ss.active = (ss.active + (ev.key === 'ArrowDown' ? 1 : -1) + ss.items.length) % ss.items.length;
          renderScriptSuggest();
          return;
        }
        if (ev.key === 'Enter' || ev.key === 'Tab') {
          ev.preventDefault();
          chooseScriptSuggest(ss.active);
          return;
        }
        if (ev.key === 'Escape') {
          ev.preventDefault();
          ev.stopPropagation();
          hideScriptSuggest();
          return;
        }
      }
      const s = pState.tplSuggest;
      if (s && ev.target === s.el) {
        if (ev.key === 'ArrowDown' || ev.key === 'ArrowUp') {
          ev.preventDefault();
          s.active = (s.active + (ev.key === 'ArrowDown' ? 1 : -1) + s.names.length) % s.names.length;
          renderTplSuggest();
          return;
        } else if (ev.key === 'Enter' || ev.key === 'Tab') {
          ev.preventDefault();
          chooseTplSuggest(s.active);
          return;
        } else if (ev.key === 'Escape') {
          ev.preventDefault();
          ev.stopPropagation();
          hideTplSuggest();
          return;
        }
      }
      if (isCodeEditorModalOpen() && ev.target.closest?.('#pipeCodeEditorModal')) {
        const keyLow = (ev.key || '').toLowerCase();
        if ((ev.ctrlKey !== ev.metaKey) && !ev.altKey && keyLow === 'f') {
          ev.preventDefault();
          ev.stopPropagation();
          openCodeEditorFind();
          return;
        }
        if (ev.shiftKey && ev.altKey && !ev.ctrlKey && !ev.metaKey && keyLow === 'f') {
          ev.preventDefault();
          ev.stopPropagation();
          formatCodeEditorScript();
          return;
        }
        if (ev.target?.id === 'pipeCodeEditorFindInput') {
          if (ev.key === 'Enter') {
            ev.preventDefault();
            ev.stopPropagation();
            stepCodeEditorFind(ev.shiftKey ? -1 : 1);
            return;
          }
          if (ev.key === 'Escape') {
            ev.preventDefault();
            ev.stopPropagation();
            closeCodeEditorFind(true);
            return;
          }
        }
        if (ev.key === 'Escape' && pState.editorFind?.open) {
          ev.preventDefault();
          ev.stopPropagation();
          closeCodeEditorFind(true);
          return;
        }
      }
      if (ev.target?.id === 'pipeCodeEditorTextarea' && ev.key === 'Enter' && (ev.ctrlKey !== ev.metaKey)) {
        ev.preventDefault();
        ev.stopPropagation();
        closeCodeEditorModal();
      }
    }, true);
    document.addEventListener('focusout', ev => {
      if (tplTargetOf(ev.target)) setTimeout(hideTplSuggest, 120);
      if (scriptAssistTargetOf(ev.target)) setTimeout(hideScriptSuggest, 140);
    });
    const canvasScroll = document.getElementById('pipeCanvasScroll');
    ['wheel', 'pointerdown', 'keydown', 'touchstart'].forEach(evName =>
      canvasScroll?.addEventListener(evName, () => { pState.centerPending = false; }, { passive: true }));
    canvasScroll?.addEventListener('scroll', () => {
      placeMinimapView();
    });
    window.addEventListener('resize', () => requestAnimationFrame(updatePipelineMinimap));
    document.addEventListener('click', ev => {
      if (!ev.target.closest?.('.pipe-precheck-wrap')) togglePrecheckPopover(false);
    });
  }

  function renderTemplateText(tpl, fields) {
    const lookup = new Map(Object.entries(fields || {}).map(([k, v]) => [k.toLowerCase(), v]));
    return String(tpl).replace(/\{\{\s*([\w.\-]+)\s*\}\}/g, (all, name) => {
      const v = lookup.get(name.toLowerCase());
      if (v == null) return `\u0000${name}\u0001`;
      return typeof v === 'object' ? JSON.stringify(v) : String(v);
    });
  }

  function renderTemplateSampleInto(box) {
    if (!box) return;
    const tpl = pState.pipeline.preprocess?.contextTemplate || '';
    const rec = pState.previewResult?.records?.[0] || pState.runResult?.records?.[0];
    if (!tpl.trim()) { box.classList.add('hidden'); return; }
    box.classList.remove('hidden');
    if (!rec) {
      box.innerHTML = `<div class="pipe-tpl-sample-head">${esc(t('pipe.tplSampleTitle'))}</div><p class="muted small">${esc(t('pipe.tplSampleEmpty'))}</p>`;
      return;
    }
    const fields = { ...(rec.fields || {}), _source: rec.source };
    const text = esc(renderTemplateText(tpl, fields))
      .replace(/\u0000([^\u0001]*)\u0001/g, (a, n) => `<mark class="pipe-tpl-missing" title="${esc(t('pipe.tplMissing'))}">{{${n}}}</mark>`);
    box.innerHTML = `<div class="pipe-tpl-sample-head">${esc(t('pipe.tplSampleTitle'))} <span class="muted small mono">${esc(rec.source || '')}</span></div><pre class="pipe-tpl-sample-body">${text}</pre>`;
  }

  function renderTemplateSample() {
    renderTemplateSampleInto(document.getElementById('pipeTplSample'));
    if (pState.editorModal?.kind === 'template' && !document.getElementById('pipeCodeEditorModal')?.classList.contains('hidden')) {
      renderTemplateSampleInto(document.getElementById('pipeCodeEditorSample'));
    }
  }

  /* ---------- per-record trail ---------- */

  function buildRecordTrail(rec) {
    const steps = [];
    const paths = new Set();
    const routes = new Set();
    const branches = new Set();
    const exec = rec.execution;
    const walk = (list, prefix, routeId, depth, isSkip = false) => {
      (list || []).forEach((a, i) => {
        const path = prefix ? `${prefix}.${i}` : String(i);
        if (a.enabled === false || (a.actionType || 'none') === 'none') return;
        const matches = a.trigger === 'complete' || isSkip || (a.routeId || '').toLowerCase() === (routeId || '').toLowerCase();
        if (!matches) return;
        if (a.actionType === 'profile') {
          const c = (rec.chainedResults || []).find(x => x.actionId === a.id);
          if (!c) return;
          paths.add(path);
          const r = c.execution?.route || '';
          routes.add(`${path}|${r.toLowerCase()}`);
          steps.push({ kind: 'profile', depth, path, title: profileDisplayName(a.targetProfileKey) || c.targetProfileName, route: c.execution?.routeLabel || r, color: c.execution?.routeColor || 'info' });
          walk(a.postActions, path, r, depth + 1, false);
        } else if (['script', 'llm', 'agent', 'connector'].includes(a.actionType)) {
          const entry = postResultEntryFor(a.id, branchIdForPath(path));
          const pr = entry?.pr;
          const hit = pr && (!pr.targetRecordIds?.length || pr.targetRecordIds.includes(rec.recordId));
          if (!hit) return;
          paths.add(path);
          steps.push({ kind: 'script', depth, path, title: a.description || nodeTitleFor(a), status: pr.status, resultIdx: entry.idx });
        }
      });
    };

    if (isBranchedPipeline() && rec.branchId) {
      const bi = (pState.pipeline.branches || []).findIndex(b => (b.id || '').toLowerCase() === rec.branchId.toLowerCase());
      const bp = bi >= 0 ? `b${bi}` : '';
      const b = bi >= 0 ? pState.pipeline.branches[bi] : null;
      if (bp) branches.add(bp);
      if (rec.skippedAi) {
        steps.push({ kind: 'branch', path: bp, title: rec.branchLabel || rec.branchId, route: t('pipe.branchSkipBadge'), color: rec.branchColor || 'info' });
        if (b) walk(b.postActions, bp, '', 0, true);
      } else if (exec) {
        steps.push({ kind: 'branch', path: bp, title: `${rec.branchLabel || rec.branchId} · ${profileDisplayName(rec.profileKey || b?.profileKey)}`, route: exec.routeLabel || exec.route, color: exec.routeColor || 'info' });
        if (bp) routes.add(`${bp}|${(exec.route || '').toLowerCase()}`);
        if (b) walk(b.postActions, bp, exec.route, 0, false);
      }
      (pState.pipeline.postActions || []).forEach((a, i) => {
        if (a.trigger !== 'complete' || a.enabled === false || (a.actionType || 'none') === 'none') return;
        const path = String(i);
        if (['script', 'llm', 'agent', 'connector'].includes(a.actionType)) {
          const entry = postResultEntryFor(a.id, '');
          const pr = entry?.pr;
          const hit = pr && (!pr.targetRecordIds?.length || pr.targetRecordIds.includes(rec.recordId));
          if (hit) {
            paths.add(path);
            steps.push({ kind: 'script', depth: 0, path, title: a.description || nodeTitleFor(a), status: pr.status, resultIdx: entry.idx });
          }
        }
      });
      return { steps, paths, routes, branches };
    }

    if (!exec) return { steps, paths, routes, branches };
    steps.push({ kind: 'decision', title: profileDisplayName(pState.pipeline.profileKey), route: exec.routeLabel || exec.route, color: exec.routeColor || 'info' });
    routes.add(`|${(exec.route || '').toLowerCase()}`);
    walk(pState.pipeline.postActions, '', exec.route, 0, false);
    return { steps, paths, routes, branches };
  }

  function renderRecordTrail() {
    const box = document.getElementById('pipeTrail');
    if (!box) return;
    const rec = flowRun()?.records?.[pState.selectedRecordIndex];
    if (!rec || (!rec.execution && !rec.skippedAi)) { box.classList.add('hidden'); box.innerHTML = ''; return; }
    const trail = buildRecordTrail(rec);
    const label = rec.fields?.id || rec.source || `#${rec.index}`;
    const stepHtml = trail.steps.map(s => {
      if (s.kind === 'script') {
        const cls = s.status === 'ok' ? 'badge-pass' : s.status === 'pending_approval' ? 'badge-warn' : s.status === 'skipped' ? '' : 'badge-fail';
        const st = s.status === 'pending_approval' ? t('pipe.pendingApproval') : String(s.status || '').toUpperCase();
        const openBtn = s.resultIdx != null
          ? `<button type="button" class="pipe-trail-result-btn" title="${esc(t('pipe.trailOpenResult'))}" aria-label="${esc(t('pipe.trailOpenResult'))}: ${esc(s.title)}" onclick="openPostActionResult(${s.resultIdx})">↗</button>`
          : '';
        return `<span class="pipe-trail-step-group"><button type="button" class="pipe-trail-step" title="${esc(s.title)}" onclick="showPipelineTrailNode('${jsAttr(esc(s.path))}')"><span class="pipe-trail-step-name">⚙ ${esc(s.title)}</span> <span class="badge ${cls}">${esc(st)}</span></button>${openBtn}</span>`;
      }
      const click = s.path ? `onclick="showPipelineTrailNode('${jsAttr(esc(s.path))}')"` : `onclick="showPipelineTrailNode('')"`;
      return `<span class="pipe-trail-step-group"><button type="button" class="pipe-trail-step" title="${esc(s.title)}" ${click}><span class="pipe-trail-step-name">${s.kind === 'profile' ? '↗ ' : ''}${esc(s.title)}</span> <span class="badge badge-${esc(s.color)}">${esc(s.route)}</span></button></span>`;
    }).join('<span class="pipe-trail-arrow">→</span>');
    box.classList.remove('hidden');
    box.innerHTML = `
      <div class="pipe-trail-head">
        <strong>${esc(t('pipe.trailTitle'))}</strong>
        <span class="mono small pipe-trail-label" title="${esc(String(label))}">${esc(String(label))}</span>
        <button type="button" class="btn btn-default btn-sm" onclick="showPipelineTrailOnCanvas()">${esc(t('pipe.trailShowOnCanvas'))}</button>
      </div>
      <div class="pipe-trail-steps" style="--trail-steps:${Math.max(1, trail.steps.length)}">${stepHtml}${trail.steps.length <= 1 ? `<span class="muted small">${esc(t('pipe.trailNoPost'))}</span>` : ''}</div>`;
  }

  function showPipelineTrailOnCanvas() {
    const rec = flowRun()?.records?.[pState.selectedRecordIndex];
    if (!rec) return;
    const trail = buildRecordTrail(rec);
    pState.trail = { paths: trail.paths, routes: trail.routes, branches: trail.branches, label: String(rec.fields?.id || rec.source || `#${rec.index}`) };
    pState.canvasRoot = '';
    for (const bp of trail.branches || []) {
      const b = getBranchByPath(bp);
      if (b) { pState.canvasClosed.delete(`branch:${b.id || bp}`); pState.canvasOpen.add(`branch:${b.id || bp}`); }
    }
    for (const p of trail.paths) {
      const a = getActionByPath(p);
      if (a?.actionType === 'profile') { pState.canvasClosed.delete(a.id); pState.canvasOpen.add(a.id); }
    }
    if (pState.view !== 'canvas') setPipelineView('canvas');
    renderPipelineCanvas();
    document.getElementById('pipeStudio')?.scrollIntoView({ behavior: 'smooth', block: 'start' });
  }

  function showPipelineTrailNode(path) {
    showPipelineTrailOnCanvas();
    if (path && isBranchNodePath(path)) selectPipelineNode('branch', path);
    else if (path) selectPipelineNode('action', path);
    else selectPipelineNode('step', 'decision');
  }

  function clearPipelineTrail() {
    pState.trail = null;
    renderPipelineCanvas();
  }

  function togglePipelineFlowCard() {
    pState.flowVisible = !pState.flowVisible;
    document.getElementById('pipelineFlowCard')?.classList.toggle('is-collapsed', !pState.flowVisible);
    document.getElementById('pipeFlowCollapseBtn')?.setAttribute('aria-expanded', String(pState.flowVisible));
  }

  function formatPostNodeTitle(act, extraSuffix = '') {
    if (!act) return t('pipe.flowNoAction');
    if (act.actionType === 'profile') {
      const targetName = getProfileByKey(act.targetProfileKey)?.name
        || getAllProfileItems().find(it => it.key === act.targetProfileKey)?.name
        || (act.targetProfileKey || '').split('/').pop()
        || '(profile)';
      return `→ ${targetName}${extraSuffix}`;
    }
    if (act.actionType === 'llm') return `✦ ${t('pipe.actLlm')}${extraSuffix}`;
    if (act.actionType === 'agent') return `⚑ ${t('pipe.actAgent')}${extraSuffix}`;
    if (act.actionType === 'connector') return `⇄ ${connectorName(act.connector)}${extraSuffix}`;
    const eng = act.scriptEngine === 'python' ? 'Python' : act.scriptEngine === 'pwsh' ? 'pwsh' : 'PowerShell';
    return `⚙ ${eng}${extraSuffix}`;
  }

  function renderPipelineFlowDiagram() {
    renderPipelineCanvas();
    renderTemplateSample();
  }


  /* Exports */
  function exportPipelineCsv() {
    const run = pState.runResult;
    if (!run?.records?.length) return;
    // "=HYPERLINK(...)" etc. would run as a formula in Excel: prefix ' (plain numbers like -5 stay as they are).
    const csvEsc = v => { let s = String(v ?? ''); if (/^[=+\-@\t\r]/.test(s) && !/^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$/.test(s)) s = "'" + s; return `"${s.replace(/"/g, '""')}"`; };
    const inputCols = (run.columns || []).filter(c => !pState.hiddenColumns.has(`in:${c}`) && (c.toLowerCase() !== 'content' || run.columns.length === 1));
    const qCols = (run.questionColumns || []).filter(q => !pState.hiddenColumns.has(`q:${q.name}`));
    const hasBranches = !!(run.hasBranches || run.records.some(r => r.branchId));
    const headers = hasBranches
      ? ['index', 'source', 'branch', 'profile', ...inputCols, ...qCols.map(q => q.name), 'route', 'routeLabel', 'primaryProbability', 'status', 'latencyMs']
      : ['index', 'source', ...inputCols, ...qCols.map(q => q.name), 'route', 'routeLabel', 'primaryProbability', 'status', 'latencyMs'];
    const rows = [headers.map(csvEsc).join(',')];
    for (const r of run.records) {
      const branchVals = hasBranches
        ? [csvEsc(r.branchLabel || r.branchId || ''), csvEsc(r.skippedAi ? '(AI skipped)' : (r.profileKey || ''))]
        : [];
      const vals = [
        r.index,
        csvEsc(r.source),
        ...branchVals,
        ...inputCols.map(c => csvEsc(formatFieldVal(r.fields, c))),
        ...qCols.map(q => csvEsc(formatQuestionCell(r.execution, q.name))),
        csvEsc(r.execution?.route ?? ''),
        csvEsc(r.execution?.routeLabel ?? ''),
        r.execution?.primaryProbability != null ? Number(r.execution.primaryProbability).toFixed(4) : '',
        csvEsc(r.status),
        r.execution?.latencyMs ?? ''
      ];
      rows.push(vals.join(','));
    }
    triggerDownload(new Blob(['\uFEFF' + rows.join('\r\n')], { type: 'text/csv;charset=utf-8;' }), `${run.pipelineKey || 'pipeline'}-results.csv`);
  }

  /** `screen` narrows the file to the records a screen shows and adds its own columns: { headers, rows: [{ recordId, values }] }. */
  async function exportPipelineXlsx(screen = null) {
    const run = pState.runResult;
    if (!run?.records?.length) return;
    const visibleCols = (run.columns || []).filter(c => !pState.hiddenColumns.has(`in:${c}`));
    try {
      const res = await fetch('/api/pipelines/export-xlsx', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ run, visibleColumns: visibleCols, screen })
      });
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      const blob = await res.blob();
      triggerDownload(blob, `${run.pipelineKey || 'pipeline'}-results.xlsx`);
    } catch (e) {
      showToast(e.message, true);
    }
  }

  function exportPipelineJson() {
    const run = pState.runResult;
    if (!run) return;
    triggerDownload(new Blob([JSON.stringify(run, null, 2)], { type: 'application/json;charset=utf-8;' }), `${run.pipelineKey || 'pipeline'}-results.json`);
  }

  function triggerDownload(blob, filename) {
    if (typeof window.downloadBlob === 'function') {
      window.downloadBlob(blob, filename);
      return;
    }
    const safeName = String(filename || 'download').replace(/[\\/]+/g, '-');
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = safeName;
    a.style.display = 'none';
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 60000);
  }

  /* Subtabs, Accordions, Modals */
  function switchPipelineSubTab(name) {
    if (name === 'setup') {
      if (document.getElementById('pipeStudio').classList.contains('is-focusing')) togglePipelineFocus();
      setPipelineDrawerOpen(false);
      const pre = pState.pipeline.preprocess;
      showPreTab(pre?.enabled || pState.pipeline.input?.sourceType === 'script' ? 'script'
        : pre?.llm?.enabled ? 'llm' : pre?.contextTemplate ? 'template' : 'script');
      showLlmField('prompt');
      return;
    }
    pState.autoDrawer = !!pState.abortController;
    if (!pState.drawerOpen) {
      pState.drawerOpen = true;
      document.getElementById('pipeDrawer')?.classList.remove('is-collapsed');
      document.getElementById('pipeDrawerToggle')?.setAttribute('aria-expanded', 'true');
    }
    if (name !== pState.activeSubTab) document.querySelector('#pipeDrawer .pipe-drawer-body').scrollTop = 0;
    pState.activeSubTab = name;
    document.querySelectorAll('.pipeline-mode-tabs .nav-tab').forEach(b => {
      const active = b.dataset.subtab === name;
      b.classList.toggle('active', active);
      b.setAttribute('aria-selected', String(active));
    });
    document.querySelectorAll('.pipe-subpanel').forEach(p => {
      p.classList.toggle('hidden', p.id !== `pipeSubPanel-${name}`);
    });
  }

  function applyOpenStepsToDom() {
    document.querySelectorAll('.pipe-acc-card').forEach(card => {
      const step = card.dataset.accStep;
      const open = pState.openSteps.has(step);
      card.classList.toggle('is-collapsed', !open);
      const head = card.querySelector('.pipe-acc-head');
      if (head) head.setAttribute('aria-expanded', String(open));
    });
    updateAllStepsToggleBtn();
  }

  function updateAllStepsToggleBtn() {
    const btn = document.getElementById('pipeToggleAllStepsBtn');
    if (!btn) return;
    const allOpen = ['input', 'preprocess', 'decision', 'post'].every(s => pState.openSteps.has(s));
    btn.textContent = t(allOpen ? 'pipe.collapseAll' : 'pipe.expandAll');
  }

  function setPipelineStepOpen(stepId, open) {
    if (open) pState.openSteps.add(stepId);
    else pState.openSteps.delete(stepId);
    applyOpenStepsToDom();
  }

  function togglePipelineStep(stepId) {
    setPipelineStepOpen(stepId, !pState.openSteps.has(stepId));
  }

  function toggleAllPipelineSteps() {
    const all = ['input', 'preprocess', 'decision', 'post'];
    const allOpen = all.every(s => pState.openSteps.has(s));
    pState.openSteps = allOpen ? new Set() : new Set(all);
    applyOpenStepsToDom();
  }

  function flashElement(el) {
    if (!el) return;
    el.classList.remove('is-flash');
    void el.offsetWidth;
    el.classList.add('is-flash');
    setTimeout(() => el.classList.remove('is-flash'), 1100);
  }

  function focusPipelineStep(stepId, routeId = '', expandActionId = '') {
    if (pState.view === 'canvas') {
      const path = expandActionId ? findActionPathById(expandActionId) : '';
      if (path) selectPipelineNode('action', path);
      else if (stepId === 'post' && routeId === '__complete__') selectPipelineNode('complete', '');
      else if (stepId === 'post' && routeId) selectPipelineNode('route', '', routeId);
      else selectPipelineNode('step', stepId);
      const node = document.querySelector(`#pipeCanvas [data-node="${CSS.escape(selKey(pState.sel))}"]`);
      if (node) flashElement(node);
      return;
    }
    setPipelineStepOpen(stepId, true);
    if (expandActionId) {
      pState.expandedPostActions.add(expandActionId);
      renderPostActionsEditor();
    }
    const stepMap = {
      input: 'pipeStepInput',
      preprocess: 'pipeStepPreprocess',
      decision: 'pipeStepDecision',
      post: 'pipeStepPost'
    };
    const targetLane = routeId
      ? document.querySelector(`.pipe-route-lane[data-route-lane="${CSS.escape(routeId)}"]`)
      : null;
    const el = targetLane || document.getElementById(stepMap[stepId] || '');
    if (el) {
      el.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
      flashElement(el);
    }
  }

  function scrollToPipelineStep(elId) {
    document.getElementById(elId)?.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
  }

  function updateStepSummaries() {
    const p = pState.pipeline;
    const srcType = p.input?.sourceType || 'folder';
    let inSummary = '';
    let inDot = 'is-idle';
    if (srcType === 'folder') {
      if (pState.inlineFiles.length) {
        inSummary = t('pipe.stagedFiles', { n: pState.inlineFiles.length });
        inDot = 'is-ok';
      } else if (p.input?.folderPath) {
        inSummary = `${t('pipe.srcFolder')}: ${p.input.folderPath}`;
        inDot = 'is-ok';
      } else {
        inSummary = `${t('pipe.srcFolder')} · ${t('pipe.folderMissing')}`;
        inDot = 'is-warn';
      }
    } else if (srcType === 'files') {
      const cnt = (p.input?.filePaths?.length || 0) + pState.inlineFiles.length;
      inSummary = cnt ? `${t('pipe.srcFiles')} (${cnt})` : t('pipe.srcFiles');
      inDot = cnt ? 'is-ok' : 'is-warn';
    } else if (srcType === 'script') {
      inSummary = t('pipe.srcScript');
      inDot = 'is-ok';
    } else if (srcType === 'previous-run') {
      inSummary = p.input?.previousRunId ? `${t('pipe.srcPrev')}: ${p.input.previousRunId}` : t('pipe.srcPrev');
      inDot = p.input?.previousRunId ? 'is-ok' : 'is-warn';
    } else if (srcType === 'connector') {
      inSummary = `${t('pipe.srcConnector')}: ${connectorName(p.input?.connector)}`;
      inDot = connectorIssueTexts(p.input?.connector, 'input').length ? 'is-warn' : 'is-ok';
    }

    const preEnabled = !!p.preprocess?.enabled || srcType === 'script';
    const preLlmEnabled = !!p.preprocess?.llm?.enabled;
    const preSumParts = [];
    if (preEnabled) preSumParts.push(p.preprocess?.engine || 'powershell');
    if (preLlmEnabled) preSumParts.push(`LLM (${p.preprocess?.llm?.engine || 'claude'})`);
    if (p.preprocess?.contextTemplate) preSumParts.push('template');
    const preSummary = preSumParts.length ? preSumParts.join(' + ') : t('pipe.step2Direct');
    const preDot = (preEnabled || preLlmEnabled) ? 'is-ok' : 'is-idle';

    const targetProf = getProfileByKey(p.profileKey);
    const decSummary = isBranchedPipeline(p)
      ? t('pipe.branchHubTitle', { n: (p.branches || []).filter(b => b.enabled !== false).length })
      : (targetProf ? `${targetProf.name} (${(targetProf.routes || []).length} routes)` : (p.profileKey || '-'));
    const decDot = isBranchedPipeline(p)
      ? ((p.branches || []).some(b => b.enabled !== false) ? 'is-ok' : 'is-warn')
      : (p.profileKey ? 'is-ok' : 'is-warn');

    let activeCount = 0;
    let mismatchCount = 0;
    const countTree = (actions, profKey, isSkip = false) => {
      const profRoutes = getProfileByKey(profKey)?.routes || [];
      const routeIdsLower = new Set(profRoutes.map(r => r.id.toLowerCase()));
      for (const a of actions || []) {
        if (a.enabled !== false && a.actionType !== 'none') activeCount++;
        if (!isSkip && profRoutes.length && (a.trigger || 'route') === 'route' && !routeIdsLower.has((a.routeId || '').toLowerCase())) {
          mismatchCount++;
        }
        if (a.actionType === 'profile' && a.targetProfileKey && a.postActions?.length) {
          countTree(a.postActions, a.targetProfileKey, false);
        }
      }
    };
    if (isBranchedPipeline(p)) {
      for (const b of p.branches || []) countTree(b.postActions || [], b.profileKey || '', branchSkipsAi(b));
      countTree(p.postActions || [], '', true);
    } else {
      countTree(p.postActions || [], p.profileKey, false);
    }
    const postSummary = mismatchCount > 0
      ? `${t('pipe.actionCount', { n: activeCount })} · ${t('pipe.actionWarnCount', { n: mismatchCount })}`
      : (activeCount ? t('pipe.actionCount', { n: activeCount }) : t('pipe.actionNone'));
    const postDot = mismatchCount > 0 ? 'is-warn' : (activeCount ? 'is-ok' : 'is-idle');

    const apply = (sumId, dotId, text, dotCls) => {
      const s = document.getElementById(sumId);
      if (s) s.textContent = text;
      const d = document.getElementById(dotId);
      if (d) d.className = `pipe-acc-dot ${dotCls}`;
    };
    apply('pipeSummaryInput', 'pipeDotInput', inSummary, inDot);
    apply('pipeSummaryPre', 'pipeDotPre', preSummary, preDot);
    apply('pipeSummaryDec', 'pipeDotDec', decSummary, decDot);
    apply('pipeSummaryPost', 'pipeDotPost', postSummary, postDot);
  }

  function updateStepperBadges() {
    updateStepSummaries();
  }

  /* ---------- script variables assist, chips & guide modal ---------- */

  function inferUpstreamRecordFields() {
    const detected = [];
    const seen = new Set();
    const push = k => {
      if (!k || k.startsWith('_')) return;
      const low = k.toLowerCase();
      if (seen.has(low)) return;
      seen.add(low);
      detected.push(k);
    };

    const rec = pState.previewResult?.records?.[0] || pState.runResult?.records?.[0];
    Object.keys(rec?.fields || {}).forEach(push);
    (pState.previewResult?.columns || []).forEach(push);
    (pState.runResult?.columns || []).forEach(push);
    if (detected.length) {
      aiProducedFields().forEach(push);
      return { fields: detected, source: 'detected' };
    }

    const p = pState.pipeline || {};
    const pre = p.preprocess || {};
    const inferred = [];
    const seenInf = new Set();
    const pushInf = k => {
      if (!k || k.startsWith('_')) return;
      const low = k.toLowerCase();
      if (seenInf.has(low)) return;
      seenInf.add(low);
      inferred.push(k);
    };

    if (pre.enabled) {
      const script = pre.script || '';
      // PowerShell hashtable keys inside @{ ... }
      const hashBlocks = script.match(/@\{[\s\S]*?\}/g) || [];
      hashBlocks.forEach(block => {
        const re = /(?:^|[\r\n;])\s*['"]?([A-Za-z_][\w-]*)['"]?\s*=/g;
        let m;
        while ((m = re.exec(block)) !== null) pushInf(m[1]);
      });
      // Python dict keys like "name": or 'name':
      const pyRe = /['"]([A-Za-z_][\w-]*)['"]\s*:/g;
      let pm;
      while ((pm = pyRe.exec(script)) !== null) pushInf(pm[1]);
      // Template placeholders {{field}}
      const tpl = pre.contextTemplate || '';
      const tplRe = /\{\{\s*([A-Za-z_][\w.-]*)\s*\}\}/g;
      let tm;
      while ((tm = tplRe.exec(tpl)) !== null) pushInf(tm[1]);
      aiProducedFields().forEach(pushInf);
      return { fields: inferred, source: inferred.length ? 'inferred' : 'unknown' };
    }

    if (p.input?.sourceType === 'connector') {
      window.connectorForm.inputFields().forEach(pushInf);
      aiProducedFields().forEach(pushInf);
      return { fields: inferred, source: inferred.length ? 'inferred' : 'unknown' };
    }

    ['source', 'fileName', 'sizeBytes', 'content'].forEach(pushInf);
    return { fields: inferred, source: 'direct' };
  }

  /** Record fields that llm / agent steps of the pipeline write (outputField and outputSchema properties). */
  function aiProducedFields() {
    const out = [];
    const add = f => { if (f && !f.startsWith('_') && !out.includes(f)) out.push(f); };
    const walk = list => (list || []).forEach(a => {
      if (a.actionType === 'llm') {
        if (a.executionMode === 'per-item') {
          if (a.llm?.outputField) add(a.llm.outputField);
          else if (!a.llm?.outputSchema) add('llmOutput');
          Object.keys(a.llm?.outputSchema?.properties || {}).forEach(add);
        }
      } else if (a.actionType === 'agent') {
        add(a.agent?.outputField || 'agentOutput');
        Object.keys(a.agent?.outputSchema?.properties || {}).forEach(add);
      }
      walk(a.postActions);
    });
    walk(pState.pipeline?.postActions);
    (pState.pipeline?.branches || []).forEach(b => walk(b.postActions));
    return out;
  }

  function formatRecordFieldToken(field, engine, mode) {
    const isPy = engine === 'python';
    const isPerItem = mode === 'per-item';
    if (isPy) {
      const target = isPerItem ? 'Record' : 'r';
      return `${target}["${field}"]`;
    }
    const prefix = isPerItem ? '$Record' : '$_';
    return /^[A-Za-z_]\w*$/.test(field) ? `${prefix}.${field}` : `${prefix}.'${field}'`;
  }

  function replaceTextUndoable(el, start, end, text) {
    if (!el) return;
    el.focus();
    el.setSelectionRange(start, end);
    let inserted = false;
    try {
      inserted = document.execCommand('insertText', false, text);
    } catch {
      inserted = false;
    }
    if (!inserted) {
      el.value = el.value.slice(0, start) + text + el.value.slice(end);
      const pos = start + text.length;
      el.setSelectionRange(pos, pos);
      el.dispatchEvent(new Event('input', { bubbles: true }));
    }
  }

  function insertTextAtCursor(el, text) {
    if (!el) return;
    const start = el.selectionStart ?? el.value.length;
    const end = el.selectionEnd ?? el.value.length;
    replaceTextUndoable(el, start, end, text);
  }

  function renderPreprocessVarChips() {
    const box = document.getElementById('pipePreVarChips');
    if (!box) return;
    const engine = document.getElementById('pipePreEngine')?.value || pState.pipeline?.preprocess?.engine || 'powershell';
    const isPy = engine === 'python';
    const vars = isPy
      ? [
          { token: 'InputFolder', tip: t('pipe.varDescInputFolder') },
          { token: 'InputFiles', tip: t('pipe.varDescInputFiles') },
          { token: 'InputRecords', tip: t('pipe.varDescInputRecords') },
          { token: 'output_records = []', tip: t('pipe.varDescPyOut') }
        ]
      : [
          { token: '$InputFolder', tip: t('pipe.varDescInputFolder') },
          { token: '$InputFiles', tip: t('pipe.varDescInputFiles') },
          { token: '$InputRecords', tip: t('pipe.varDescInputRecords') }
        ];
    box.innerHTML = `
      <div class="pipe-var-row">
        <span class="pipe-var-label">${esc(t('pipe.varInsertLabel'))}</span>
        ${vars.map(v => `<button type="button" class="pipe-field-chip" data-var-tip="1" data-var-field="__pre__" data-var-token="${esc(v.token)}" data-var-desc="${esc(v.tip)}" data-var-engine="${esc(engine)}" onclick="insertPreprocessVar('${jsAttr(esc(v.token))}')">${esc(v.token)}</button>`).join('')}
        <span class="pipe-var-slash-hint">${esc(t('pipe.slashHintShort'))}</span>
      </div>
    `;
  }

  function insertPreprocessVar(token) {
    insertTextAtCursor(document.getElementById('pipePreScript'), token);
  }

  function insertPostScriptVar(path, token) {
    const list = Array.from(document.querySelectorAll(`textarea[data-post-script-path="${CSS.escape(path)}"]`));
    const ta = list.find(el => el.offsetParent !== null) || list[0];
    if (!ta) return;
    insertTextAtCursor(ta, token);
  }

  function buildPostScriptVarBarHtml(act, safePath, depth) {
    const engine = (act.scriptEngine || 'powershell').toLowerCase();
    const isPy = engine === 'python';
    const mode = act.executionMode === 'per-item' ? 'per-item' : 'batch';
    const rootVar = isPy
      ? (mode === 'per-item' ? 'Record' : 'Records')
      : (mode === 'per-item' ? '$Record' : '$Records');
    const upstream = inferUpstreamRecordFields();
    const decisionFields = ['_route', '_routeLabel', '_primaryProbability', '_source', '_answers'];
    const chainFields = depth > 0 ? ['_chainedRoute', '_chainedRouteLabel', '_chained'] : [];

    const chipBtn = (label, token, cls, tip, fieldKey) =>
      `<button type="button" class="pipe-field-chip ${cls || ''}" data-var-tip="1" data-var-field="${esc(fieldKey || '')}" data-var-token="${esc(token)}" data-var-desc="${esc(tip || token)}" data-var-engine="${esc(engine)}" data-var-mode="${esc(mode)}" data-var-path="${esc(safePath)}" onclick="insertPostScriptVar('${jsAttr(safePath)}', this.dataset.varToken)">${esc(label)}</button>`;

    const upstreamChips = upstream.fields.slice(0, 10).map(f => {
      const tok = formatRecordFieldToken(f, engine, mode);
      return chipBtn(f, tok, 'is-upstream', t('pipe.varDescUpstreamItem'), f);
    }).join('');

    const decisionChips = decisionFields.map(f => {
      const tok = formatRecordFieldToken(f, engine, mode);
      return chipBtn(f, tok, 'is-decision', t('pipe.varDesc_' + f) || f, f);
    }).join('');

    const chainChips = chainFields.map(f => {
      const tok = formatRecordFieldToken(f, engine, mode);
      return chipBtn(f, tok, 'is-chain', t('pipe.varDesc_' + f) || f, f);
    }).join('');

    return `
      <div class="pipe-var-bar">
        <div class="pipe-var-row">
          <span class="pipe-var-label">${esc(t('pipe.varRootLabel'))}</span>
          ${chipBtn(rootVar, rootVar, 'is-root', getPostActionRootVarDesc(act, mode), '__root__')}
          <span class="pipe-var-slash-hint">${esc(t('pipe.slashHintShort'))}</span>
        </div>
        ${upstreamChips ? `
          <div class="pipe-var-row">
            <span class="pipe-var-label">${esc(t(upstream.source === 'detected' ? 'pipe.varGroupUpstreamDetected' : 'pipe.varGroupUpstream'))}</span>
            ${upstreamChips}
          </div>
        ` : ''}
        <div class="pipe-var-row">
          <span class="pipe-var-label">${esc(t('pipe.varGroupDecision'))}</span>
          ${decisionChips}
        </div>
        ${chainChips ? `
          <div class="pipe-var-row">
            <span class="pipe-var-label">${esc(t('pipe.varGroupChain'))}</span>
            ${chainChips}
          </div>
        ` : ''}
      </div>
    `;
  }

  /* ---------- script inline autocomplete (/ slash, $, $Record., $_. , Record[) ---------- */

  function scriptAssistTargetOf(el) {
    if (!el || el.tagName !== 'TEXTAREA') return null;
    if (el.id === 'pipePreScript') return el;
    if (el.id === 'adhocScriptCode') return el;
    if (el.dataset?.scriptAssist === 'post') return el;
    if (el.id === 'pipeCodeEditorTextarea' && (el.dataset?.modalEditorKind === 'preprocess' || el.dataset?.modalEditorKind === 'post-script')) return el;
    return null;
  }

  function getScriptAssistContext(el) {
    if (el.id === 'pipeCodeEditorTextarea') {
      const m = pState.editorModal;
      if (m?.kind === 'preprocess') {
        const engine = (document.getElementById('pipeCodeEditorEngine')?.value || pState.pipeline?.preprocess?.engine || 'powershell').toLowerCase();
        return { kind: 'preprocess', engine, mode: 'batch', depth: 0 };
      }
      const act = m?.actionPath ? getActionByPath(m.actionPath) : null;
      return {
        kind: 'post',
        engine: (document.getElementById('pipeCodeEditorEngine')?.value || act?.scriptEngine || 'powershell').toLowerCase(),
        mode: (document.getElementById('pipeCodeEditorMode')?.value || act?.executionMode || 'batch') === 'per-item' ? 'per-item' : 'batch',
        depth: m?.actionPath ? pathDepth(m.actionPath) : 0
      };
    }
    if (el.id === 'pipePreScript') {
      const engine = (document.getElementById('pipePreEngine')?.value || pState.pipeline?.preprocess?.engine || 'powershell').toLowerCase();
      return { kind: 'preprocess', engine, mode: 'batch', depth: 0 };
    }
    if (el.id === 'adhocScriptCode') {
      const engine = (document.getElementById('adhocScriptEngine')?.value || 'powershell').toLowerCase();
      const mode = document.getElementById('adhocScriptMode')?.value === 'per-item' ? 'per-item' : 'batch';
      return { kind: 'post', engine, mode, depth: 0 };
    }
    return {
      kind: 'post',
      engine: (el.dataset?.scriptEngine || 'powershell').toLowerCase(),
      mode: el.dataset?.scriptMode === 'per-item' ? 'per-item' : 'batch',
      depth: Number(el.dataset?.scriptDepth || 0)
    };
  }

  function buildScriptSuggestCatalog(ctx, triggerKind, propPrefix) {
    const isPy = ctx.engine === 'python';
    const items = [];
    if (ctx.kind === 'preprocess') {
      if (isPy) {
        items.push(
          { label: 'InputFolder', insert: 'InputFolder', desc: t('pipe.varDescInputFolder'), tag: 'var' },
          { label: 'InputFiles', insert: 'InputFiles', desc: t('pipe.varDescInputFiles'), tag: 'var' },
          { label: 'InputRecords', insert: 'InputRecords', desc: t('pipe.varDescInputRecords'), tag: 'var' },
          { label: 'output_records = [...]', insert: 'output_records = [\n    {"source": os.path.basename(p), "content": open(p, encoding="utf-8").read()}\n    for p in InputFiles\n]', desc: t('pipe.snipPyPreLoop'), tag: 'snippet' }
        );
      } else {
        items.push(
          { label: '$InputFolder', insert: '$InputFolder', desc: t('pipe.varDescInputFolder'), tag: 'var' },
          { label: '$InputFiles', insert: '$InputFiles', desc: t('pipe.varDescInputFiles'), tag: 'var' },
          { label: '$InputRecords', insert: '$InputRecords', desc: t('pipe.varDescInputRecords'), tag: 'var' },
          { label: '/loop-files', insert: 'foreach ($f in $InputFiles) {\n  [PSCustomObject]@{\n    source  = [System.IO.Path]::GetFileName($f)\n    content = Get-Content -Path $f -Raw -Encoding UTF8\n  }\n}', desc: t('pipe.snipPsPreLoop'), tag: 'snippet' }
        );
      }
      return items;
    }

    const upstream = inferUpstreamRecordFields().fields;
    const decFields = ['_route', '_routeLabel', '_primaryProbability', '_source', '_recordId', '_index', '_status', '_answers'];
    const chainFields = ctx.depth > 0 ? ['_chainedRoute', '_chainedRouteLabel', '_chained'] : [];
    const allFields = [
      ...upstream.map(f => ({ f, group: t('pipe.varGroupUpstream'), desc: t('pipe.varDescUpstreamItem') })),
      ...decFields.map(f => ({ f, group: t('pipe.varGroupDecision'), desc: t('pipe.varDesc_' + f) || f })),
      ...chainFields.map(f => ({ f, group: t('pipe.varGroupChain'), desc: t('pipe.varDesc_' + f) || f }))
    ];

    if (triggerKind === 'prop') {
      return allFields.map(({ f, group, desc }) => ({
        label: isPy ? `"${f}"]` : f,
        insert: isPy ? `"${f}"]` : `${propPrefix}${f}`,
        desc: `${group}: ${desc}`,
        tag: group
      }));
    }

    if (isPy) {
      items.push(
        { label: 'Records', insert: 'Records', desc: t('pipe.varDescRecords'), tag: 'var' },
        { label: 'Record', insert: 'Record', desc: t('pipe.varDescRecord'), tag: 'var' }
      );
      allFields.forEach(({ f, group, desc }) => {
        const tok = formatRecordFieldToken(f, 'python', ctx.mode);
        items.push({ label: tok, insert: tok, desc: `${group}: ${desc}`, tag: group });
      });
      if (triggerKind === 'slash') {
        const cols = [...upstream.slice(0, 3), '_routeLabel', ...(ctx.depth > 0 ? ['_chainedRouteLabel'] : [])];
        items.push(
          { label: '/csv', insert: `import csv\nwith open(r"${sampleOutPath('decision-output.csv')}", "w", newline="", encoding="utf-8-sig") as f:\n    cols = ${JSON.stringify(cols)}\n    w = csv.DictWriter(f, fieldnames=cols, extrasaction="ignore")\n    w.writeheader()\n    w.writerows(Records)\nprint(f"Exported {len(Records)} records")`, desc: t('pipe.snipCsv'), tag: 'snippet' },
          { label: '/loop', insert: 'for r in Records:\n    print(r.get("_source"), r.get("_routeLabel"))', desc: t('pipe.snipLoop'), tag: 'snippet' }
        );
      }
      return items;
    }

    items.push(
      { label: '$Records', insert: '$Records', desc: t('pipe.varDescRecords'), tag: 'var' },
      { label: '$Record', insert: '$Record', desc: t('pipe.varDescRecord'), tag: 'var' }
    );
    allFields.forEach(({ f, group, desc }) => {
      const tok = formatRecordFieldToken(f, 'powershell', ctx.mode);
      items.push({ label: tok, insert: tok, desc: `${group}: ${desc}`, tag: group });
    });
    if (triggerKind === 'slash') {
      const selCols = [...upstream.slice(0, 3), '_routeLabel', ...(ctx.depth > 0 ? ['_chainedRouteLabel'] : []), '_primaryProbability'];
      const uniqueCols = [...new Set(selCols.length ? selCols : ['_source', '_routeLabel', '_primaryProbability'])];
      items.push(
        { label: '/csv', insert: `$Records |\n  Select-Object ${uniqueCols.join(', ')} |\n  Export-Csv -Path "${sampleOutPath('decision-output.csv')}" -NoTypeInformation -Encoding UTF8\nWrite-Output "Exported $($Records.Count) records"`, desc: t('pipe.snipCsv'), tag: 'snippet' },
        { label: '/loop', insert: `foreach ($r in $Records) {\n  Write-Output "$($r._source) -> $($r.${ctx.depth > 0 ? '_chainedRouteLabel' : '_routeLabel'})"\n}`, desc: t('pipe.snipLoop'), tag: 'snippet' },
        { label: '/select', insert: `Select-Object ${uniqueCols.join(', ')}`, desc: t('pipe.snipSelect'), tag: 'snippet' }
      );
    }
    return items;
  }

  function hideScriptSuggest() {
    const box = document.getElementById('pipeScriptSuggest');
    if (box) box.classList.add('hidden');
    pState.scriptSuggest = null;
  }

  function updateScriptSuggest(el) {
    const caret = el.selectionStart ?? el.value.length;
    const before = el.value.slice(0, caret);
    const ctx = getScriptAssistContext(el);
    const isPy = ctx.engine === 'python';

    let triggerKind = null;
    let replaceStart = caret;
    let query = '';
    let propPrefix = '';

    // 1. Slash command at start of line or after whitespace: /foo
    const slashM = /(?:^|[\s(])(\/([\w._-]*))$/.exec(before);
    if (slashM) {
      triggerKind = 'slash';
      replaceStart = caret - slashM[1].length;
      query = slashM[2].toLowerCase();
    } else if (!isPy) {
      // 2. PowerShell property access: $_.foo or $Record.foo or $r.foo
      const propM = /(\$(?:_|Record|r)\.)([\w-]*)$/.exec(before);
      if (propM) {
        triggerKind = 'prop';
        propPrefix = propM[1];
        replaceStart = caret - propM[0].length;
        query = propM[2].toLowerCase();
      } else {
        // 3. PowerShell variable: $Rec... or $In...
        const varM = /(\$[\w_]*)$/.exec(before);
        if (varM) {
          triggerKind = 'var';
          replaceStart = caret - varM[1].length;
          query = varM[1].toLowerCase();
        }
      }
    } else {
      // Python dict key: Record["foo or r['foo
      const pyKeyM = /\b(?:Record|r)\[\s*['"]?([\w-]*)$/.exec(before);
      if (pyKeyM) {
        triggerKind = 'prop';
        replaceStart = caret - pyKeyM[1].length;
        // Include opening quote if typed
        const qM = /\[\s*(['"])[\w-]*$/.exec(before);
        if (qM) replaceStart -= 1;
        query = pyKeyM[1].toLowerCase();
      }
    }

    if (!triggerKind) { hideScriptSuggest(); return; }

    const catalog = buildScriptSuggestCatalog(ctx, triggerKind, propPrefix);
    const filtered = catalog.filter(it => {
      if (!query) return true;
      return it.label.toLowerCase().includes(query)
        || it.insert.toLowerCase().includes(query)
        || (it.desc || '').toLowerCase().includes(query);
    }).slice(0, 14);

    if (!filtered.length) { hideScriptSuggest(); return; }

    let box = document.getElementById('pipeScriptSuggest');
    if (!box) {
      box = document.createElement('div');
      box.id = 'pipeScriptSuggest';
      box.className = 'pipe-script-suggest hidden';
      box.setAttribute('role', 'listbox');
      document.body.appendChild(box);
    }

    pState.scriptSuggest = { el, start: replaceStart, end: caret, items: filtered, active: 0 };
    renderScriptSuggest();

    const r = el.getBoundingClientRect();
    const boxW = 340;
    const left = Math.max(8, Math.min(r.left, window.innerWidth - boxW - 12));
    const spaceBelow = window.innerHeight - r.bottom;
    box.style.left = `${left}px`;
    if (spaceBelow >= 220) {
      box.style.top = `${r.bottom + 4}px`;
      box.style.bottom = 'auto';
    } else {
      box.style.top = 'auto';
      box.style.bottom = `${Math.max(8, window.innerHeight - r.top + 4)}px`;
    }
    box.classList.remove('hidden');
  }

  function renderScriptSuggest() {
    const s = pState.scriptSuggest;
    const box = document.getElementById('pipeScriptSuggest');
    if (!s || !box) return;
    box.innerHTML = `
      <div class="pipe-script-suggest-head">${esc(t('pipe.suggestHeader'))}</div>
      ${s.items.map((it, i) => `
        <button type="button" role="option" class="pipe-script-opt ${i === s.active ? 'is-active' : ''}" onmousedown="event.preventDefault(); chooseScriptSuggest(${i})">
          <span class="pipe-script-opt-main">
            <code class="pipe-script-opt-code">${esc(it.label)}</code>
            ${it.tag ? `<span class="pipe-script-opt-tag">${esc(it.tag)}</span>` : ''}
          </span>
          <span class="pipe-script-opt-desc">${esc(it.desc || '')}</span>
        </button>
      `).join('')}
    `;
    const activeEl = box.querySelector('.pipe-script-opt.is-active');
    activeEl?.scrollIntoView({ block: 'nearest' });
  }

  /* ---------- lightweight syntax highlight overlay (PowerShell / Python) ---------- */

  function highlightScriptCode(code, engine) {
    const src = String(code || '');
    const isPy = (engine || 'powershell').toLowerCase() === 'python';
    let out = '';
    if (isPy) {
      const re = /(#[^\n]*)|("""[\s\S]*?"""|'''[\s\S]*?'''|"(?:\\[\s\S]|[^"\\])*"|'(?:\\[\s\S]|[^'\\])*')|\b(Records|Record|InputFolder|InputFiles|InputRecords|output_records)\b|\b(import|from|as|def|class|return|if|elif|else|for|in|while|with|try|except|finally|raise|pass|break|continue|and|or|not|is|None|True|False|lambda|yield)\b|\b(print|open|len|range|str|int|float|dict|list|set|sorted|enumerate|zip|isinstance)\b|\b(\d+(?:\.\d+)?)\b/g;
      let last = 0;
      let m;
      while ((m = re.exec(src)) !== null) {
        if (m.index > last) out += esc(src.slice(last, m.index));
        const tok = esc(m[0]);
        if (m[1]) out += `<span class="hl-cmt">${tok}</span>`;
        else if (m[2]) out += `<span class="hl-str">${tok}</span>`;
        else if (m[3]) out += `<span class="hl-var">${tok}</span>`;
        else if (m[4]) out += `<span class="hl-kw">${tok}</span>`;
        else if (m[5]) out += `<span class="hl-fn">${tok}</span>`;
        else if (m[6]) out += `<span class="hl-num">${tok}</span>`;
        else out += tok;
        last = re.lastIndex;
      }
      if (last < src.length) out += esc(src.slice(last));
    } else {
      const re = /(#[^\n]*)|("(?:`[\s\S]|[^"])*"|'(?:''|[^'])*')|(\$[A-Za-z_][\w]*(?:\.[A-Za-z_][\w]*)*|\$_\.[A-Za-z_][\w]*|\$_)|\b([A-Z][a-z]+-[A-Z][A-Za-z0-9]+)\b|(^|[\s(])(-[A-Za-z][A-Za-z0-9]*)\b|\b(if|elseif|else|foreach|for|while|switch|try|catch|finally|function|param|return|break|continue|in|begin|process|end)\b|\b(\d+(?:\.\d+)?)\b|(\|)/gi;
      let last = 0;
      let m;
      while ((m = re.exec(src)) !== null) {
        if (m.index > last) out += esc(src.slice(last, m.index));
        if (m[1]) out += `<span class="hl-cmt">${esc(m[0])}</span>`;
        else if (m[2]) out += `<span class="hl-str">${esc(m[0])}</span>`;
        else if (m[3]) out += `<span class="hl-var">${esc(m[0])}</span>`;
        else if (m[4]) out += `<span class="hl-fn">${esc(m[0])}</span>`;
        else if (m[6]) out += `${esc(m[5] || '')}<span class="hl-param">${esc(m[6])}</span>`;
        else if (m[7]) out += `<span class="hl-kw">${esc(m[0])}</span>`;
        else if (m[8]) out += `<span class="hl-num">${esc(m[0])}</span>`;
        else if (m[9]) out += `<span class="hl-op">${esc(m[0])}</span>`;
        else out += esc(m[0]);
        last = re.lastIndex;
      }
      if (last < src.length) out += esc(src.slice(last));
    }
    return src.endsWith('\n') ? `${out}\n` : out;
  }

  function applyFindMarksToPre(pre, matches, currentIdx) {
    if (!pre || !matches || !matches.length) return;
    const walker = document.createTreeWalker(pre, NodeFilter.SHOW_TEXT);
    const nodes = [];
    let offset = 0;
    let node;
    while ((node = walker.nextNode())) {
      const len = node.nodeValue.length;
      nodes.push({ node, start: offset, end: offset + len });
      offset += len;
    }
    let mIdx = 0;
    for (const info of nodes) {
      while (mIdx < matches.length && matches[mIdx].end <= info.start) mIdx++;
      if (mIdx >= matches.length) break;
      if (matches[mIdx].start >= info.end) continue;

      const text = info.node.nodeValue;
      const frag = document.createDocumentFragment();
      let cursor = 0;
      let k = mIdx;
      while (k < matches.length && matches[k].start < info.end) {
        const m = matches[k];
        const segStart = Math.max(0, m.start - info.start);
        const segEnd = Math.min(text.length, m.end - info.start);
        if (segStart > cursor) {
          frag.appendChild(document.createTextNode(text.slice(cursor, segStart)));
        }
        if (segEnd > segStart) {
          const mark = document.createElement('mark');
          mark.className = k === currentIdx ? 'hl-find is-current' : 'hl-find';
          mark.textContent = text.slice(segStart, segEnd);
          frag.appendChild(mark);
        }
        cursor = Math.max(cursor, segEnd);
        if (m.end <= info.end) k++;
        else break;
      }
      if (cursor < text.length) {
        frag.appendChild(document.createTextNode(text.slice(cursor)));
      }
      info.node.parentNode?.replaceChild(frag, info.node);
    }
  }

  function syncCodeHighlight(ta) {
    if (!ta) return;
    const wrap = ta.closest('.pipe-code-editor');
    const pre = wrap?.querySelector('.pipe-code-hl');
    if (!pre) return;
    const ctx = getScriptAssistContext(ta);
    pre.innerHTML = highlightScriptCode(ta.value, ctx.engine);
    if (ta.id === 'pipeCodeEditorTextarea' && pState.editorFind?.open && pState.editorFind.matches.length > 0) {
      applyFindMarksToPre(pre, pState.editorFind.matches, pState.editorFind.index);
    }
    pre.scrollTop = ta.scrollTop;
    pre.scrollLeft = ta.scrollLeft;
    if (ta.clientWidth > 0) pre.style.width = `${ta.clientWidth}px`;
  }

  function enhanceScriptEditor(ta) {
    if (!ta) return;
    if (ta.dataset.hlBound === '1') {
      syncCodeHighlight(ta);
      return;
    }
    ta.dataset.hlBound = '1';
    const wrap = document.createElement('div');
    wrap.className = 'pipe-code-editor';
    const pre = document.createElement('pre');
    pre.className = 'pipe-code-hl';
    pre.setAttribute('aria-hidden', 'true');
    ta.parentNode?.insertBefore(wrap, ta);
    wrap.appendChild(pre);
    wrap.appendChild(ta);
    ta.classList.add('pipe-code-input');
    ta.addEventListener('scroll', () => {
      pre.scrollTop = ta.scrollTop;
      pre.scrollLeft = ta.scrollLeft;
    });
    if (typeof ResizeObserver !== 'undefined') {
      const ro = new ResizeObserver(() => {
        if (ta.clientWidth > 0) pre.style.width = `${ta.clientWidth}px`;
        pre.scrollTop = ta.scrollTop;
      });
      ro.observe(ta);
    }
    syncCodeHighlight(ta);
  }

  function enhanceAllScriptEditors() {
    document.querySelectorAll('#pipePreScript, #adhocScriptCode, textarea[data-script-assist="post"]').forEach(enhanceScriptEditor);
  }

  function chooseScriptSuggest(i) {
    const s = pState.scriptSuggest;
    if (!s || !s.items[i]) return;
    const item = s.items[i];
    const el = s.el;
    replaceTextUndoable(el, s.start, s.end, item.insert);
    hideScriptSuggest();
  }

  function copyGuideSnippet(btn) {
    const pre = btn?.closest('.pipe-guide-snip')?.querySelector('pre');
    if (!pre) return;
    navigator.clipboard?.writeText(pre.textContent || '').then(() => {
      if (typeof showToast === 'function') showToast(t('toast.copied'));
    }).catch(() => {});
  }

  /* ---------- sample payload inspector & rich variable tooltips ---------- */

  function getPostActionRouteDisplayName(act) {
    if (!act || !act.routeId) return '';
    const prof = getProfileByKey(pState.pipeline?.profileKey);
    const matched = (prof?.routes || []).find(r => String(r.id || '').toLowerCase() === String(act.routeId).toLowerCase());
    return matched?.label || act.routeId;
  }

  function getPostActionRootVarDesc(act, mode) {
    const isPerItem = mode === 'per-item';
    if (act && act.trigger === 'route' && act.routeId) {
      const route = getPostActionRouteDisplayName(act);
      return t(isPerItem ? 'pipe.varDescRecordRoute' : 'pipe.varDescRecordsRoute', { route });
    }
    if (act && act.trigger === 'complete') {
      return t(isPerItem ? 'pipe.varDescRecordComplete' : 'pipe.varDescRecordsComplete');
    }
    return t(isPerItem ? 'pipe.varDescRecord' : 'pipe.varDescRecords');
  }

  function inferJsValueType(val) {
    if (val === null || val === undefined) return { kind: 'null', label: 'null' };
    if (Array.isArray(val)) return { kind: 'array', label: `array[${val.length}]` };
    if (typeof val === 'object') return { kind: 'object', label: `object{${Object.keys(val).length}}` };
    if (typeof val === 'boolean') return { kind: 'boolean', label: 'bool' };
    if (typeof val === 'number') return { kind: 'number', label: 'number' };
    return { kind: 'string', label: 'string' };
  }

  function formatPathAccessToken(segments, engine, mode, isPreprocess = false) {
    const isPy = (engine || 'powershell').toLowerCase() === 'python';
    if (isPreprocess) {
      const [first, ...rest] = segments;
      let base = isPy ? first : (String(first).startsWith('$') ? first : `$${first}`);
      for (const seg of rest) {
        if (typeof seg === 'number') base += `[${seg}]`;
        else if (isPy) base += `["${String(seg).replace(/"/g, '\\"')}"]`;
        else base += /^[A-Za-z_]\w*$/.test(seg) ? `.${seg}` : `.'${String(seg).replace(/['‘’‚‛]/g, "'$&")}'`;
      }
      return base;
    }
    const isPerItem = mode === 'per-item';
    let expr = isPy ? (isPerItem ? 'Record' : 'r') : (isPerItem ? '$Record' : '$_');
    for (const seg of segments) {
      if (typeof seg === 'number') {
        expr += `[${seg}]`;
      } else if (isPy) {
        expr += `["${String(seg).replace(/"/g, '\\"')}"]`;
      } else {
        expr += /^[A-Za-z_]\w*$/.test(seg) ? `.${seg}` : `.'${String(seg).replace(/['‘’‚‛]/g, "'$&")}'`;
      }
    }
    return expr;
  }

  function formatInlineValuePreview(val, maxLen = 76) {
    if (val === null) return 'null';
    if (val === undefined) return 'undefined';
    if (typeof val === 'boolean' || typeof val === 'number') return String(val);
    if (typeof val === 'string') {
      const flat = val.replace(/\r?\n/g, ' ↵ ');
      const clipped = flat.length > maxLen ? `${flat.slice(0, maxLen)}…` : flat;
      return `"${clipped}"`;
    }
    if (Array.isArray(val)) {
      if (val.length === 0) return '[]';
      if (val.every(v => v === null || typeof v !== 'object')) {
        const joined = `[${val.slice(0, 4).map(v => typeof v === 'string' ? `"${v}"` : String(v)).join(', ')}${val.length > 4 ? ', …' : ''}]`;
        return joined.length <= maxLen ? joined : `[${val.length} items]`;
      }
      return `[${val.length} items]`;
    }
    const keys = Object.keys(val);
    if (!keys.length) return '{}';
    const preview = `{ ${keys.slice(0, 4).join(', ')}${keys.length > 4 ? ', …' : ''} }`;
    return preview.length <= maxLen ? preview : `{${keys.length} keys}`;
  }

  function formatTooltipSampleValue(val, maxLen = 4000) {
    if (val === undefined) return '';
    if (val === null) return 'null';
    if (typeof val === 'string') {
      const clipped = val.length > maxLen ? `${val.slice(0, maxLen)}…` : val;
      return `"${clipped}"`;
    }
    if (typeof val === 'number' || typeof val === 'boolean') return String(val);
    try {
      const json = JSON.stringify(val, null, 2);
      return json.length > maxLen ? `${json.slice(0, maxLen)}\n…` : json;
    } catch {
      return String(val);
    }
  }

  function recordToScriptPayload(rec, fallbackRouteId = '', includeChain = false) {
    const out = Object.assign({}, rec?.fields || {});
    out._recordId = rec?.recordId ?? 'rec-1';
    out._index = rec?.index ?? 1;
    out._source = rec?.source ?? (out.source || 'sample-1');
    out._status = rec?.status ?? 'ok';
    const isSkip = !!(rec?.skippedAi || rec?.branchSkippedAi);
    if (rec?.branchId) {
      out._branch = rec.branchId;
      out._branchLabel = rec.branchLabel || rec.branchId;
      out._profileKey = rec.profileKey ?? rec.branchProfileKey ?? null;
      out._skippedAi = isSkip;
    }
    if (isSkip && !rec?.execution) {
      out._route = null;
      out._routeLabel = null;
      out._primaryProbability = null;
      out._answers = null;
    } else {
      out._route = rec?.execution?.route ?? (fallbackRouteId || 'approve');
      out._routeLabel = rec?.execution?.routeLabel ?? out._route;
      out._primaryProbability = rec?.execution?.primaryProbability ?? 0.85;
      out._answers = rec?.execution?.answers ?? [];
    }
    const chained = Array.isArray(rec?.chainedResults) ? rec.chainedResults : [];
    if (chained.length > 0) {
      const last = chained[chained.length - 1];
      out._chainedRoute = last?.execution?.route ?? '';
      out._chainedRouteLabel = last?.execution?.routeLabel ?? '';
      out._chained = chained.map(c => ({
        actionId: c.actionId,
        targetProfileKey: c.targetProfileKey,
        route: c.execution?.route ?? '',
        routeLabel: c.execution?.routeLabel ?? '',
        primaryProbability: c.execution?.primaryProbability ?? null
      }));
    } else if (includeChain) {
      out._chainedRoute = 'escalate';
      out._chainedRouteLabel = 'Escalate';
      out._chained = [{
        actionId: 'chain-1',
        targetProfileKey: 'next-profile',
        route: 'escalate',
        routeLabel: 'Escalate',
        primaryProbability: 0.82
      }];
    }
    return out;
  }

  function buildSyntheticPostPayload(act, depth) {
    const upstream = inferUpstreamRecordFields();
    const out = {};
    const fields = upstream.fields.length ? upstream.fields : ['source', 'fileName', 'sizeBytes', 'content'];
    fields.forEach(f => {
      const low = f.toLowerCase();
      if (low.includes('count') || low.includes('size') || low.includes('total') || low.includes('amount') || low.includes('tax') || low.includes('subtotal') || low === 'row') {
        out[f] = 1000;
      } else if (low === 'root' || low.includes('folder') || low.includes('dir')) {
        out[f] = sampleDataRoot();
      } else if (low.includes('path')) {
        out[f] = sampleJoin(sampleDataInput(), 'sample.txt');
      } else if (low === 'source' || low === 'filename') {
        out[f] = 'sample-001.txt';
      } else if (low.includes('json')) {
        out[f] = '{}';
      } else {
        out[f] = `<${f}>`;
      }
    });
    const prof = getProfileByKey(pState.pipeline?.profileKey);
    const matchedRoute = (prof?.routes || []).find(r => r.id === act?.routeId) || prof?.routes?.[0];
    const sampleAnswers = (prof?.questions || []).slice(0, 2).map(q => ({
      name: q.name,
      kind: q.kind,
      probability: q.kind === 'boolean' ? 0.85 : null,
      value: q.kind === 'choice' ? (q.options?.[0]?.value || 'option1') : null,
      level: q.kind === 'score' ? (q.levels?.[0]?.label || 'High') : null,
      reason: 'Sample explanation'
    }));
    out._recordId = 'rec-1';
    out._index = 1;
    out._source = out.source || 'sample-001.txt';
    out._status = 'ok';
    out._route = matchedRoute?.id || act?.routeId || 'hold';
    out._routeLabel = matchedRoute?.label || out._route;
    out._primaryProbability = 0.85;
    out._answers = sampleAnswers.length ? sampleAnswers : [{ name: 'hasRisk', kind: 'boolean', probability: 0.85, reason: 'Sample' }];
    if (depth > 0) {
      out._chainedRoute = 'escalate';
      out._chainedRouteLabel = 'Escalate';
      out._chained = [{ actionId: 'chain-1', targetProfileKey: 'next-profile', route: 'escalate', routeLabel: 'Escalate', primaryProbability: 0.82 }];
    }
    return out;
  }

  function getPostScriptSampleContext(act, actionPath) {
    const depth = Math.max(0, pathDepth(actionPath || '') - 1);
    const branchId = branchIdForPath(actionPath || '');
    const runRecs = Array.isArray(pState.runResult?.records) ? pState.runResult.records : [];
    const scopedRunRecs = branchId
      ? runRecs.filter(r => (r.branchId || '').toLowerCase() === branchId.toLowerCase())
      : runRecs;
    if (scopedRunRecs.length > 0) {
      let filtered = scopedRunRecs;
      let isFiltered = false;
      if (act && act.trigger === 'route' && act.routeId) {
        const parentPath = parentPathOf(actionPath || '');
        const parentAct = (parentPath && !isBranchNodePath(parentPath)) ? getActionByPath(parentPath) : null;
        const matched = scopedRunRecs.filter(r => {
          const exec = parentAct
            ? (r.chainedResults || []).slice().reverse().find(c => String(c.actionId || '').toLowerCase() === String(parentAct.id || '').toLowerCase())?.execution
            : r.execution;
          return exec && !exec.errorKind && String(exec.route || '').toLowerCase() === String(act.routeId).toLowerCase();
        });
        if (matched.length > 0) {
          filtered = matched;
          isFiltered = true;
        }
      }
      return {
        payloads: filtered.map(r => recordToScriptPayload(r, act?.routeId || '', depth > 0)),
        source: isFiltered ? 'run-filtered' : 'run',
        routeId: act?.routeId || '',
        isReal: true
      };
    }

    const prevRecs = Array.isArray(pState.previewResult?.records) ? pState.previewResult.records : [];
    const scopedPrevRecs = branchId
      ? prevRecs.filter(r => (r.branchId || '').toLowerCase() === branchId.toLowerCase())
      : prevRecs;
    if (scopedPrevRecs.length > 0) {
      return {
        payloads: scopedPrevRecs.map(r => recordToScriptPayload(r, act?.routeId || '', depth > 0)),
        source: 'preview',
        routeId: act?.routeId || '',
        isReal: true
      };
    }

    return {
      payloads: [buildSyntheticPostPayload(act, depth)],
      source: 'sample',
      routeId: act?.routeId || '',
      isReal: false
    };
  }

  function getPreprocessSampleContext(engine) {
    const isPy = (engine || 'powershell').toLowerCase() === 'python';
    const inp = pState.pipeline?.input || {};
    const folder = inp.folderPath || sampleDataInput();
    const staged = Array.isArray(pState.browserFiles) ? pState.browserFiles : [];
    const prevRecs = Array.isArray(pState.previewResult?.records) ? pState.previewResult.records : [];
    const files = staged.length
      ? staged.slice(0, 5).map(f => f.relativePath || f.name)
      : prevRecs.length
        ? prevRecs.slice(0, 5).map(r => r.fields?.path || r.source || 'file.txt')
        : [sampleJoin(folder, 'sample-001.txt'), sampleJoin(folder, 'sample-002.txt')];
    const inRecs = prevRecs.length ? prevRecs.slice(0, 2).map(r => r.fields || {}) : [];
    const payload = isPy
      ? { InputFolder: folder, InputFiles: files, InputRecords: inRecs }
      : { $InputFolder: folder, $InputFiles: files, $InputRecords: inRecs };
    return { payload, isReal: staged.length > 0 || prevRecs.length > 0 };
  }

  function highlightJsonHtml(value) {
    const json = JSON.stringify(value, null, 2) || '';
    const re = /("(?:\\.|[^"\\])*")(\s*:)?|\b(true|false|null)\b|(-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)/g;
    let out = '';
    let last = 0;
    let m;
    while ((m = re.exec(json)) !== null) {
      if (m.index > last) out += esc(json.slice(last, m.index));
      if (m[1]) {
        if (m[2]) out += `<span class="hl-var">${esc(m[1])}</span>${esc(m[2])}`;
        else out += `<span class="hl-str">${esc(m[1])}</span>`;
      } else if (m[3]) {
        out += `<span class="hl-kw">${esc(m[3])}</span>`;
      } else if (m[4]) {
        out += `<span class="hl-num">${esc(m[4])}</span>`;
      }
      last = re.lastIndex;
    }
    if (last < json.length) out += esc(json.slice(last));
    return out;
  }

  function renderInspectorTreeNodes(obj, pathPrefix, engine, mode, isPreprocess, depth = 0) {
    if (obj === null || typeof obj !== 'object') return '';
    const entries = Array.isArray(obj)
      ? obj.slice(0, 10).map((v, i) => [i, v])
      : Object.entries(obj);
    const truncated = Array.isArray(obj) && obj.length > 10 ? obj.length - 10 : 0;

    let html = entries.map(([key, val]) => {
      const segs = [...pathPrefix, key];
      const tok = formatPathAccessToken(segs, engine, mode, isPreprocess);
      const vt = inferJsValueType(val);
      const isContainer = (vt.kind === 'object' || vt.kind === 'array') && (Array.isArray(val) ? val.length > 0 : Object.keys(val).length > 0);
      const keyLabel = typeof key === 'number' ? `[${key}]` : String(key);
      const keyCls = typeof key === 'string' && key.startsWith('_chained') ? 'is-chain'
        : typeof key === 'string' && key.startsWith('_') ? 'is-decision'
        : typeof key === 'string' && key.startsWith('$') ? 'is-root'
        : 'is-upstream';
      const escapedTok = jsAttr(esc(tok));

      if (isContainer && depth < 3) {
        const openAttr = depth === 0 && (key === 'checks' || key === '_answers' || key === '$InputFiles' || key === 'InputFiles') ? '' : '';
        return `
          <details class="pipe-tree-node is-branch" ${openAttr}>
            <summary class="pipe-tree-row">
              <span class="pipe-tree-caret" aria-hidden="true">▸</span>
              <span class="pipe-tree-key ${keyCls}">${esc(keyLabel)}</span>
              <span class="pipe-tree-type is-${vt.kind}">${esc(vt.label)}</span>
              <span class="pipe-tree-val">${esc(formatInlineValuePreview(val, 42))}</span>
              <button type="button" class="pipe-tree-ins-btn" title="${esc(tok)}" onclick="event.preventDefault(); event.stopPropagation(); insertCodeEditorToken('${escapedTok}')">${esc(t('pipe.inspectInsertTag'))}</button>
            </summary>
            <div class="pipe-tree-children">
              ${renderInspectorTreeNodes(val, segs, engine, mode, isPreprocess, depth + 1)}
            </div>
          </details>
        `;
      }

      return `
        <button type="button" class="pipe-tree-row pipe-tree-leaf" title="${esc(tok)} — ${esc(t('pipe.tipClickInsert'))}" onclick="insertCodeEditorToken('${escapedTok}')">
          <span class="pipe-tree-dot" aria-hidden="true"></span>
          <span class="pipe-tree-key ${keyCls}">${esc(keyLabel)}</span>
          <span class="pipe-tree-type is-${vt.kind}">${esc(vt.label)}</span>
          <span class="pipe-tree-val is-${vt.kind}">${esc(formatInlineValuePreview(val, 58))}</span>
          <span class="pipe-tree-hover-tok mono">${esc(tok)}</span>
        </button>
      `;
    }).join('');

    if (truncated > 0) {
      html += `<div class="pipe-tree-more muted small">… +${truncated} more</div>`;
    }
    return html;
  }

  function renderCodeEditorInspector() {
    const m = pState.editorModal;
    const panel = document.getElementById('pipeCodeEditorInspector');
    const stage = document.getElementById('pipeCodeEditorStage');
    const toggleBtn = document.getElementById('pipeCodeEditorInspectToggle');
    if (!panel || !stage) return;

    const supported = !!(m && (m.kind === 'post-script' || m.kind === 'preprocess'));
    toggleBtn?.classList.toggle('hidden', !supported);
    if (!supported) {
      panel.classList.add('hidden');
      stage.classList.remove('has-inspector');
      return;
    }

    const isOpen = !!pState.editorInspectorOpen;
    toggleBtn?.setAttribute('aria-pressed', isOpen ? 'true' : 'false');
    toggleBtn?.classList.toggle('is-active', isOpen);
    panel.classList.toggle('hidden', !isOpen);
    stage.classList.toggle('has-inspector', isOpen);
    if (!isOpen) return;

    const view = pState.editorInspectorView === 'json' ? 'json' : 'tree';

    if (m.kind === 'preprocess') {
      const engine = (document.getElementById('pipeCodeEditorEngine')?.value || pState.pipeline?.preprocess?.engine || 'powershell').toLowerCase();
      const isPy = engine === 'python';
      const ctx = getPreprocessSampleContext(engine);
      const guideText = t(isPy ? 'pipe.inspectGuidePrePy' : 'pipe.inspectGuidePrePs');
      const bodyHtml = view === 'json'
        ? `<pre class="pipe-inspect-json">${highlightJsonHtml(ctx.payload)}</pre>`
        : `<div class="pipe-tree-list">${renderInspectorTreeNodes(ctx.payload, [], engine, 'batch', true, 0)}</div>`;

      panel.innerHTML = `
        <div class="pipe-inspect-head">
          <div class="pipe-inspect-title-row">
            <code class="pipe-inspect-root">${isPy ? 'Input*' : '$Input*'}</code>
            <span class="pipe-inspect-src ${ctx.isReal ? 'is-real' : 'is-sample'}">${esc(t('pipe.inspectSrcCurrent'))}</span>
          </div>
          <div class="pipe-inspect-controls">
            <div class="pipe-inspect-tabs" role="tablist">
              <button type="button" class="pipe-inspect-tab ${view === 'tree' ? 'active' : ''}" onclick="setCodeEditorInspectorView('tree')">${esc(t('pipe.inspectViewTree'))}</button>
              <button type="button" class="pipe-inspect-tab ${view === 'json' ? 'active' : ''}" onclick="setCodeEditorInspectorView('json')">${esc(t('pipe.inspectViewJson'))}</button>
            </div>
            <button type="button" class="btn btn-ghost btn-sm pipe-inspect-copy" onclick="copyCodeEditorInspectorJson()">${esc(t('common.copy'))}</button>
          </div>
        </div>
        <div class="pipe-inspect-guide">${esc(guideText)}</div>
        <div class="pipe-inspect-body">${bodyHtml}</div>
        <div class="pipe-inspect-foot muted small">${esc(t('pipe.inspectClickHint'))}</div>
      `;
      panel._jsonValue = ctx.payload;
      return;
    }

    // post-script
    const act = getActionByPath(m.actionPath);
    const engine = (document.getElementById('pipeCodeEditorEngine')?.value || act?.scriptEngine || 'powershell').toLowerCase();
    const mode = (document.getElementById('pipeCodeEditorMode')?.value || act?.executionMode || 'batch') === 'per-item' ? 'per-item' : 'batch';
    const isPy = engine === 'python';
    const rootVar = isPy
      ? (mode === 'per-item' ? 'Record' : 'Records')
      : (mode === 'per-item' ? '$Record' : '$Records');

    const ctx = getPostScriptSampleContext(act, m.actionPath);
    const total = ctx.payloads.length;
    if (pState.editorInspectorIndex >= total || pState.editorInspectorIndex < 0) {
      pState.editorInspectorIndex = 0;
    }
    const idx = pState.editorInspectorIndex;
    const currentRecord = ctx.payloads[idx] || {};

    const srcLabel = ctx.source === 'run-filtered'
      ? t('pipe.inspectSrcRunFiltered', { route: ctx.routeId, n: total })
      : ctx.source === 'run'
        ? t('pipe.inspectSrcRun', { n: total })
        : ctx.source === 'preview'
          ? t('pipe.inspectSrcPreview', { n: total })
          : t('pipe.inspectSrcSample');

    const isRouteScoped = !!(act && act.trigger === 'route' && act.routeId);
    const routeDisp = isRouteScoped ? getPostActionRouteDisplayName(act) : '';
    const scopeKey = mode === 'per-item'
      ? (isRouteScoped ? 'pipe.inspectScopeRouteItem' : 'pipe.inspectScopeCompleteItem')
      : (isRouteScoped ? 'pipe.inspectScopeRouteBatch' : 'pipe.inspectScopeCompleteBatch');
    const accessKey = isPy
      ? (mode === 'per-item' ? 'pipe.inspectAccessPyItem' : 'pipe.inspectAccessPyBatch')
      : (mode === 'per-item' ? 'pipe.inspectAccessPsItem' : 'pipe.inspectAccessPsBatch');
    const guideText = `${t(scopeKey, { route: routeDisp, n: total })} ${t(accessKey)}`;

    const jsonTarget = mode === 'per-item' ? currentRecord : [currentRecord];
    const elemBannerHtml = mode === 'batch'
      ? `<div class="pipe-tree-elem-banner mono">${esc(t(isPy ? 'pipe.inspectTreeElemPy' : 'pipe.inspectTreeElemPs', { i: idx }))}</div>`
      : '';
    const bodyHtml = view === 'json'
      ? `<pre class="pipe-inspect-json">${highlightJsonHtml(jsonTarget)}</pre>`
      : `${elemBannerHtml}<div class="pipe-tree-list ${mode === 'batch' ? 'is-elem-indented' : ''}">${renderInspectorTreeNodes(currentRecord, [], engine, mode, false, 0)}</div>`;

    const pagerHtml = total > 1 ? `
      <div class="pipe-inspect-pager">
        <button type="button" class="pipe-inspect-step" onclick="stepCodeEditorInspectorRecord(-1)" aria-label="Previous">‹</button>
        <span class="mono">${idx + 1}/${total}</span>
        <button type="button" class="pipe-inspect-step" onclick="stepCodeEditorInspectorRecord(1)" aria-label="Next">›</button>
      </div>
    ` : '';

    panel.innerHTML = `
      <div class="pipe-inspect-head">
        <div class="pipe-inspect-title-row">
          <code class="pipe-inspect-root">${esc(rootVar)}</code>
          <span class="pipe-inspect-src ${ctx.isReal ? 'is-real' : 'is-sample'}">${esc(srcLabel)}</span>
          ${pagerHtml}
        </div>
        <div class="pipe-inspect-controls">
          <div class="pipe-inspect-tabs" role="tablist">
            <button type="button" class="pipe-inspect-tab ${view === 'tree' ? 'active' : ''}" onclick="setCodeEditorInspectorView('tree')">${esc(t('pipe.inspectViewTree'))}</button>
            <button type="button" class="pipe-inspect-tab ${view === 'json' ? 'active' : ''}" onclick="setCodeEditorInspectorView('json')">${esc(t('pipe.inspectViewJson'))}</button>
          </div>
          <button type="button" class="btn btn-ghost btn-sm pipe-inspect-copy" onclick="copyCodeEditorInspectorJson()">${esc(t('common.copy'))}</button>
        </div>
      </div>
      <div class="pipe-inspect-guide">${esc(guideText)}</div>
      <div class="pipe-inspect-body">${bodyHtml}</div>
      <div class="pipe-inspect-foot muted small">${esc(t('pipe.inspectClickHint'))}</div>
    `;
    panel._jsonValue = jsonTarget;
  }

  function toggleCodeEditorInspector() {
    pState.editorInspectorOpen = !pState.editorInspectorOpen;
    try { localStorage.setItem('ds.pipeEditorInspector', pState.editorInspectorOpen ? '1' : '0'); } catch { /* ignore */ }
    renderCodeEditorInspector();
    const ta = document.getElementById('pipeCodeEditorTextarea');
    if (ta) requestAnimationFrame(() => {
      syncCodeHighlight(ta);
      renderCodeEditorGutter();
    });
  }

  function setCodeEditorInspectorView(view) {
    pState.editorInspectorView = view === 'json' ? 'json' : 'tree';
    renderCodeEditorInspector();
  }

  function stepCodeEditorInspectorRecord(delta) {
    const m = pState.editorModal;
    if (!m || m.kind !== 'post-script') return;
    const act = getActionByPath(m.actionPath);
    const ctx = getPostScriptSampleContext(act, m.actionPath);
    const total = ctx.payloads.length;
    if (total <= 1) return;
    pState.editorInspectorIndex = (pState.editorInspectorIndex + delta + total) % total;
    renderCodeEditorInspector();
  }

  function copyCodeEditorInspectorJson() {
    const panel = document.getElementById('pipeCodeEditorInspector');
    if (!panel || panel._jsonValue === undefined) return;
    const text = JSON.stringify(panel._jsonValue, null, 2);
    navigator.clipboard?.writeText(text).then(() => {
      if (typeof showToast === 'function') showToast(t('toast.copied'));
    }).catch(() => {});
  }

  /* ---------- rich hover tooltip for variable chips ---------- */

  let varTooltipHideTimer = null;

  function cancelVarTooltipHide() {
    if (varTooltipHideTimer) {
      clearTimeout(varTooltipHideTimer);
      varTooltipHideTimer = null;
    }
  }

  function scheduleVarTooltipHide(delayMs = 180) {
    cancelVarTooltipHide();
    varTooltipHideTimer = setTimeout(() => {
      varTooltipHideTimer = null;
      hideVarTooltip();
    }, delayMs);
  }

  function ensureVarTooltipEl() {
    let tip = document.getElementById('pipeVarTooltip');
    if (!tip) {
      tip = document.createElement('div');
      tip.id = 'pipeVarTooltip';
      tip.className = 'pipe-var-tooltip hidden';
      tip.setAttribute('role', 'tooltip');
      tip.addEventListener('mouseenter', () => cancelVarTooltipHide());
      tip.addEventListener('mouseleave', e => {
        if (!e.relatedTarget?.closest?.('.pipe-field-chip[data-var-tip="1"]')) {
          scheduleVarTooltipHide(150);
        }
      });
      document.body.appendChild(tip);
    }
    return tip;
  }

  function hideVarTooltip() {
    cancelVarTooltipHide();
    const tip = document.getElementById('pipeVarTooltip');
    if (tip) tip.classList.add('hidden');
  }

  function copyVarTooltipSample() {
    const tip = document.getElementById('pipeVarTooltip');
    const pre = tip?.querySelector('.pipe-var-tip-pre');
    if (!pre) return;
    navigator.clipboard?.writeText(pre.textContent || '').then(() => {
      if (typeof showToast === 'function') showToast(t('toast.copied'));
    }).catch(() => {});
  }

  function showVarTooltipForChip(chip) {
    if (!chip || chip.dataset?.varTip !== '1') return;
    cancelVarTooltipHide();
    const field = chip.dataset.varField || '';
    const token = chip.dataset.varToken || '';
    const desc = chip.dataset.varDesc || '';
    const engine = (chip.dataset.varEngine || 'powershell').toLowerCase();
    const mode = chip.dataset.varMode || 'batch';
    const actionPath = chip.dataset.varPath || '';
    const isPy = engine === 'python';

    let typeLabel = '';
    let typeKind = 'string';
    let sampleText = '';
    let hasRealSample = false;
    let extraSyntax = '';

    if (field === '__pre__') {
      const ctx = getPreprocessSampleContext(engine);
      const val = ctx.payload[token];
      if (val !== undefined) {
        const vt = inferJsValueType(val);
        typeLabel = vt.label;
        typeKind = vt.kind;
        sampleText = formatTooltipSampleValue(val, 4000);
        hasRealSample = ctx.isReal;
      }
    } else {
      const act = actionPath ? getActionByPath(actionPath) : null;
      const ctx = getPostScriptSampleContext(act, actionPath);
      const rec = ctx.payloads[0] || {};
      hasRealSample = ctx.isReal;

      if (field === '__root__') {
        if (mode === 'per-item') {
          typeLabel = isPy ? 'dict' : 'PSCustomObject';
          typeKind = 'object';
          sampleText = formatTooltipSampleValue(rec, 4000);
          extraSyntax = isPy ? 'Record["field"]' : '$Record.field';
        } else {
          typeLabel = isPy ? `list[dict] (${ctx.payloads.length})` : `Object[] (${ctx.payloads.length})`;
          typeKind = 'array';
          sampleText = formatTooltipSampleValue([rec], 4000);
          extraSyntax = isPy ? 'Records[0]["field"] / for r in Records:' : '$Records[0].field / foreach ($r in $Records)';
        }
      } else if (field) {
        const val = rec[field];
        const vt = inferJsValueType(val);
        typeLabel = vt.label;
        typeKind = vt.kind;
        sampleText = formatTooltipSampleValue(val, 4000);
        if (mode === 'batch') {
          extraSyntax = isPy
            ? `Records[0]["${field}"]`
            : (/^[A-Za-z_]\w*$/.test(field) ? `$Records[0].${field}` : `$Records[0].'${field}'`);
        }
      }
    }

    const tip = ensureVarTooltipEl();
    tip.innerHTML = `
      <div class="pipe-var-tip-head">
        <code class="pipe-var-tip-name">${esc(field === '__root__' || field === '__pre__' ? token : field)}</code>
        ${typeLabel ? `<span class="pipe-tree-type is-${esc(typeKind)}">${esc(typeLabel)}</span>` : ''}
      </div>
      ${desc ? `<div class="pipe-var-tip-desc">${esc(desc)}</div>` : ''}
      <div class="pipe-var-tip-sec">
        <span class="pipe-var-tip-label">${esc(t('pipe.tipSyntax'))}</span>
        <div class="pipe-var-tip-codes">
          <code>${esc(token)}</code>
          ${extraSyntax ? `<code>${esc(extraSyntax)}</code>` : ''}
        </div>
      </div>
      ${sampleText ? `
        <div class="pipe-var-tip-sec">
          <div class="pipe-var-tip-sec-head">
            <span class="pipe-var-tip-label">${esc(t('pipe.tipSample'))}${hasRealSample ? '' : ` (${esc(t('pipe.inspectSrcSample'))})`}</span>
            <button type="button" class="pipe-var-tip-copy" onclick="copyVarTooltipSample()">${esc(t('common.copy'))}</button>
          </div>
          <pre class="pipe-var-tip-pre">${esc(sampleText)}</pre>
        </div>
      ` : `
        <div class="pipe-var-tip-sec muted small">${esc(t('pipe.tipNoSample'))}</div>
      `}
      <div class="pipe-var-tip-foot">${esc(t('pipe.tipClickInsert'))}</div>
    `;

    tip.classList.remove('hidden');
    const r = chip.getBoundingClientRect();
    const tw = tip.offsetWidth || 360;
    const th = tip.offsetHeight || 200;
    const left = Math.max(8, Math.min(r.left, window.innerWidth - tw - 12));
    const spaceBelow = window.innerHeight - r.bottom;
    const top = spaceBelow >= th + 8 ? r.bottom + 4 : Math.max(8, r.top - th - 4);
    tip.style.left = `${left}px`;
    tip.style.top = `${top}px`;
  }

  if (!window.__pipeVarTooltipBound) {
    window.__pipeVarTooltipBound = true;
    document.addEventListener('mouseover', e => {
      const chip = e.target?.closest?.('.pipe-field-chip[data-var-tip="1"]');
      if (chip) showVarTooltipForChip(chip);
    });
    document.addEventListener('mouseout', e => {
      const chip = e.target?.closest?.('.pipe-field-chip[data-var-tip="1"]');
      if (chip && !chip.contains(e.relatedTarget)) {
        const tip = document.getElementById('pipeVarTooltip');
        if (tip && tip.contains(e.relatedTarget)) return;
        scheduleVarTooltipHide(180);
      }
    });
    document.addEventListener('focusin', e => {
      const chip = e.target?.closest?.('.pipe-field-chip[data-var-tip="1"]');
      if (chip) showVarTooltipForChip(chip);
    });
    document.addEventListener('focusout', e => {
      const chip = e.target?.closest?.('.pipe-field-chip[data-var-tip="1"]');
      if (chip) {
        const tip = document.getElementById('pipeVarTooltip');
        if (tip && tip.contains(e.relatedTarget)) return;
        scheduleVarTooltipHide(150);
      }
    });
    document.addEventListener('mousedown', e => {
      const tip = document.getElementById('pipeVarTooltip');
      if (tip && tip.contains(e.target)) return;
      hideVarTooltip();
    });
  }

  /* ---------- expanded script / template editor modal ---------- */

  function isCodeEditorModalOpen() {
    const modal = document.getElementById('pipeCodeEditorModal');
    return !!(modal && !modal.classList.contains('hidden') && pState.editorModal);
  }

  function getEditorCaretLineCol(ta) {
    if (!ta) return { line: 1, col: 1 };
    const pos = ta.selectionStart ?? 0;
    const before = (ta.value || '').slice(0, pos);
    const parts = before.split('\n');
    return { line: parts.length, col: parts[parts.length - 1].length + 1 };
  }

  function ensureEditorLineMeasurer() {
    let el = document.getElementById('pipeCodeEditorMeasure');
    if (!el) {
      el = document.createElement('div');
      el.id = 'pipeCodeEditorMeasure';
      el.setAttribute('aria-hidden', 'true');
      Object.assign(el.style, {
        position: 'fixed',
        top: '-99999px',
        left: '-99999px',
        visibility: 'hidden',
        pointerEvents: 'none',
        boxSizing: 'border-box',
        whiteSpace: 'pre-wrap',
        wordWrap: 'break-word',
        overflowWrap: 'break-word',
        tabSize: '4'
      });
      document.body.appendChild(el);
    }
    return el;
  }

  function renderCodeEditorGutter() {
    const ta = document.getElementById('pipeCodeEditorTextarea');
    const gutter = document.getElementById('pipeCodeEditorGutter');
    if (!ta || !gutter) return;
    const val = ta.value || '';
    const lines = val.split('\n');
    const { line: activeLine } = getEditorCaretLineCol(ta);

    const cs = window.getComputedStyle(ta);
    const contentWidth = ta.clientWidth - (parseFloat(cs.paddingLeft) || 0) - (parseFloat(cs.paddingRight) || 0);
    let heights = null;
    if (contentWidth > 20) {
      const m = ensureEditorLineMeasurer();
      m.style.width = `${contentWidth}px`;
      m.style.fontFamily = cs.fontFamily;
      m.style.fontSize = cs.fontSize;
      m.style.lineHeight = cs.lineHeight;
      m.style.letterSpacing = cs.letterSpacing;
      const frag = document.createDocumentFragment();
      for (let i = 0; i < lines.length; i++) {
        const d = document.createElement('div');
        d.textContent = lines[i] || '\u200b';
        frag.appendChild(d);
      }
      m.innerHTML = '';
      m.appendChild(frag);
      heights = Array.from(m.children, c => c.getBoundingClientRect().height);
    }

    const rows = [];
    const errLines = pState.editorErrorLines || new Set();
    for (let i = 0; i < lines.length; i++) {
      const ln = i + 1;
      const hStyle = heights && heights[i] > 0 ? ` style="height:${heights[i].toFixed(2)}px"` : '';
      const cls = `pipe-gutter-ln${ln === activeLine ? ' is-active' : ''}${errLines.has(ln) ? ' is-error' : ''}`;
      rows.push(`<div class="${cls}"${hStyle}>${ln}</div>`);
    }
    gutter.innerHTML = rows.join('');
    gutter.scrollTop = ta.scrollTop;
  }

  function bindCodeEditorGutterSync(ta) {
    if (!ta || ta.dataset.gutterBound === '1') return;
    ta.dataset.gutterBound = '1';
    ta.addEventListener('scroll', () => {
      const gutter = document.getElementById('pipeCodeEditorGutter');
      if (gutter) gutter.scrollTop = ta.scrollTop;
    });
    ['keyup', 'click', 'mouseup', 'select'].forEach(evName => {
      ta.addEventListener(evName, () => {
        renderCodeEditorGutter();
        updateCodeEditorStats();
      });
    });
    if (typeof ResizeObserver !== 'undefined') {
      const ro = new ResizeObserver(() => {
        if (isCodeEditorModalOpen()) renderCodeEditorGutter();
      });
      ro.observe(ta);
    }
  }

  /* ---------- editor modal find (Ctrl+F) ---------- */

  function computeCodeEditorFindMatches(preservePos = false) {
    const ta = document.getElementById('pipeCodeEditorTextarea');
    const countEl = document.getElementById('pipeCodeEditorFindCount');
    const f = pState.editorFind;
    if (!ta || !f) return;
    const q = f.query || '';
    const text = ta.value || '';
    const matches = [];
    if (q.length > 0) {
      const hay = f.caseSensitive ? text : text.toLowerCase();
      const needle = f.caseSensitive ? q : q.toLowerCase();
      let from = 0;
      while (from <= hay.length) {
        const idx = hay.indexOf(needle, from);
        if (idx === -1) break;
        matches.push({ start: idx, end: idx + q.length });
        from = idx + Math.max(1, needle.length);
      }
    }
    f.matches = matches;
    if (!matches.length) {
      f.index = -1;
      if (countEl) countEl.textContent = q ? t('pipe.editorFindNone') : '';
      countEl?.classList.toggle('is-empty', !!q);
    } else {
      if (!preservePos || f.index < 0 || f.index >= matches.length) {
        const caret = ta.selectionStart ?? 0;
        const nextIdx = matches.findIndex(m => m.start >= caret);
        f.index = nextIdx >= 0 ? nextIdx : 0;
      }
      if (countEl) countEl.textContent = `${f.index + 1} / ${matches.length}`;
      countEl?.classList.remove('is-empty');
    }
    syncCodeHighlight(ta);
  }

  function revealCodeEditorMatch(index, focusTextarea = false) {
    const ta = document.getElementById('pipeCodeEditorTextarea');
    const f = pState.editorFind;
    if (!ta || !f || !f.matches[index]) return;
    const m = f.matches[index];
    const lineIdx = (ta.value || '').slice(0, m.start).split('\n').length - 1;
    const cs = window.getComputedStyle(ta);
    const lh = parseFloat(cs.lineHeight) || 20.8;
    const targetScroll = Math.max(0, lineIdx * lh - ta.clientHeight * 0.35);
    ta.scrollTop = targetScroll;
    const gutter = document.getElementById('pipeCodeEditorGutter');
    if (gutter) gutter.scrollTop = ta.scrollTop;
    if (focusTextarea) {
      ta.focus();
      ta.setSelectionRange(m.start, m.end);
    } else {
      try { ta.setSelectionRange(m.start, m.end); } catch { /* ignore */ }
    }
    renderCodeEditorGutter();
    updateCodeEditorStats();
    syncCodeHighlight(ta);
  }

  function openCodeEditorFind() {
    const bar = document.getElementById('pipeCodeEditorFindBar');
    const input = document.getElementById('pipeCodeEditorFindInput');
    const ta = document.getElementById('pipeCodeEditorTextarea');
    if (!bar || !input || !ta) return;
    pState.editorFind.open = true;
    bar.classList.remove('hidden');
    const selStart = ta.selectionStart ?? 0;
    const selEnd = ta.selectionEnd ?? 0;
    if (selEnd > selStart && selEnd - selStart <= 120) {
      const selText = ta.value.slice(selStart, selEnd);
      if (!selText.includes('\n')) {
        pState.editorFind.query = selText;
        input.value = selText;
      }
    } else {
      input.value = pState.editorFind.query || '';
    }
    computeCodeEditorFindMatches(false);
    if (pState.editorFind.index >= 0) {
      revealCodeEditorMatch(pState.editorFind.index, false);
    }
    requestAnimationFrame(() => {
      input.focus();
      input.select();
    });
  }

  function closeCodeEditorFind(focusEditor = true) {
    const bar = document.getElementById('pipeCodeEditorFindBar');
    const ta = document.getElementById('pipeCodeEditorTextarea');
    pState.editorFind.open = false;
    pState.editorFind.matches = [];
    pState.editorFind.index = -1;
    bar?.classList.add('hidden');
    if (ta) {
      syncCodeHighlight(ta);
      if (focusEditor) ta.focus();
    }
  }

  function onCodeEditorFindInput() {
    const input = document.getElementById('pipeCodeEditorFindInput');
    if (!input) return;
    pState.editorFind.query = input.value;
    computeCodeEditorFindMatches(false);
    if (pState.editorFind.index >= 0) {
      revealCodeEditorMatch(pState.editorFind.index, false);
    }
  }

  function toggleCodeEditorFindCase() {
    const btn = document.getElementById('pipeCodeEditorFindCase');
    pState.editorFind.caseSensitive = !pState.editorFind.caseSensitive;
    btn?.classList.toggle('is-active', pState.editorFind.caseSensitive);
    btn?.setAttribute('aria-pressed', pState.editorFind.caseSensitive ? 'true' : 'false');
    computeCodeEditorFindMatches(false);
    if (pState.editorFind.index >= 0) {
      revealCodeEditorMatch(pState.editorFind.index, false);
    }
  }

  function stepCodeEditorFind(delta) {
    const f = pState.editorFind;
    const countEl = document.getElementById('pipeCodeEditorFindCount');
    if (!f || !f.matches.length) return;
    f.index = (f.index + delta + f.matches.length) % f.matches.length;
    if (countEl) countEl.textContent = `${f.index + 1} / ${f.matches.length}`;
    revealCodeEditorMatch(f.index, false);
  }

  /* ---------- script syntax check & test run ---------- */

  function closeCodeEditorTestResult() {
    const box = document.getElementById('pipeCodeEditorTestResult');
    if (box) {
      box.classList.add('hidden');
      box.innerHTML = '';
    }
    if (pState.editorErrorLines?.size) {
      pState.editorErrorLines = new Set();
      renderCodeEditorGutter();
    }
  }

  function jumpCodeEditorToLine(line, col = 1) {
    const ta = document.getElementById('pipeCodeEditorTextarea');
    if (!ta) return;
    const lines = (ta.value || '').split('\n');
    const targetLine = Math.max(1, Math.min(lines.length, Number(line) || 1));
    let offset = 0;
    for (let i = 0; i < targetLine - 1; i++) offset += lines[i].length + 1;
    const colOffset = Math.max(0, Math.min(lines[targetLine - 1].length, (Number(col) || 1) - 1));
    const pos = offset + colOffset;
    ta.focus();
    ta.setSelectionRange(pos, pos);
    const cs = window.getComputedStyle(ta);
    const lh = parseFloat(cs.lineHeight) || 20.8;
    ta.scrollTop = Math.max(0, (targetLine - 1) * lh - ta.clientHeight * 0.35);
    renderCodeEditorGutter();
    updateCodeEditorStats();
  }

  function renderCodeEditorTestResultPanel(stateObj) {
    const box = document.getElementById('pipeCodeEditorTestResult');
    if (!box) return;
    box.classList.remove('hidden');

    if (stateObj.loading) {
      box.className = 'pipe-test-result is-loading';
      box.innerHTML = `
        <div class="pipe-test-head">
          <span class="pipe-test-badge is-loading">${esc(stateObj.label || '')}</span>
          <button type="button" class="icon-btn pipe-test-close" aria-label="${esc(t('common.close'))}" title="${esc(t('common.close'))}" onclick="closeCodeEditorTestResult()">✕</button>
        </div>
      `;
      return;
    }

    const ok = !!stateObj.ok;
    const errs = Array.isArray(stateObj.syntaxErrors) ? stateObj.syntaxErrors : [];
    pState.editorErrorLines = new Set(errs.map(e => Number(e.line) || 1));
    renderCodeEditorGutter();

    const errListHtml = errs.length ? `
      <div class="pipe-test-err-list">
        ${errs.map(e => `
          <button type="button" class="pipe-test-err-item" onclick="jumpCodeEditorToLine(${Number(e.line) || 1}, ${Number(e.column) || 1})">
            <span class="pipe-test-err-loc mono">Ln ${Number(e.line) || 1}, Col ${Number(e.column) || 1}</span>
            <span class="pipe-test-err-msg">${esc(e.message || '')}</span>
          </button>
        `).join('')}
      </div>
    ` : '';

    const outLines = [];
    if (stateObj.errorMessage && !errs.length) outLines.push(stateObj.errorMessage);
    if (stateObj.stdout) {
      outLines.push(stateObj.stdout);
    } else if (Array.isArray(stateObj.logs) && stateObj.logs.length) {
      const nonDupLogs = stateObj.errorMessage
        ? stateObj.logs.filter(l => !String(l).startsWith('[stderr]'))
        : stateObj.logs;
      if (nonDupLogs.length) outLines.push(nonDupLogs.join('\n'));
    }
    const outputText = outLines.join('\n').trim();

    const recordsHtml = stateObj.recordsCount > 0 ? `
      <div class="pipe-test-meta-line">${esc(t('pipe.editorTestRecords', { n: stateObj.recordsCount }))}</div>
      ${stateObj.sampleRecords?.length ? `<pre class="pipe-test-pre">${esc(JSON.stringify(stateObj.sampleRecords[0], null, 2))}</pre>` : ''}
    ` : '';

    box.className = `pipe-test-result ${ok ? 'is-ok' : 'is-err'}`;
    box.innerHTML = `
      <div class="pipe-test-head">
        <span class="pipe-test-badge ${ok ? 'is-ok' : 'is-err'}">${esc(stateObj.badge || '')}</span>
        ${stateObj.meta ? `<span class="muted small mono">${esc(stateObj.meta)}</span>` : ''}
        <button type="button" class="icon-btn pipe-test-close" aria-label="${esc(t('common.close'))}" title="${esc(t('common.close'))}" onclick="closeCodeEditorTestResult()">✕</button>
      </div>
      ${errListHtml}
      ${outputText ? `<pre class="pipe-test-pre">${esc(outputText)}</pre>` : (!errs.length && !recordsHtml && stateObj.showNoOutput ? `<div class="pipe-test-empty muted small">${esc(t('pipe.editorTestNoOutput'))}</div>` : '')}
      ${recordsHtml}
    `;
  }

  async function checkCodeEditorSyntax() {
    const m = pState.editorModal;
    const ta = document.getElementById('pipeCodeEditorTextarea');
    if (!m || !ta || (m.kind !== 'preprocess' && m.kind !== 'post-script')) return;
    const engine = (document.getElementById('pipeCodeEditorEngine')?.value || 'powershell').toLowerCase();
    renderCodeEditorTestResultPanel({ loading: true, label: t('pipe.editorChecking') });
    try {
      const res = await api('/api/pipelines/script-check', {
        method: 'POST',
        body: JSON.stringify({ engine, script: ta.value || '' })
      });
      if (res?.valid) {
        renderCodeEditorTestResultPanel({
          ok: true,
          badge: t('pipe.editorSyntaxOk'),
          meta: `${engine} · ${res.durationMs ?? 0} ms`,
          syntaxErrors: [],
          showNoOutput: false
        });
      } else {
        const errs = Array.isArray(res?.errors) ? res.errors : [];
        renderCodeEditorTestResultPanel({
          ok: false,
          badge: t('pipe.editorSyntaxErr', { n: errs.length || 1 }),
          meta: `${engine} · ${res?.durationMs ?? 0} ms`,
          syntaxErrors: errs,
          errorMessage: res?.errorMessage || ''
        });
      }
    } catch (e) {
      renderCodeEditorTestResultPanel({
        ok: false,
        badge: t('pipe.editorSyntaxErr', { n: 1 }),
        errorMessage: e?.message || String(e)
      });
    }
  }

  async function testRunCodeEditorScript() {
    const m = pState.editorModal;
    const ta = document.getElementById('pipeCodeEditorTextarea');
    if (!m || !ta || (m.kind !== 'preprocess' && m.kind !== 'post-script')) return;
    const engine = (document.getElementById('pipeCodeEditorEngine')?.value || 'powershell').toLowerCase();
    const mode = m.kind === 'post-script'
      ? ((document.getElementById('pipeCodeEditorMode')?.value || 'batch') === 'per-item' ? 'per-item' : 'batch')
      : 'batch';

    let records = [];
    let inputFolder = null;
    let inputFiles = null;
    let noteMeta = '';

    if (m.kind === 'post-script') {
      const act = getActionByPath(m.actionPath);
      const ctx = getPostScriptSampleContext(act, m.actionPath);
      if (mode === 'per-item') {
        const idx = Math.max(0, Math.min(ctx.payloads.length - 1, pState.editorInspectorIndex || 0));
        if (ctx.payloads[idx]) records = [ctx.payloads[idx]];
        noteMeta = t('pipe.editorTestUsedSample');
      } else {
        records = ctx.payloads.slice();
        noteMeta = t('pipe.editorTestUsedAll', { n: records.length });
      }
    } else {
      const inp = pState.pipeline?.input || {};
      inputFolder = inp.folderPath || '';
      const preCtx = getPreprocessSampleContext(engine);
      const filesVal = preCtx.payload?.$InputFiles || preCtx.payload?.InputFiles || [];
      if (Array.isArray(filesVal)) inputFiles = filesVal;
    }

    renderCodeEditorTestResultPanel({ loading: true, label: t('pipe.editorTesting') });
    try {
      const res = await api('/api/pipelines/script-test', {
        method: 'POST',
        body: JSON.stringify({
          kind: m.kind,
          engine,
          executionMode: mode,
          script: ta.value || '',
          records,
          inputFolder,
          inputFiles,
          timeoutSec: 30,
          pipelineKey: pState.currentKey || pipelineSaveKey(),
          env: pState.pipeline?.env || null
        })
      });
      const syntaxErrors = Array.isArray(res?.syntaxErrors) ? res.syntaxErrors : [];
      const metaParts = [`${engine}`, `${res?.durationMs ?? 0} ms`];
      if (noteMeta) metaParts.push(noteMeta);
      renderCodeEditorTestResultPanel({
        ok: !!res?.success,
        badge: syntaxErrors.length
          ? t('pipe.editorSyntaxErr', { n: syntaxErrors.length })
          : res?.success
            ? t('pipe.editorTestOk')
            : t('pipe.editorTestFail', { code: res?.exitCode ?? -1 }),
        meta: metaParts.join(' · '),
        syntaxErrors,
        errorMessage: res?.errorMessage || '',
        stdout: res?.stdout || '',
        logs: res?.logs || [],
        recordsCount: res?.recordsCount || 0,
        sampleRecords: res?.sampleRecords || [],
        showNoOutput: true
      });
    } catch (e) {
      renderCodeEditorTestResultPanel({
        ok: false,
        badge: t('pipe.editorTestFail', { code: -1 }),
        errorMessage: e?.message || String(e)
      });
    }
  }

  /* ---------- script dependencies (PowerShell modules / Python packages) ---------- */

  let codeEditorDepsTimer = null;
  let codeEditorDepsSeq = 0;

  function isScriptEditorKind(kind) {
    return kind === 'preprocess' || kind === 'post-script';
  }

  function scheduleCodeEditorDepsCheck(delay = 700) {
    clearTimeout(codeEditorDepsTimer);
    codeEditorDepsTimer = setTimeout(() => refreshCodeEditorDeps(), delay);
  }

  function clearCodeEditorDeps() {
    clearTimeout(codeEditorDepsTimer);
    codeEditorDepsSeq++;
    pState.editorDeps = null;
    const box = document.getElementById('pipeCodeEditorDeps');
    if (box) {
      box.classList.add('hidden');
      box.innerHTML = '';
    }
  }

  // Asks the server which modules / packages the script uses and whether each is installed
  // for the script's engine. The server caches the answer, so calling this while typing is cheap.
  async function refreshCodeEditorDeps(refresh = false) {
    const m = pState.editorModal;
    const ta = document.getElementById('pipeCodeEditorTextarea');
    if (!m || !ta || !isScriptEditorKind(m.kind)) {
      clearCodeEditorDeps();
      return;
    }
    const engine = (document.getElementById('pipeCodeEditorEngine')?.value || 'powershell').toLowerCase();
    const seq = ++codeEditorDepsSeq;
    let next;
    try {
      const res = await api('/api/pipelines/script-dependencies', {
        method: 'POST',
        body: JSON.stringify({ engine, script: ta.value || '', refresh })
      });
      next = { engine, dependencies: Array.isArray(res?.dependencies) ? res.dependencies : [], errorMessage: res?.errorMessage || '' };
    } catch (e) {
      next = { engine, dependencies: [], errorMessage: e?.message || String(e) };
    }
    if (seq !== codeEditorDepsSeq || pState.editorModal !== m) return;
    pState.editorDeps = next;
    renderCodeEditorDeps();
  }

  function renderCodeEditorDeps() {
    const box = document.getElementById('pipeCodeEditorDeps');
    if (!box) return;
    const d = pState.editorDeps;
    const deps = d?.dependencies || [];
    if (!deps.length && !d?.errorMessage) {
      box.classList.add('hidden');
      box.innerHTML = '';
      return;
    }
    const busy = !!pState.depsInstalling;
    const chips = deps.map(dep => {
      const name = esc(dep.name || '');
      if (dep.installed === true) {
        const title = t('pipe.depsInstalledTitle', { name: dep.name, version: dep.version || '' });
        return `<span class="pipe-dep-chip is-ok" title="${esc(title)}"><span aria-hidden="true">✓</span><span class="mono">${name}</span>${dep.version ? `<span class="pipe-dep-ver mono">${esc(dep.version)}</span>` : ''}</span>`;
      }
      if (dep.installed === false) {
        const installing = pState.depsInstalling === dep.name;
        return `<span class="pipe-dep-chip is-missing" title="${esc(dep.installCommand || '')}"><span aria-hidden="true">!</span><span class="mono">${name}</span><span>${esc(t('pipe.depsMissing'))}</span>`
          + `<button type="button" class="btn btn-primary btn-sm pipe-dep-install" ${busy ? 'disabled' : ''} data-dep-name="${name}" onclick="installCodeEditorDependency(this.dataset.depName)">${esc(installing ? t('pipe.depsInstalling') : t('pipe.depsInstall'))}</button></span>`;
      }
      return `<span class="pipe-dep-chip is-unknown" title="${esc(dep.installCommand || '')}"><span aria-hidden="true">?</span><span class="mono">${name}</span><span>${esc(t('pipe.depsUnknown'))}</span></span>`;
    }).join('');
    const err = d?.errorMessage ? `<span class="pipe-dep-err small">${esc(t('pipe.depsCheckFailed', { msg: d.errorMessage }))}</span>` : '';
    box.innerHTML = `
      <span class="pipe-deps-label muted small">${esc(t('pipe.depsLabel'))}</span>
      ${chips}
      ${err}
      <button type="button" class="pipe-find-btn pipe-deps-refresh" ${busy ? 'disabled' : ''} title="${esc(t('pipe.depsRefresh'))}" aria-label="${esc(t('pipe.depsRefresh'))}" onclick="refreshCodeEditorDeps(true)">↻</button>
    `;
    box.classList.remove('hidden');
  }

  function installCodeEditorDependency(name) {
    const d = pState.editorDeps;
    const dep = d?.dependencies?.find(x => x.name === name);
    if (!dep || pState.depsInstalling) return;
    const engine = d.engine;
    const source = dep.kind === 'python-package' ? 'PyPI' : 'PowerShell Gallery';
    const body = t('pipe.depsInstallConfirmBody', { name: dep.name, engine, source });
    openConfirmModal(t('pipe.depsInstallConfirmTitle', { name: dep.name }), body, () => runCodeEditorDependencyInstall(dep, engine), {
      html: `<p>${esc(body)}</p><pre class="pipe-test-pre mono">${esc(dep.installCommand || '')}</pre>`,
      okLabel: t('pipe.depsInstall'),
      okVariant: 'primary'
    });
  }

  async function runCodeEditorDependencyInstall(dep, engine) {
    pState.depsInstalling = dep.name;
    renderCodeEditorDeps();
    renderCodeEditorTestResultPanel({ loading: true, label: t('pipe.depsInstallingName', { name: dep.name }) });
    try {
      const res = await api('/api/pipelines/script-dependencies/install', {
        method: 'POST',
        body: JSON.stringify({ engine, name: dep.name })
      });
      const ok = !!res?.success;
      renderCodeEditorTestResultPanel({
        ok,
        badge: ok ? t('pipe.depsInstalled', { name: dep.name }) : t('pipe.depsInstallFailed', { name: dep.name }),
        meta: `${engine} · ${res?.durationMs ?? 0} ms`,
        stdout: res?.output || '',
        errorMessage: ok ? '' : (res?.errorMessage || ''),
        showNoOutput: false
      });
      showToast(ok ? t('pipe.depsInstalled', { name: dep.name }) : t('pipe.depsInstallFailed', { name: dep.name }), !ok);
    } catch (e) {
      renderCodeEditorTestResultPanel({
        ok: false,
        badge: t('pipe.depsInstallFailed', { name: dep.name }),
        errorMessage: e?.message || String(e)
      });
      showToast(t('pipe.depsInstallFailed', { name: dep.name }), true);
    } finally {
      pState.depsInstalling = null;
      await refreshCodeEditorDeps(true);
    }
  }

  /* ---------- code formatter (PowerShell / Python / JSON) ---------- */

  // PowerShell / Python formatting lives in code-format.js (window.DsCodeFormat).
  function formatPowerShellCode(src) {
    return window.DsCodeFormat.formatPowerShell(src);
  }

  function formatPythonCode(src) {
    return window.DsCodeFormat.formatPython(src);
  }

  // Pretty-prints a JSON template. {{placeholders}} outside string literals
  // (e.g. "checks": {{checksJson}}) are not valid JSON, so they are swapped for
  // sentinel strings before parsing and put back afterwards. Throws if the rest
  // is not valid JSON.
  function formatJsonTemplate(src) {
    let prefix = '__DS_TPL_';
    while (src.includes(prefix)) prefix += '_';
    const placeholders = [];
    let out = '';
    let inStr = false;
    for (let i = 0; i < src.length; i++) {
      const ch = src[i];
      if (inStr) {
        out += ch;
        if (ch === '\\') { out += src[i + 1] ?? ''; i++; }
        else if (ch === '"') inStr = false;
        continue;
      }
      if (ch === '"') { inStr = true; out += ch; continue; }
      if (ch === '{' && src[i + 1] === '{') {
        const end = src.indexOf('}}', i + 2);
        if (end >= 0) {
          // The first "}}" closes the placeholder, so in {{x}}} the last brace stays JSON.
          placeholders.push(src.slice(i, end + 2));
          out += `"${prefix}${placeholders.length - 1}__"`;
          i = end + 1;
          continue;
        }
      }
      out += ch;
    }
    let formatted = JSON.stringify(JSON.parse(out), null, 2);
    placeholders.forEach((ph, idx) => {
      formatted = formatted.split(`"${prefix}${idx}__"`).join(ph);
    });
    return formatted;
  }

  function formatCodeEditorScript() {
    const m = pState.editorModal;
    const ta = document.getElementById('pipeCodeEditorTextarea');
    if (!m || !ta) return;
    const current = ta.value || '';
    let formatted = current;

    if (m.kind === 'template') {
      const fmt = document.getElementById('pipeCodeEditorFormat')?.value || 'text';
      if (fmt === 'json') {
        try {
          formatted = formatJsonTemplate(current);
        } catch {
          if (typeof showToast === 'function') showToast(t('pipe.editorFormatInvalidJson'));
          return;
        }
      } else {
        formatted = current.replace(/\r\n/g, '\n').replace(/[ \t]+$/gm, '').replace(/\n{3,}/g, '\n\n').trim();
      }
    } else if (m.kind === 'preprocess' || m.kind === 'post-script') {
      const engine = (document.getElementById('pipeCodeEditorEngine')?.value || 'powershell').toLowerCase();
      formatted = engine === 'python' ? formatPythonCode(current) : formatPowerShellCode(current);
    } else {
      return;
    }

    if (formatted === current) {
      if (typeof showToast === 'function') showToast(t('pipe.editorFormatNoChange'));
      return;
    }
    replaceTextUndoable(ta, 0, current.length, formatted);
    onCodeEditorInput();
    if (typeof showToast === 'function') showToast(t('pipe.editorFormatted'));
  }

  function updateCodeEditorStats() {
    const ta = document.getElementById('pipeCodeEditorTextarea');
    const statsEl = document.getElementById('pipeCodeEditorStats');
    const revertBtn = document.getElementById('pipeCodeEditorRevertBtn');
    if (!ta) return;
    const val = ta.value || '';
    const lines = val ? val.split('\n').length : 0;
    const { line, col } = getEditorCaretLineCol(ta);
    if (statsEl) {
      statsEl.textContent = `Ln ${line}, Col ${col} · ${t('pipe.editorStats', { lines, chars: val.length })}`;
    }
    if (revertBtn && pState.editorModal) {
      revertBtn.disabled = val === pState.editorModal.initialValue;
    }
  }

  function insertCodeEditorToken(token) {
    const ta = document.getElementById('pipeCodeEditorTextarea');
    if (!ta) return;
    insertTextAtCursor(ta, token);
    onCodeEditorInput();
  }

  function renderCodeEditorVarsBar() {
    const box = document.getElementById('pipeCodeEditorVars');
    const m = pState.editorModal;
    if (!box || !m) return;

    if (m.kind === 'preprocess') {
      const engine = (document.getElementById('pipeCodeEditorEngine')?.value || pState.pipeline?.preprocess?.engine || 'powershell').toLowerCase();
      const isPy = engine === 'python';
      const vars = isPy
        ? [
            { token: 'InputFolder', tip: t('pipe.varDescInputFolder') },
            { token: 'InputFiles', tip: t('pipe.varDescInputFiles') },
            { token: 'InputRecords', tip: t('pipe.varDescInputRecords') },
            { token: 'output_records = []', tip: t('pipe.varDescPyOut') }
          ]
        : [
            { token: '$InputFolder', tip: t('pipe.varDescInputFolder') },
            { token: '$InputFiles', tip: t('pipe.varDescInputFiles') },
            { token: '$InputRecords', tip: t('pipe.varDescInputRecords') }
          ];
      box.innerHTML = `
        <div class="pipe-var-bar">
          <div class="pipe-var-row">
            <span class="pipe-var-label">${esc(t('pipe.varInsertLabel'))}</span>
            ${vars.map(v => `<button type="button" class="pipe-field-chip" data-var-tip="1" data-var-field="__pre__" data-var-token="${esc(v.token)}" data-var-desc="${esc(v.tip)}" data-var-engine="${esc(engine)}" onclick="insertCodeEditorToken(this.dataset.varToken)">${esc(v.token)}</button>`).join('')}
            <span class="pipe-var-slash-hint">${esc(t('pipe.slashHintShort'))}</span>
          </div>
        </div>
      `;
      return;
    }

    if (m.kind === 'post-script') {
      const act = getActionByPath(m.actionPath);
      if (!act) { box.innerHTML = ''; return; }
      const engine = (act.scriptEngine || 'powershell').toLowerCase();
      const isPy = engine === 'python';
      const mode = act.executionMode === 'per-item' ? 'per-item' : 'batch';
      const depth = pathDepth(m.actionPath);
      const rootVar = isPy
        ? (mode === 'per-item' ? 'Record' : 'Records')
        : (mode === 'per-item' ? '$Record' : '$Records');
      const upstream = inferUpstreamRecordFields();
      const decisionFields = ['_route', '_routeLabel', '_primaryProbability', '_source', '_answers'];
      const chainFields = depth > 0 ? ['_chainedRoute', '_chainedRouteLabel', '_chained'] : [];
      const chipBtn = (label, token, cls, tip, fieldKey) =>
        `<button type="button" class="pipe-field-chip ${cls || ''}" data-var-tip="1" data-var-field="${esc(fieldKey || '')}" data-var-token="${esc(token)}" data-var-desc="${esc(tip || token)}" data-var-engine="${esc(engine)}" data-var-mode="${esc(mode)}" data-var-path="${esc(m.actionPath)}" onclick="insertCodeEditorToken(this.dataset.varToken)">${esc(label)}</button>`;
      const upstreamChips = upstream.fields.slice(0, 14).map(f => {
        const tok = formatRecordFieldToken(f, engine, mode);
        return chipBtn(f, tok, 'is-upstream', t('pipe.varDescUpstreamItem'), f);
      }).join('');
      const decisionChips = decisionFields.map(f => {
        const tok = formatRecordFieldToken(f, engine, mode);
        return chipBtn(f, tok, 'is-decision', t('pipe.varDesc_' + f) || f, f);
      }).join('');
      const chainChips = chainFields.map(f => {
        const tok = formatRecordFieldToken(f, engine, mode);
        return chipBtn(f, tok, 'is-chain', t('pipe.varDesc_' + f) || f, f);
      }).join('');
      box.innerHTML = `
        <div class="pipe-var-bar">
          <div class="pipe-var-row">
            <span class="pipe-var-label">${esc(t('pipe.varRootLabel'))}</span>
            ${chipBtn(rootVar, rootVar, 'is-root', getPostActionRootVarDesc(act, mode), '__root__')}
            <span class="pipe-var-slash-hint">${esc(t('pipe.slashHintShort'))}</span>
          </div>
          ${upstreamChips ? `
            <div class="pipe-var-row">
              <span class="pipe-var-label">${esc(t(upstream.source === 'detected' ? 'pipe.varGroupUpstreamDetected' : 'pipe.varGroupUpstream'))}</span>
              ${upstreamChips}
            </div>
          ` : ''}
          <div class="pipe-var-row">
            <span class="pipe-var-label">${esc(t('pipe.varGroupDecision'))}</span>
            ${decisionChips}
          </div>
          ${chainChips ? `
            <div class="pipe-var-row">
              <span class="pipe-var-label">${esc(t('pipe.varGroupChain'))}</span>
              ${chainChips}
            </div>
          ` : ''}
        </div>
      `;
      return;
    }

    if (m.kind === 'llm-prompt' || m.kind === 'agent-task') {
      const act = getActionByPath(m.actionPath);
      box.innerHTML = act ? aiVarChipsHtml(act, m.actionPath, 'insertCodeEditorToken(this.dataset.token)') : '';
      return;
    }

    const isChain = m.kind === 'post-template';
    const names = templateFieldNames(isChain);
    box.innerHTML = names.length ? `
      <div class="pipe-var-bar">
        <div class="pipe-var-row">
          <span class="pipe-var-label">${esc(t('pipe.varInsertLabel'))}</span>
          ${names.map(f => `<button type="button" class="pipe-field-chip" data-token="{{${esc(f)}}}" onclick="insertCodeEditorToken(this.dataset.token)">{{${esc(f)}}}</button>`).join('')}
        </div>
      </div>
    ` : '';
  }

  function openCodeEditorModal(kind, actionPath = '') {
    const modal = document.getElementById('pipeCodeEditorModal');
    const ta = document.getElementById('pipeCodeEditorTextarea');
    const titleEl = document.getElementById('pipeCodeEditorTitle');
    const subEl = document.getElementById('pipeCodeEditorSubtitle');
    const toolbarEl = document.getElementById('pipeCodeEditorToolbar');
    const engineEl = document.getElementById('pipeCodeEditorEngine');
    const modeEl = document.getElementById('pipeCodeEditorMode');
    const preTplEl = document.getElementById('pipeCodeEditorPreTpl');
    hideWindowsOnlyTemplates();
    const fmtWrapEl = document.getElementById('pipeCodeEditorFormatWrap');
    const fmtEl = document.getElementById('pipeCodeEditorFormat');
    const loadBtn = document.getElementById('pipeCodeEditorLoadBtn');
    const fmtBtn = document.getElementById('pipeCodeEditorFormatBtn');
    const checkBtn = document.getElementById('pipeCodeEditorCheckBtn');
    const testBtn = document.getElementById('pipeCodeEditorTestBtn');
    const sampleEl = document.getElementById('pipeCodeEditorSample');
    if (!modal || !ta) return;

    const safeActionPath = String(actionPath ?? '');
    let initialValue = '';
    let title = '';
    let subtitle = '';
    let placeholder = '';
    const isScript = kind === 'preprocess' || kind === 'post-script';

    if (kind === 'preprocess') {
      initialValue = document.getElementById('pipePreScript')?.value ?? pState.pipeline?.preprocess?.script ?? '';
      title = t('pipe.editorTitlePre');
      const engine = document.getElementById('pipePreEngine')?.value || pState.pipeline?.preprocess?.engine || 'powershell';
      if (engineEl) engineEl.value = engine;
      subtitle = engine;
    } else if (kind === 'template') {
      initialValue = document.getElementById('pipeContextTemplate')?.value ?? pState.pipeline?.preprocess?.contextTemplate ?? '';
      title = t('pipe.editorTitleTpl');
      const fmt = document.getElementById('pipeContextKind')?.value || pState.pipeline?.preprocess?.contextKind || 'text';
      if (fmtEl) fmtEl.value = fmt;
      subtitle = fmt;
      placeholder = t('pipe.templatePh');
    } else if (kind === 'post-script') {
      const act = getActionByPath(safeActionPath);
      if (!act) return;
      initialValue = act.script || '';
      title = t('pipe.editorTitlePostScript');
      const engine = act.scriptEngine || 'powershell';
      const mode = act.executionMode || 'batch';
      if (engineEl) engineEl.value = engine;
      if (modeEl) modeEl.value = mode;
      subtitle = act.description ? `${act.description} (${engine})` : engine;
    } else if (kind === 'llm-prompt' || kind === 'agent-task') {
      const act = getActionByPath(safeActionPath);
      if (!act) return;
      const group = kind === 'llm-prompt' ? 'llm' : 'agent';
      initialValue = (kind === 'llm-prompt' ? act.llm?.prompt : act.agent?.task) || '';
      title = t(kind === 'llm-prompt' ? 'pipe.editorTitleLlmPrompt' : 'pipe.editorTitleAgentTask');
      const engineName = aiEngineName(act[group]?.engine);
      subtitle = act.description ? `${act.description} (${engineName})` : engineName;
    } else if (kind === 'post-template') {
      const act = getActionByPath(safeActionPath);
      if (!act) return;
      initialValue = act.contextTemplate || '';
      title = t('pipe.editorTitlePostTpl');
      subtitle = act.description || act.targetProfileKey || '';
      placeholder = '{{name}} / {{_prevRoute}}';
    } else {
      return;
    }

    pState.editorModal = { kind, actionPath: safeActionPath, initialValue };
    pState.editorInspectorIndex = 0;

    if (titleEl) titleEl.textContent = title;
    if (subEl) subEl.textContent = subtitle;
    engineEl?.classList.toggle('hidden', !isScript);
    modeEl?.classList.toggle('hidden', kind !== 'post-script');
    preTplEl?.classList.toggle('hidden', kind !== 'preprocess');
    fmtWrapEl?.classList.toggle('hidden', kind !== 'template');
    loadBtn?.classList.toggle('hidden', !isScript);
    fmtBtn?.classList.toggle('hidden', !(isScript || kind === 'template'));
    checkBtn?.classList.toggle('hidden', !isScript);
    testBtn?.classList.toggle('hidden', !isScript);
    const isAiText = kind === 'llm-prompt' || kind === 'agent-task';
    toolbarEl?.classList.toggle('hidden', kind === 'post-template' || isAiText);

    ta.dataset.modalEditorKind = kind;
    if (kind === 'post-template') ta.dataset.tplField = '1';
    else delete ta.dataset.tplField;
    if (isAiText) ta.dataset.aiTplPath = safeActionPath;
    else delete ta.dataset.aiTplPath;
    ta.placeholder = placeholder;
    ta.value = initialValue;

    enhanceScriptEditor(ta);
    bindCodeEditorGutterSync(ta);
    closeCodeEditorFind(false);
    closeCodeEditorTestResult();
    const wrap = ta.closest('.pipe-code-editor');
    const pre = wrap?.querySelector('.pipe-code-hl');
    if (isScript) {
      ta.classList.add('pipe-code-input');
      pre?.classList.remove('hidden');
      syncCodeHighlight(ta);
    } else {
      ta.classList.remove('pipe-code-input');
      if (pre) {
        pre.classList.add('hidden');
        pre.innerHTML = '';
      }
    }

    renderCodeEditorVarsBar();
    renderCodeEditorInspector();
    if (kind === 'template') {
      renderTemplateSampleInto(sampleEl);
    } else {
      sampleEl?.classList.add('hidden');
    }
    updateCodeEditorStats();
    renderCodeEditorGutter();
    clearCodeEditorDeps();
    if (isScript) refreshCodeEditorDeps();

    modal.classList.remove('hidden');
    window.renderChatContext?.();
    requestAnimationFrame(() => {
      ta.scrollTop = 0;
      ta.scrollLeft = 0;
      if (isScript) syncCodeHighlight(ta);
      ta.focus();
      ta.setSelectionRange(0, 0);
      renderCodeEditorGutter();
      updateCodeEditorStats();
    });
  }

  function closeCodeEditorModal() {
    hideScriptSuggest();
    hideTplSuggest();
    hideVarTooltip();
    closeCodeEditorFind(false);
    closeCodeEditorTestResult();
    clearCodeEditorDeps();
    document.getElementById('pipeCodeEditorModal')?.classList.add('hidden');
    pState.editorModal = null;
    window.renderChatContext?.();
  }

  function revertCodeEditorModal() {
    const m = pState.editorModal;
    const ta = document.getElementById('pipeCodeEditorTextarea');
    if (!m || !ta) return;
    ta.value = m.initialValue;
    onCodeEditorInput();
    ta.focus();
  }

  function onCodeEditorInput() {
    const m = pState.editorModal;
    const ta = document.getElementById('pipeCodeEditorTextarea');
    if (!m || !ta) return;
    const val = ta.value;

    if (m.kind === 'preprocess') {
      const srcTa = document.getElementById('pipePreScript');
      if (srcTa && srcTa.value !== val) srcTa.value = val;
      syncPipelineFromForm();
      syncCodeHighlight(ta);
    } else if (m.kind === 'template') {
      const srcTa = document.getElementById('pipeContextTemplate');
      if (srcTa && srcTa.value !== val) srcTa.value = val;
      syncPipelineFromForm();
      renderTemplateSampleInto(document.getElementById('pipeCodeEditorSample'));
    } else if (m.kind === 'post-script') {
      updatePostActionField(m.actionPath, 'script', val);
      document.querySelectorAll(`textarea[data-post-script-path="${CSS.escape(m.actionPath)}"]`).forEach(el => {
        if (el.value !== val) el.value = val;
        syncCodeHighlight(el);
      });
      syncCodeHighlight(ta);
    } else if (m.kind === 'llm-prompt' || m.kind === 'agent-task') {
      const group = m.kind === 'llm-prompt' ? 'llm' : 'agent';
      const field = m.kind === 'llm-prompt' ? 'prompt' : 'task';
      updatePostActionAiField(m.actionPath, group, field, val);
      document.querySelectorAll('textarea[data-ai-tpl-path]').forEach(el => {
        if (el !== ta && el.dataset.aiTplPath === m.actionPath && el.dataset.aiTplField === `${group}.${field}` && el.value !== val) el.value = val;
      });
    } else if (m.kind === 'post-template') {
      updatePostActionField(m.actionPath, 'contextTemplate', val);
      document.querySelectorAll(`input[data-post-tpl-path="${CSS.escape(m.actionPath)}"]`).forEach(el => {
        if (el.value !== val) el.value = val;
      });
    }
    if (pState.editorErrorLines?.size) pState.editorErrorLines = new Set();
    updateCodeEditorStats();
    renderCodeEditorGutter();
    if (pState.editorFind?.open) computeCodeEditorFindMatches(true);
    if (isScriptEditorKind(m.kind)) scheduleCodeEditorDepsCheck();
  }

  function onCodeEditorEngineChanged(engine) {
    const m = pState.editorModal;
    const ta = document.getElementById('pipeCodeEditorTextarea');
    const subEl = document.getElementById('pipeCodeEditorSubtitle');
    if (!m) return;
    if (m.kind === 'preprocess') {
      setVal('pipePreEngine', engine);
      syncPipelineFromForm();
      if (subEl) subEl.textContent = engine;
    } else if (m.kind === 'post-script') {
      const act = getActionByPath(m.actionPath);
      updatePostActionField(m.actionPath, 'scriptEngine', engine);
      if (subEl) subEl.textContent = act?.description ? `${act.description} (${engine})` : engine;
    }
    renderCodeEditorVarsBar();
    renderCodeEditorInspector();
    if (ta) syncCodeHighlight(ta);
    refreshCodeEditorDeps();
  }

  function onCodeEditorModeChanged(mode) {
    const m = pState.editorModal;
    if (!m || m.kind !== 'post-script') return;
    updatePostActionField(m.actionPath, 'executionMode', mode);
    renderCodeEditorVarsBar();
    renderCodeEditorInspector();
  }

  function onCodeEditorFormatChanged(fmt) {
    const m = pState.editorModal;
    const subEl = document.getElementById('pipeCodeEditorSubtitle');
    if (!m || m.kind !== 'template') return;
    setVal('pipeContextKind', fmt);
    syncPipelineFromForm();
    if (subEl) subEl.textContent = fmt;
  }

  function pickScriptFileFromEditor() {
    const m = pState.editorModal;
    if (!m) return;
    if (m.kind === 'preprocess') pickScriptFile('preprocess');
    else if (m.kind === 'post-script') pickScriptFile('post', m.actionPath);
  }

  function openCodeEditorHelp() {
    const m = pState.editorModal;
    if (!m) return;
    if (m.kind === 'preprocess') openScriptVarsHelp('preprocess');
    else if (m.kind === 'template') openScriptVarsHelp('template');
    else if (m.kind === 'post-script') openScriptVarsHelp('post-script', m.actionPath);
    else if (m.kind === 'post-template') openScriptVarsHelp('template-chain', m.actionPath);
  }

  function syncCodeEditorModalFromState() {
    if (!isCodeEditorModalOpen()) return;
    const m = pState.editorModal;
    if (isScriptEditorKind(m?.kind)) scheduleCodeEditorDepsCheck(0);
    const ta = document.getElementById('pipeCodeEditorTextarea');
    const engineEl = document.getElementById('pipeCodeEditorEngine');
    const subEl = document.getElementById('pipeCodeEditorSubtitle');
    if (!ta) return;

    if (m.kind === 'preprocess') {
      const engine = document.getElementById('pipePreEngine')?.value || pState.pipeline?.preprocess?.engine || 'powershell';
      const val = document.getElementById('pipePreScript')?.value ?? pState.pipeline?.preprocess?.script ?? '';
      if (engineEl) engineEl.value = engine;
      if (subEl) subEl.textContent = engine;
      ta.value = val;
      renderCodeEditorVarsBar();
      renderCodeEditorInspector();
      syncCodeHighlight(ta);
      updateCodeEditorStats();
    } else if (m.kind === 'post-script') {
      const act = getActionByPath(m.actionPath);
      if (!act) return;
      const engine = act.scriptEngine || 'powershell';
      if (engineEl) engineEl.value = engine;
      if (subEl) subEl.textContent = act.description ? `${act.description} (${engine})` : engine;
      ta.value = act.script || '';
      renderCodeEditorVarsBar();
      renderCodeEditorInspector();
      syncCodeHighlight(ta);
      updateCodeEditorStats();
    }
  }

  function openScriptVarsHelp(context, actionPath) {
    const titleEl = document.getElementById('pipeVarsHelpTitle');
    const bodyEl = document.getElementById('pipeVarsHelpBody');
    if (!bodyEl) return;

    let engine = (pState.pipeline?.preprocess?.engine || 'powershell').toLowerCase();
    let mode = 'batch';
    let depth = 0;

    if (context === 'post-script' && actionPath) {
      const act = getActionByPath(actionPath);
      if (act) {
        engine = (act.scriptEngine || 'powershell').toLowerCase();
        mode = act.executionMode === 'per-item' ? 'per-item' : 'batch';
      }
      depth = Math.max(0, pathDepth(actionPath) - 1);
    } else if (context === 'adhoc') {
      engine = (document.getElementById('adhocScriptEngine')?.value || 'powershell').toLowerCase();
      mode = document.getElementById('adhocScriptMode')?.value === 'per-item' ? 'per-item' : 'batch';
    } else if (context === 'template-chain') {
      depth = 1;
    }

    const isPy = engine === 'python';
    const upstream = inferUpstreamRecordFields();
    const upBadges = upstream.fields.length
      ? upstream.fields.map(f => `<code class="pipe-guide-pill is-upstream">${esc(f)}</code>`).join(' ')
      : `<span class="muted small">${esc(t('pipe.guideNoUpstreamYet'))}</span>`;

    if (titleEl) {
      const titleKey = context === 'preprocess' ? 'pipe.varsGuideTitlePre'
        : (context === 'template' || context === 'template-chain') ? 'pipe.varsGuideTitleTpl'
        : 'pipe.varsGuideTitlePost';
      titleEl.textContent = t(titleKey);
    }

    if (context === 'preprocess') {
      const psEx = `foreach ($f in $InputFiles) {\n  [PSCustomObject]@{\n    source  = [System.IO.Path]::GetFileName($f)\n    content = Get-Content -Path $f -Raw -Encoding UTF8\n  }\n}`;
      const pyEx = `import os\noutput_records = []\nfor p in InputFiles:\n    with open(p, "r", encoding="utf-8") as f:\n        output_records.append({"source": os.path.basename(p), "content": f.read()})`;
      bodyEl.innerHTML = `
        <div class="pipe-guide-sec">
          <h4>${esc(t('pipe.guidePreVarsHead'))}</h4>
          <table class="pipe-guide-table">
            <tr><td><code>${isPy ? 'InputFolder' : '$InputFolder'}</code></td><td>${esc(t('pipe.varDescInputFolder'))}</td></tr>
            <tr><td><code>${isPy ? 'InputFiles' : '$InputFiles'}</code></td><td>${esc(t('pipe.varDescInputFiles'))}</td></tr>
            <tr><td><code>${isPy ? 'InputRecords' : '$InputRecords'}</code></td><td>${esc(t('pipe.varDescInputRecords'))}</td></tr>
            ${isPy ? `<tr><td><code>output_records</code></td><td>${esc(t('pipe.varDescPyOut'))}</td></tr>` : ''}
          </table>
        </div>
        <div class="pipe-guide-sec">
          <h4>${esc(t('pipe.guidePreReturnHead'))}</h4>
          <p class="muted small">${esc(t('pipe.guidePreReturnDesc'))}</p>
        </div>
        <div class="pipe-guide-sec">
          <div class="pipe-guide-snip">
            <div class="pipe-guide-snip-head">
              <span>${esc(t('pipe.guideExampleHead'))} (${isPy ? 'Python' : 'PowerShell'})</span>
              <button type="button" class="btn btn-default btn-sm" onclick="copyGuideSnippet(this)">${esc(t('common.copy'))}</button>
            </div>
            <pre class="code-pre">${esc(isPy ? pyEx : psEx)}</pre>
          </div>
        </div>
      `;
      openModalById('pipelineVarsHelpModal');
      return;
    }

    if (context === 'template' || context === 'template-chain') {
      bodyEl.innerHTML = `
        <div class="pipe-guide-sec">
          <h4>${esc(t('pipe.guideTplHowHead'))}</h4>
          <p class="muted small">${esc(t('pipe.guideTplHowDesc'))}</p>
          <div class="pipe-guide-pills">${upBadges}</div>
        </div>
        <div class="pipe-guide-sec">
          <h4>${esc(t('pipe.guideTplBuiltinHead'))}</h4>
          <table class="pipe-guide-table">
            <tr><td><code>{{_source}}</code></td><td>${esc(t('pipe.varDesc__source'))}</td></tr>
            <tr><td><code>{{_index}}</code></td><td>${esc(t('pipe.varDesc__index'))}</td></tr>
            <tr><td><code>{{_recordId}}</code></td><td>${esc(t('pipe.varDesc__recordId'))}</td></tr>
            <tr><td><code>{{_json}}</code></td><td>${esc(t('pipe.varDescTplJson'))}</td></tr>
            ${context === 'template-chain' ? `
              <tr><td><code>{{_prevRoute}}</code></td><td>${esc(t('pipe.varDescPrevRoute'))}</td></tr>
              <tr><td><code>{{_prevRouteLabel}}</code></td><td>${esc(t('pipe.varDescPrevRouteLabel'))}</td></tr>
              <tr><td><code>{{_prevProbability}}</code></td><td>${esc(t('pipe.varDescPrevProb'))}</td></tr>
            ` : ''}
          </table>
        </div>
      `;
      openModalById('pipelineVarsHelpModal');
      return;
    }

    // post-script / adhoc
    const sampleCols = [...upstream.fields.slice(0, 3), '_routeLabel', ...(depth > 0 ? ['_chainedRouteLabel'] : []), '_primaryProbability'];
    const colsUnique = [...new Set(sampleCols.length ? sampleCols : ['_source', '_routeLabel', '_primaryProbability'])];
    const firstField = upstream.fields[0] || '_source';

    const psBatchEx = `$Records |\n  Select-Object ${colsUnique.join(', ')} |\n  Export-Csv -Path "${sampleOutPath('decision-output.csv')}" -NoTypeInformation -Encoding UTF8\nWrite-Output "Exported $($Records.Count) records"`;
    const psItemEx = `Write-Output "$($Record.${firstField}) -> $($Record.${depth > 0 ? '_chainedRouteLabel' : '_routeLabel'}) ($($Record._primaryProbability))"`;
    const pyBatchEx = `import csv\ncols = ${JSON.stringify(colsUnique)}\nwith open(r"${sampleOutPath('decision-output.csv')}", "w", newline="", encoding="utf-8-sig") as f:\n    w = csv.DictWriter(f, fieldnames=cols, extrasaction="ignore")\n    w.writeheader()\n    w.writerows(Records)\nprint(f"Exported {len(Records)} records")`;
    const pyItemEx = `print(f'{Record.get("${firstField}")} -> {Record.get("${depth > 0 ? '_chainedRouteLabel' : '_routeLabel'}")}')`;

    const exCode = isPy
      ? (mode === 'per-item' ? pyItemEx : pyBatchEx)
      : (mode === 'per-item' ? psItemEx : psBatchEx);

    bodyEl.innerHTML = `
      <div class="pipe-guide-sec">
        <h4>${esc(t('pipe.guidePostRootHead'))}</h4>
        <table class="pipe-guide-table">
          <tr><td><code>${isPy ? 'Records' : '$Records'}</code></td><td>${esc(t('pipe.varDescRecords'))}</td></tr>
          <tr><td><code>${isPy ? 'Record' : '$Record'}</code></td><td>${esc(t('pipe.varDescRecord'))}</td></tr>
        </table>
        <p class="muted small" style="margin-top:6px;">${esc(t('pipe.guideSlashTip'))}</p>
      </div>

      <div class="pipe-guide-sec">
        <h4>${esc(t('pipe.guidePostUpstreamHead'))}</h4>
        <p class="muted small">${esc(t('pipe.guidePostUpstreamDesc'))}</p>
        <div class="pipe-guide-pills">${upBadges}</div>
      </div>

      <div class="pipe-guide-sec">
        <h4>${esc(t('pipe.guidePostDecisionHead'))}</h4>
        <table class="pipe-guide-table">
          <tr><td><code>_route</code> / <code>_routeLabel</code></td><td>${esc(t('pipe.varDesc__route'))}</td></tr>
          <tr><td><code>_primaryProbability</code></td><td>${esc(t('pipe.varDesc__primaryProbability'))}</td></tr>
          <tr><td><code>_source</code> / <code>_recordId</code> / <code>_index</code></td><td>${esc(t('pipe.varDesc__source'))}</td></tr>
          <tr><td><code>_answers</code></td><td>${esc(t('pipe.varDesc__answers'))}</td></tr>
          ${depth > 0 ? `
            <tr><td><code>_chainedRoute</code> / <code>_chainedRouteLabel</code></td><td>${esc(t('pipe.varDesc__chainedRoute'))}</td></tr>
            <tr><td><code>_chained</code></td><td>${esc(t('pipe.varDesc__chained'))}</td></tr>
          ` : ''}
        </table>
      </div>

      <div class="pipe-guide-sec">
        <div class="pipe-guide-snip">
          <div class="pipe-guide-snip-head">
            <span>${esc(t('pipe.guideExampleHead'))} (${isPy ? 'Python' : 'PowerShell'} / ${esc(t(mode === 'per-item' ? 'pipe.modePerItem' : 'pipe.modeBatch'))})</span>
            <button type="button" class="btn btn-default btn-sm" onclick="copyGuideSnippet(this)">${esc(t('common.copy'))}</button>
          </div>
          <pre class="code-pre">${esc(exCode)}</pre>
        </div>
      </div>

      <div class="pipe-guide-note">
        <strong>${esc(t('pipe.guideTipsHead'))}</strong>
        <ul>
          <li>${esc(t('pipe.guideTipAbsPath'))}</li>
          <li>${esc(t('pipe.guideTipSelectCols'))}</li>
          <li>${esc(t('pipe.guideTipLocalVars'))}</li>
        </ul>
      </div>
    `;
    openModalById('pipelineVarsHelpModal');
  }

  function openModalById(id) {
    document.getElementById(id)?.classList.remove('hidden');
  }

  /** Starts a request in the side chat: a whole pipeline, or the script of STEP 2. */
  function askPipelineAi(target = '') {
    askChat(t(target === 'preprocess' ? 'pipe.aiAskPreprocess' : 'pipe.aiAskNew'));
  }

  function openPipelineScheduleModal() {
    syncPipelineFromForm();
    openModalById('pipelineScheduleModal');
    renderNewOnlyPanel();
    renderScheduleCommands();
    loadWindowsTask();
    window.renderChatContext?.();
  }

  let winTask = null;
  let winBusy = false;
  let launchdReqSeq = 0;

  function isPosixScheduleMode() {
    return winTask?.state === 'unsupported'
      || (isMacPlatform() && winTask?.state !== 'absent' && winTask?.state !== 'registered');
  }

  function taskSummary(info) {
    if (!info) return t('pipe.winLoading');
    if (info.state !== 'registered') return t('pipe.win_' + info.state);
    const next = info.nextRun ? new Date(info.nextRun).toLocaleString() : '—';
    return t('pipe.winRegistered', {
      status: t(info.enabled ? 'pipe.winActive' : 'pipe.winDisabled'),
      minutes: info.minutes ?? '—', mode: info.mode, next,
      scripts: t(info.scripts ? 'pipe.winYes' : 'pipe.winNo')
    });
  }

  function renderWindowsTask() {
    const submit = document.getElementById('winSubmit');
    const remove = document.getElementById('winRemove');
    const refresh = document.getElementById('winRefresh');
    const winActions = document.getElementById('pipeWinActions');
    const winAdvanced = document.getElementById('pipeWinAdvanced');
    const posixSched = document.getElementById('pipePosixSched');
    const heading = document.getElementById('pipeOsSchedHeading');
    const runHint = document.getElementById('pipeSchedRunHint');
    const posixMode = isPosixScheduleMode();
    const registered = winTask?.state === 'registered';
    const saved = pState.currentKey && pipelineSaveKey() === pState.currentKey;
    const ready = !posixMode && (registered || winTask?.state === 'absent');
    const sched = pState.pipeline.schedule;
    const notice = [];

    if (heading) {
      heading.dataset.i18n = posixMode ? 'pipe.cliSchedHeadingPosix' : 'pipe.cliSchedHeading';
      heading.textContent = t(heading.dataset.i18n);
    }
    if (runHint) {
      runHint.dataset.i18n = posixMode ? 'pipe.schedRunPosix' : 'pipe.schedRun';
      runHint.textContent = t(runHint.dataset.i18n);
    }
    winActions?.classList.toggle('hidden', posixMode);
    winAdvanced?.classList.toggle('hidden', posixMode);
    refresh?.classList.toggle('hidden', posixMode);
    posixSched?.classList.toggle('hidden', !posixMode);

    if (posixMode) {
      if (!saved) notice.push(t('pipe.win_saveFirst'));
      if (sched.enabled && saved) notice.push(t('pipe.winDuplicate'));
      document.getElementById('winStatus').textContent = t('pipe.win_unsupported_detail');
      document.getElementById('winNotice').textContent = notice.join(' ');
      submit.classList.add('hidden');
      remove.classList.add('hidden');
      return;
    }

    if (!saved) notice.push(t('pipe.win_saveFirst'));
    if (winTask?.state === 'invalidInterval') notice.push(t('pipe.schedInvalid'));
    if (ready && sched.enabled) notice.push(t('pipe.winDuplicate'));
    if (ready && saved) notice.push(t('pipe.winHint'));
    document.getElementById('winStatus').textContent = taskSummary(winTask);
    document.getElementById('winNotice').textContent = notice.join(' ');
    refresh.disabled = winBusy;
    submit.classList.toggle('hidden', !ready || !saved);
    submit.disabled = winBusy || document.getElementById('pipeTaskXml').disabled;
    submit.textContent = t(registered ? 'pipe.winUpdate' : 'pipe.winCreate');
    remove.classList.toggle('hidden', !registered || !saved);
    remove.disabled = winBusy;
  }

  async function loadWindowsTask(operation = 'status', revision = null) {
    if (winBusy) return;
    const key = pipelineSaveKey();
    winBusy = true;
    if (operation === 'status') winTask = null;
    renderWindowsTask();
    try {
      const result = await api('/api/windows-task', {
        method: 'POST', headers: { 'X-Decision-Studio': 'schedule' },
        body: JSON.stringify({ operation, key, revision, confirmed: operation !== 'status', schedule: pState.pipeline.schedule })
      });
      winTask = result;
      if (operation !== 'status') {
        const success = result.state === (operation === 'delete' ? 'absent' : 'registered');
        showToast(success ? t('pipe.winDone_' + operation) : taskSummary(result), !success);
      }
    } catch {
      winTask = { state: 'error' };
    } finally {
      winBusy = false;
      if (key !== pipelineSaveKey()) {
        winTask = null;
        if (!document.getElementById('pipelineScheduleModal').classList.contains('hidden')) loadWindowsTask();
      } else {
        renderWindowsTask();
        renderScheduleCommands();
        window.renderChatContext?.();
      }
    }
  }

  function confirmWindowsTask(remove) {
    if (winBusy || !winTask || pipelineSaveKey() !== pState.currentKey) return;
    const key = pipelineSaveKey();
    const operation = remove ? 'delete' : winTask.state === 'registered' ? 'update' : 'create';
    const revision = winTask.revision;
    const dirty = isPipelineDirty();
    const sched = pState.pipeline.schedule;
    const snapshot = buildRawSnapshot();
    const label = t(remove ? 'pipe.winDelete' : operation === 'create' ? 'pipe.winCreate' : 'pipe.winUpdate');
    const lines = [key, taskSummary(winTask)];
    if (remove) lines.push(t('pipe.winRemoveConfirm'));
    else {
      lines.push(t('pipe.winConfirm', { minutes: sched.intervalMinutes, mode: sched.mode,
        scripts: t(sched.allowAutoScripts ? 'pipe.winYes' : 'pipe.winNo') }));
      if (dirty) lines.push(t('pipe.winSaveConfirm'));
      if (sched.enabled) lines.push(t('pipe.winDuplicate'));
    }
    openConfirmModal(label, '', async () => {
      if (snapshot !== buildRawSnapshot() || winBusy) return showToast(t('pipe.win_changed'), true);
      if (!remove && dirty && !await saveCurrentPipeline()) return;
      if (key === pipelineSaveKey()) await loadWindowsTask(operation, revision);
    }, { okLabel: label, okVariant: remove ? 'danger' : 'primary', destructive: remove, html: lines.map(esc).join('<br>') });
  }

  function launchdQueryString(minutes, sched) {
    const mode = sched.mode === 'live' ? 'live' : 'mock';
    const scripts = sched.allowAutoScripts ? 'true' : 'false';
    return `intervalMinutes=${encodeURIComponent(String(minutes))}&mode=${encodeURIComponent(mode)}&allowAutoScripts=${scripts}`;
  }

  function setLaunchdPreviewState({ caption = '', plist = '', launchctl = '', cronLine = null, cronNote = '', ready = false }) {
    const capEl = document.getElementById('pipePosixCaption');
    const plistBtn = document.getElementById('pipeLaunchdPlist');
    const copyPlistBtn = document.getElementById('pipeCopyLaunchd');
    const copyCtlBtn = document.getElementById('pipeCopyLaunchctl');
    const ctlPre = document.getElementById('pipeLaunchctlPre');
    const plistPre = document.getElementById('pipeLaunchdSnippetPre');
    const cronWrap = document.getElementById('pipeCronWrap');
    const cronNoteEl = document.getElementById('pipeCronNote');
    const cronPre = document.getElementById('pipeCronSnippetPre');
    if (capEl) capEl.textContent = caption;
    if (plistBtn) plistBtn.disabled = !ready;
    if (copyPlistBtn) copyPlistBtn.disabled = !plist;
    if (copyCtlBtn) copyCtlBtn.disabled = !launchctl;
    if (ctlPre) ctlPre.textContent = launchctl;
    if (plistPre) plistPre.textContent = plist;
    if (cronWrap) cronWrap.classList.toggle('hidden', !cronNote && !cronLine);
    if (cronNoteEl) cronNoteEl.textContent = cronNote;
    if (cronPre) {
      cronPre.textContent = cronLine || '';
      cronPre.classList.toggle('hidden', !cronLine);
    }
  }

  async function refreshLaunchdPreview(key, minutes, sched) {
    const seq = ++launchdReqSeq;
    const url = `/api/pipelines/schedule/launchd-plist/${encodeKeyPath(key)}?${launchdQueryString(minutes, sched)}&format=json`;
    try {
      const data = await api(url);
      if (seq !== launchdReqSeq) return;
      const cronNote = data.cronLine
        ? t('pipe.cronHint')
        : t('pipe.cronUnsupported', { n: minutes });
      setLaunchdPreviewState({
        caption: t('pipe.launchdCaption', { n: minutes }),
        plist: data.plist || '',
        launchctl: data.launchctl || '',
        cronLine: data.cronLine || null,
        cronNote,
        ready: Boolean(data.plist)
      });
    } catch {
      if (seq !== launchdReqSeq) return;
      setLaunchdPreviewState({
        caption: t('pipe.launchdLoadFailed'),
        plist: '',
        launchctl: '',
        cronLine: null,
        cronNote: '',
        ready: false
      });
    }
  }

  async function downloadLaunchdPlist() {
    const key = pipelineSaveKey().replaceAll('\\', '/').split('/').filter(Boolean).join('/').replace(/\.pipeline\.json$/i, '');
    const minutes = Number(document.getElementById('pipeSchedInterval')?.value);
    const sched = pState.pipeline.schedule;
    const saved = pState.currentKey && pipelineSaveKey() === pState.currentKey;
    if (!saved || !key || !Number.isInteger(minutes) || minutes < 1 || minutes > 10080) {
      showToast(t(saved ? 'pipe.schedInvalid' : 'pipe.launchdSaveFirst'), true);
      return;
    }
    try {
      const url = `/api/pipelines/schedule/launchd-plist/${encodeKeyPath(key)}?${launchdQueryString(minutes, sched)}`;
      const res = await fetch(url);
      if (!res.ok) throw new Error(await res.text());
      const blob = await res.blob();
      const disp = res.headers.get('Content-Disposition') || '';
      const match = disp.match(/filename\*?=(?:UTF-8'')?"?([^";]+)"?/i);
      const fileName = match ? decodeURIComponent(match[1]) : 'com.decisionstudio.pipeline.plist';
      triggerDownload(blob, fileName);
    } catch {
      showToast(t('pipe.launchdLoadFailed'), true);
    }
  }

  function renderScheduleCommands() {
    const el = document.getElementById('pipeCliSnippetPre');
    if (!el) return;
    const task = document.getElementById('pipeTaskSnippetPre');
    const caption = document.getElementById('pipeTaskCaption');
    const download = document.getElementById('pipeTaskXml');
    const copyTask = document.getElementById('pipeCopyTask');
    const copyRun = document.getElementById('pipeCopyRun');
    const key = pipelineSaveKey().replaceAll('\\', '/').split('/').filter(Boolean).join('/').replace(/\.pipeline\.json$/i, '');
    const minutes = Number(document.getElementById('pipeSchedInterval')?.value);
    const meta = state.meta;
    const posixMode = isPosixScheduleMode();
    if (!key || key.includes('..') || /[<>:"|?*\x00-\x1f]/.test(key) || key.split('/').includes('.') ||
        !Number.isInteger(minutes) || minutes < 1 || minutes > 10080 || !meta?.profilesDir || !meta.pipelinesDir) {
      launchdReqSeq++;
      el.textContent = task.textContent = '# ' + t('pipe.schedInvalid');
      caption.textContent = t('pipe.schedInvalid');
      download.disabled = copyTask.disabled = copyRun.disabled = true;
      setLaunchdPreviewState({ caption: t('pipe.schedInvalid'), ready: false });
      return;
    }
    copyRun.disabled = false;
    const sched = pState.pipeline.schedule;
    const buildArgs = quote => [
      ...(key.startsWith('-') ? ['--profile'] : []), quote(key),
      '--mode', sched.mode === 'live' ? 'live' : 'mock', '--exact-key',
      '--profiles', quote(meta.profilesDir), '--pipelines', quote(meta.pipelinesDir),
      ...(sched.allowAutoScripts ? ['--allow-scripts'] : [])
    ].join(' ');

    if (posixMode) {
      const shQuote = value => "'" + String(value).replace(/'/g, "'\\''") + "'";
      const cli = meta.cliCommand || 'dotnet run --project src/Decision.Cli --';
      const common = buildArgs(shQuote);
      const output = shQuote('./out/' + key + '.xlsx');
      el.textContent = `${cli} pipeline-run ${common} --output ${output}`;
      download.disabled = copyTask.disabled = true;
      task.textContent = '';
      const saved = pState.currentKey && pipelineSaveKey() === pState.currentKey;
      if (!meta.cliExe && !meta.cliProject) {
        launchdReqSeq++;
        setLaunchdPreviewState({ caption: t('pipe.taskMissing'), ready: false });
        return;
      }
      if (!saved) {
        launchdReqSeq++;
        setLaunchdPreviewState({ caption: t('pipe.launchdSaveFirst'), ready: false });
        return;
      }
      refreshLaunchdPreview(key, minutes, sched);
      return;
    }

    launchdReqSeq++;
    const cli = meta.cliCommand || 'dotnet run --project src\\Decision.Cli --';
    const quote = value => "'" + value.replace(/['‘’‚‛]/g, "'$&") + "'";
    const common = buildArgs(quote);
    const output = quote('.\\out\\' + key.replaceAll('/', '\\') + '.xlsx');
    el.textContent = `${cli} pipeline-run ${common} --output ${output}`;
    download.disabled = copyTask.disabled = !meta.cliExe && !meta.cliProject;
    if (download.disabled) {
      caption.textContent = t('pipe.taskMissing');
      task.textContent = '';
      return;
    }
    // Exec passes a Windows command line directly, without a PowerShell interpreter.
    const nativeQuote = value => '"' + value.replace(/\\+$/, tail => tail + tail) + '"';
    const prefix = meta.cliExe ? '' : 'run --project ' + nativeQuote(meta.cliProject) + ' -- ';
    const args = prefix + 'pipeline-run ' + buildArgs(nativeQuote);
    const exe = meta.cliExe || 'dotnet.exe';
    const taskName = 'DecisionStudio-' + key.replaceAll('/', '-');
    caption.textContent = t('pipe.schedPrint', { n: minutes });
    task.textContent = [
      'Register-ScheduledTask -TaskName ' + quote(taskName),
      '-Action (New-ScheduledTaskAction -Execute ' + quote(exe) + ' -Argument ' + quote(args) +
        ' -WorkingDirectory ' + quote(meta.cliWorkingDirectory) + ')',
      `-Trigger (New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(${minutes}) -RepetitionInterval (New-TimeSpan -Minutes ${minutes}))`,
      '-Settings (New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Hours 24))',
      '-Description ' + quote('Decision Studio: ' + key)
    ].join(' ');
    return { key, minutes, meta, args, exe, taskName };
  }

  function downloadPipelineTask() {
    const options = renderScheduleCommands();
    if (!options) return;
    const { key, minutes, meta, args, exe, taskName } = options;
    const start = new Date(Date.now() + minutes * 60000);
    const localTime = new Date(start.getTime() - start.getTimezoneOffset() * 60000).toISOString().slice(0, 19);
    const xml = `<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>Decision Studio: ${esc(key)}</Description></RegistrationInfo>
  <Triggers>
    <TimeTrigger>
      <Repetition><Interval>PT${minutes}M</Interval></Repetition>
      <StartBoundary>${localTime}</StartBoundary>
      <Enabled>true</Enabled>
    </TimeTrigger>
  </Triggers>
  <Principals><Principal id="Author"><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT24H</ExecutionTimeLimit></Settings>
  <Actions Context="Author">
    <Exec>
      <Command>${esc(exe)}</Command>
      <Arguments>${esc(args)}</Arguments>
      <WorkingDirectory>${esc(meta.cliWorkingDirectory)}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>`;
    const utf16 = new Uint16Array(xml.length + 1);
    utf16[0] = 0xfeff;
    for (let i = 0; i < xml.length; i++) utf16[i + 1] = xml.charCodeAt(i);
    triggerDownload(new Blob([utf16], { type: 'application/xml' }), taskName + '.xml');
  }

  /* Header button shows whether the schedule is on, so it is visible without opening the dialog. */
  function updateScheduleButton() {
    if (document.getElementById('pipelineScheduleModal')?.classList.contains('hidden') === false) {
      renderScheduleCommands();
      renderWindowsTask();
    }
    const label = document.getElementById('pipelineScheduleLabel');
    const btn = document.getElementById('pipelineScheduleBtn');
    if (!label) return;
    const sch = pState.pipeline?.schedule || {};
    const text = sch.enabled
      ? t('pipe.schedBtnOn', { n: sch.intervalMinutes || 60, mode: sch.mode || 'mock' })
      : t('pipe.schedBtnOff');
    label.textContent = text;
    const menuLabel = document.getElementById('pipelineScheduleMenuLabel');
    if (menuLabel) menuLabel.textContent = text;
    document.getElementById('pipelineScheduleMenuBtn')?.classList.toggle('is-on', !!sch.enabled);
    btn?.classList.toggle('is-on', !!sch.enabled);
    // The header pill only shows while the schedule is on; turning it on starts
    // from the ••• menu, which always carries the same entry.
    btn?.classList.toggle('hidden', !sch.enabled || !!pState.emptyState);
  }

  function updateEnvButton() {
    const label = document.getElementById('pipelineEnvLabel');
    const btn = document.getElementById('pipelineEnvBtn');
    if (!label) return;
    const count = (pState.pipeline?.env || []).filter(v => v && String(v.name || '').trim()).length;
    label.textContent = count > 0 ? t('pipe.envBtnCount', { n: count }) : t('pipe.envBtn');
    btn?.classList.toggle('is-on', count > 0);
  }

  async function fetchPipelineSecrets(pipelineKey) {
    if (!pipelineKey) {
      pState.savedSecretNames = new Set();
    pState.unreadableSecretNames = new Set();
      return;
    }
    try {
      const res = await api(`/api/pipelines/secrets/${encodeURIComponent(pipelineKey)}`);
      if (pState.currentKey === pipelineKey) {
        pState.savedSecretNames = new Set(res?.secretNames || []);
        pState.unreadableSecretNames = new Set(res?.unreadableSecretNames || []);
        if (document.getElementById('pipelineEnvModal')?.classList.contains('hidden') === false) {
          renderPipelineEnvModal();
        }
      }
    } catch { /* ignore when new/unsaved */ }
  }

  async function openPipelineEnvModal() {
    if (pState.emptyState) return;
    syncPipelineFromForm();
    if (pState.currentKey) {
      await fetchPipelineSecrets(pState.currentKey);
    }
    renderPipelineEnvModal();
    openModalById('pipelineEnvModal');
    window.renderChatContext?.();
  }

  function ensurePipelineEnvList() {
    if (!Array.isArray(pState.pipeline.env)) pState.pipeline.env = [];
    return pState.pipeline.env;
  }

  function renderPipelineEnvModal() {
    const host = document.getElementById('pipeEnvList');
    if (!host) return;
    const list = Array.isArray(pState.pipeline?.env) ? pState.pipeline.env : [];
    if (!list.length) {
      host.innerHTML = `<div class="small muted">${esc(t('pipe.envEmpty'))}</div>`;
      return;
    }
    const head = `<div class="pipe-env-head">
      <span>${esc(t('pipe.envColName'))}</span>
      <span>${esc(t('pipe.envColValue'))}</span>
      <span style="text-align:center;">${esc(t('pipe.envColSecret'))}</span>
      <span>${esc(t('pipe.envColNote'))}</span>
      <span></span>
    </div>`;
    const rows = list.map((item, idx) => {
      const name = String(item?.name || '');
      const isSecret = !!item?.secret;
      const note = String(item?.note || '');
      const hasPending = isSecret && name && Object.prototype.hasOwnProperty.call(pState.pendingSecrets, name);
      const pendingVal = hasPending ? pState.pendingSecrets[name] : undefined;
      const isSaved = isSecret && name && pState.savedSecretNames.has(name);
      const needsReentry = isSecret && name && !isSaved && pState.unreadableSecretNames.has(name);

      let valueCell;
      if (isSecret) {
        let badgeHtml;
        if (hasPending && pendingVal === null) {
          badgeHtml = `<span class="pipe-env-badge is-pending">${esc(t('pipe.envSecretCleared'))}</span>`;
        } else if (hasPending && pendingVal) {
          badgeHtml = `<span class="pipe-env-badge is-pending">${esc(t('pipe.envSecretPending'))}</span>`;
        } else if (isSaved) {
          badgeHtml = `<span class="pipe-env-badge is-saved">${esc(t('pipe.envSecretSaved'))}</span>`;
        } else if (needsReentry) {
          badgeHtml = `<span class="pipe-env-badge is-warn">${esc(t('pipe.envSecretNeedsReentry'))}</span>`;
        } else {
          badgeHtml = `<span class="pipe-env-badge">${esc(t('pipe.envSecretUnset'))}</span>`;
        }
        const ph = isSaved ? t('pipe.envSecretSavedPh')
          : needsReentry ? t('pipe.envSecretNeedsReentryPh')
          : t('pipe.envSecretUnsetPh');
        const currentInput = hasPending && typeof pendingVal === 'string' ? pendingVal : '';
        const clearBtn = (isSaved || needsReentry || (hasPending && pendingVal))
          ? `<button type="button" class="btn btn-ghost btn-xs" onclick="clearPipelineEnvSecret(${idx})">${esc(t('pipe.envSecretClear'))}</button>`
          : '';
        valueCell = `<div class="pipe-env-val-wrap">
          <input type="password" class="input input-sm mono" value="${esc(currentInput)}" placeholder="${esc(ph)}" autocomplete="new-password" oninput="onPipelineEnvSecretInput(${idx}, this.value)" />
          ${badgeHtml}
          ${clearBtn}
        </div>`;
      } else {
        valueCell = `<input type="text" class="input input-sm mono" value="${esc(String(item?.value ?? ''))}" placeholder="${esc(t('pipe.envValuePh'))}" oninput="onPipelineEnvFieldChanged(${idx}, 'value', this.value)" />`;
      }

      return `<div class="pipe-env-row">
        <input type="text" class="input input-sm mono" value="${esc(name)}" placeholder="${esc(t('pipe.envNamePh'))}" oninput="onPipelineEnvFieldChanged(${idx}, 'name', this.value)" />
        ${valueCell}
        <label class="pipe-env-secret-cell"><input type="checkbox" ${isSecret ? 'checked' : ''} onchange="onPipelineEnvSecretToggle(${idx}, this.checked)" /></label>
        <input type="text" class="input input-sm" value="${esc(note)}" placeholder="${esc(t('pipe.envNotePh'))}" oninput="onPipelineEnvFieldChanged(${idx}, 'note', this.value)" />
        <button type="button" class="icon-btn" onclick="removePipelineEnvRow(${idx})" title="${esc(t('common.delete'))}" aria-label="${esc(t('common.delete'))}">✕</button>
      </div>`;
    }).join('');
    host.innerHTML = head + rows;
  }

  function addPipelineEnvRow() {
    const list = ensurePipelineEnvList();
    list.push({ name: '', value: '', secret: false });
    renderPipelineEnvModal();
    updateEnvButton();
    updatePipelineDirtyUi();
    const inputs = document.querySelectorAll('#pipeEnvList .pipe-env-row input[type="text"]');
    inputs[inputs.length - 3]?.focus();
  }

  function removePipelineEnvRow(idx) {
    const list = ensurePipelineEnvList();
    const removed = list[idx];
    if (removed?.secret && removed.name) {
      delete pState.pendingSecrets[removed.name];
    }
    list.splice(idx, 1);
    if (!list.length) pState.pipeline.env = null;
    renderPipelineEnvModal();
    updateEnvButton();
    updatePipelineDirtyUi();
  }

  function onPipelineEnvFieldChanged(idx, field, val) {
    const list = ensurePipelineEnvList();
    const item = list[idx];
    if (!item) return;
    if (field === 'name') {
      const oldName = String(item.name || '').trim();
      const newName = String(val || '').trim();
      if (item.secret && oldName && oldName !== newName && Object.prototype.hasOwnProperty.call(pState.pendingSecrets, oldName)) {
        pState.pendingSecrets[newName] = pState.pendingSecrets[oldName];
        delete pState.pendingSecrets[oldName];
      }
      item.name = newName;
    } else if (field === 'value') {
      item.value = val;
    } else if (field === 'note') {
      if (String(val || '').trim()) item.note = val;
      else delete item.note;
    }
    updateEnvButton();
    updatePipelineDirtyUi();
  }

  function onPipelineEnvSecretToggle(idx, checked) {
    const list = ensurePipelineEnvList();
    const item = list[idx];
    if (!item) return;
    item.secret = !!checked;
    if (checked) {
      const existingVal = String(item.value || '');
      delete item.value;
      if (existingVal && item.name) {
        pState.pendingSecrets[item.name] = existingVal;
      }
    } else {
      if (item.name) delete pState.pendingSecrets[item.name];
      item.value = '';
    }
    renderPipelineEnvModal();
    updateEnvButton();
    updatePipelineDirtyUi();
  }

  function onPipelineEnvSecretInput(idx, val) {
    const list = ensurePipelineEnvList();
    const item = list[idx];
    if (!item || !item.name) return;
    if (val === '') {
      delete pState.pendingSecrets[item.name];
    } else {
      pState.pendingSecrets[item.name] = val;
    }
    updatePipelineDirtyUi();
  }

  function clearPipelineEnvSecret(idx) {
    const list = ensurePipelineEnvList();
    const item = list[idx];
    if (!item || !item.name) return;
    pState.pendingSecrets[item.name] = null;
    renderPipelineEnvModal();
    updatePipelineDirtyUi();
  }

  async function savePipelineEnvFromModal() {
    const ok = await saveCurrentPipeline();
    if (ok) closeModal('pipelineEnvModal');
  }

  function applyRunScopeUi() {
    document.querySelectorAll('[data-run-scope]').forEach(b => {
      const on = b.dataset.runScope === pState.runScope;
      b.classList.toggle('active', on);
      b.setAttribute('aria-checked', on ? 'true' : 'false');
    });
    const runLabel = document.getElementById('pipelineRunLabel');
    if (runLabel) {
      if (pState.runScope === 'input') {
        runLabel.textContent = `▷ ${t('pipe.scopeInput')}`;
      } else if (pState.runScope === 'decision') {
        runLabel.textContent = `▷ ${t('pipe.scopeDecision')}`;
      } else {
        runLabel.textContent = t('pipe.runBtn');
      }
    }
  }

  function setPipelineRunScope(scope) {
    if (!['input', 'decision', 'post'].includes(scope)) return;
    pState.runScope = scope;
    try { localStorage.setItem('ds.pipeRunScope', scope); } catch { /* ignore */ }
    applyRunScopeUi();
  }

  function openPipelinesTab() {
    if (typeof navigateTo === 'function') navigateTo('pipeline');
  }


  // Close column picker popover when clicking outside
  document.addEventListener('click', e => {
    const wrap = document.querySelector('.pipe-col-picker-wrap');
    const pop = document.getElementById('pipeColumnsPopover');
    if (wrap && pop && !wrap.contains(e.target)) {
      pop.classList.add('hidden');
    }
  });

  // Read-only bridge for kit.js (result views); kit.js never replaces pState.
  window.kitPipeline = {
    get state() { return pState; },
    getProfileByKey,
    previewFingerprint,
    inlineFilesToSend,
    renderPipelineResultsTable,
    selectPipelineRecord,
    openPipelineRecordDetail,
    switchPipelineSubTab,
    isHanded,
    // For use.js, the other side of the same pipeline.
    isDirty: isPipelineDirty,
    isDirtyRaw: isPipelineDirtyRaw,
    isForeignRun,
    issues: collectPipelineIssues,
    pendingSteps: listPendingEntries,
    showRecords,
    toggleResultsSize,
    outputPathsHtml: renderOutputPathsHtml,
    reloadProfiles,
    loadProfiles: ensurePipelineProfilesLoaded,
    /** Records a person decided about, and the later steps as the saved run has them now. */
    takeReviewed(records, postActionResults) {
      if (!pState.runResult) return;
      const decided = new Map(records.map(r => [`${r.recordId}|${r.index}`, r]));
      pState.runResult.records = pState.runResult.records.map(r => decided.get(`${r.recordId}|${r.index}`) || r);
      if (postActionResults) pState.runResult.postActionResults = postActionResults;
      mergeNewRecordColumns(records);
      renderPipelineResultsTable();
      renderPostResults();
      renderPipelineCanvas();
    },
    /** Back to the saved definition. */
    discard() {
      const saved = pState.pipelines.find(d => d.pipelineKey === pState.currentKey);
      if (saved) loadPipelineIntoForm(saved);
    }
  };

  // Bridge for chat.js: reads current pipeline draft and applies AI proposals as unsaved edits.
  function formatPipelineSelection(sel) {
    if (!sel) return '';
    if (sel.kind === 'step') return `step:${sel.step || 'decision'}`;
    if (sel.kind === 'branch') {
      const b = getBranchByPath(sel.path);
      return `branch:${sel.path}${b?.id ? ` (${b.id})` : ''}`;
    }
    if (sel.kind === 'action') return `postAction:${sel.path || ''}`;
    if (sel.kind === 'route') return `route:${sel.parentPath || 'root'}|${sel.routeId || ''}`;
    if (sel.kind === 'complete') return `complete:${sel.parentPath || 'root'}`;
    if (sel.kind === 'post') return `postAction:${sel.path || ''}`;
    if (sel.kind === 'schedule') return 'schedule';
    return String(sel.kind || '');
  }

  // Libraries the open script editor uses and whether they are installed, for the AI chat [Screen] block.
  function scriptDependenciesForChat() {
    const m = pState.editorModal;
    const d = pState.editorDeps;
    if (!m || !isScriptEditorKind(m.kind) || !d?.dependencies?.length) return null;
    const where = m.kind === 'preprocess' ? 'preprocess' : `postActions ${m.actionPath}`;
    const list = d.dependencies.map(x => {
      const state = x.installed === true ? `installed ${x.version || ''}`.trim() : x.installed === false ? 'NOT installed' : 'unknown';
      return `${x.name} (${x.kind}, ${state})`;
    });
    return `${where} script (${d.engine}): ${list.join(', ')}`;
  }

  function editorFieldPath({ kind, actionPath }) {
    if (kind === 'preprocess') return 'preprocess.script';
    if (kind === 'template') return 'preprocess.contextTemplate';
    const branch = parseBranchPath(actionPath);
    const prefix = branch ? 'branches[' + branch.branchIdx + '].' : '';
    const indexes = (branch?.rest ?? actionPath).split('.');
    const field = { 'post-script': 'script', 'post-template': 'contextTemplate',
      'llm-prompt': 'llm.prompt', 'agent-task': 'agent.task' }[kind];
    return prefix + indexes.map(i => 'postActions[' + i + ']').join('.') + '.' + field;
  }

  function pipelineFromProposal(pipelineKey, proposedPipeline) {
    const blank = createBlankPipeline();
    const next = cloneJson(proposedPipeline || {});
    const cleanKey = String(pipelineKey || next.id || 'new-pipeline').trim().replace(/\\/g, '/').replace(/^\/+|\/+$/g, '');
    next.id = next.id || cleanKey.split('/').pop();
    next.name = next.name ?? '';
    next.description = next.description ?? '';
    next.profileKey = next.profileKey ?? blank.profileKey;
    if (Array.isArray(next.branches) && next.branches.length) {
      const unpicked = new Set((pState.pipeline.branches || []).filter(b => b.needsProfile && !b.profileKey).map(b => b.id));
      next.branches = defaultBranchesLast(next.branches).map(b => ({
        id: b.id || '',
        label: b.label || '',
        color: b.color || 'info',
        enabled: b.enabled !== false,
        condition: b.condition || { isDefault: true },
        profileKey: b.profileKey || null,
        ...(!b.profileKey && unpicked.has(b.id) ? { needsProfile: true } : {}),
        ...(b.description ? { description: b.description } : {}),
        ...(b.note ? { note: b.note } : {}),
        ...(b.contextKind ? { contextKind: b.contextKind } : {}),
        ...(b.contextTemplate ? { contextTemplate: b.contextTemplate } : {}),
        postActions: Array.isArray(b.postActions) ? b.postActions : []
      }));
    } else {
      delete next.branches;
    }
    next.input = Object.assign({}, blank.input, next.input || {});
    next.preprocess = Object.assign({}, blank.preprocess, next.preprocess || {});
    next.postActions = Array.isArray(next.postActions) ? next.postActions : [];
    next.tableConfig = Object.assign({}, blank.tableConfig, next.tableConfig || {});
    next.schedule = Object.assign({}, blank.schedule, next.schedule || {});
    if (Array.isArray(next.env) && next.env.length) {
      next.env = next.env.map(v => ({
        name: String(v?.name || '').trim(),
        ...(v?.secret ? { secret: true } : { value: v?.value ?? '' }),
        ...(String(v?.note || '').trim() ? { note: String(v.note).trim() } : {})
      }));
    } else {
      delete next.env;
    }

    return { next, cleanKey };
  }

  window.chatPipelineBridge = {
    getContext() {
      if (!pState.initialized || pState.emptyState) {
        return { pipelineKey: pState.currentKey || '', dirty: false, pipeline: null, selection: '' };
      }
      syncPipelineFromForm();
      const editor = isCodeEditorModalOpen() ? pState.editorModal : null;
      return {
        pipelineKey: pipelineSaveKey(),
        editorTitle: editor ? document.getElementById('pipeCodeEditorTitle').textContent : '',
        dirty: !pState.currentKey || isPipelineDirty(),
        pipeline: cloneJson(pState.pipeline),
        selection: editor ? 'editor: ' + editorFieldPath(editor)
          : document.getElementById('pipelineEnvModal')?.classList.contains('hidden') === false
          ? 'env'
          : document.getElementById('pipelineScheduleModal')?.classList.contains('hidden') === false
          ? 'schedule / Windows: ' + taskSummary(winTask) : formatPipelineSelection(pState.sel)
            + (inlineFilesToSend() ? ` (the next run reads ${pState.inlineFiles.length} files the user picked in the browser ${pState.pipeline.input?.sourceType === 'files' ? 'as well as input.filePaths' : 'instead of input.folderPath'})` : ''),
        scriptDependencies: scriptDependenciesForChat(),
        inputCheck: window.inputMatch.context()
      };
    },
    exists(key) {
      return !!pState.pipelines.find(d => d.pipelineKey === key);
    },
    // A stored definition in the shape the editor holds, so comparing the two shows real changes only.
    normalize(key, pipeline) {
      const { next } = pipelineFromProposal(key, pipeline);
      next.concurrency = next.concurrency ?? 4;
      return next;
    },
    getCurrentPipeline() {
      if (!pState.initialized) return null;
      syncPipelineFromForm();
      return cloneJson(pState.pipeline);
    },
    previewCanvas(host, proposed) {
      const previous = { pipeline: pState.pipeline, canvasRoot: pState.canvasRoot, sel: pState.sel,
        runResult: pState.runResult, previewResult: pState.previewResult, inlineFiles: pState.inlineFiles,
        canvasOpen: pState.canvasOpen, canvasClosed: pState.canvasClosed };
      try {
        Object.assign(pState, { pipeline: pipelineFromProposal(proposed.id, proposed).next,
          canvasRoot: '', sel: { kind: 'step', step: 'decision' }, runResult: null, previewResult: null,
          inlineFiles: [], canvasOpen: new Set(), canvasClosed: new Set() });
        renderPipelineCanvas(host);
      } finally { Object.assign(pState, previous); }
    },
    applyProposal(pipelineKey, proposedPipeline, isNew) {
      const { next, cleanKey } = pipelineFromProposal(pipelineKey, proposedPipeline);
      // Applying a proposal opens it in the editor, so it must leave the "no pipeline open" state.
      if (pState.emptyState) setPipelineEmpty(false);
      const editor = isCodeEditorModalOpen() ? pState.editorModal : null;
      const previous = editor?.actionPath ? getActionByPath(editor.actionPath) : null;
      withFormSyncSuspended(() => {
        const previousKey = pState.currentKey;
        if (previousKey !== cleanKey) keepRun();
        pState.currentKey = cleanKey;
        pState.pipeline = next;
        if (previousKey !== cleanKey) {
          // Another pipeline's results must not stay under the proposed one. An unsaved draft keeps its own.
          if (previousKey) {
            pState.inlineFiles = [];
            pState.runResult = null;
            pState.trail = null;
            pState.selectedRecordIndex = -1;
            pState.selectedRecordIds.clear();
            resetPipelineRuns();
            renderPipelineResultsTable();
            renderPostResults();
            renderRecordTrail();
          } else {
            loadOwnPipelineRuns();
          }
        }
        pState.hiddenColumns = new Set(next.tableConfig.hiddenColumns || []);
        pState.pinnedColumns = [...(next.tableConfig.pinnedColumns || [])];
        if (isNew) {
          pState.savedSnapshot = '';
        }
        renderPipelineSelect();
        renderPipelineForm();
      });
      applyPipelineSelection();
      updatePipelineDirtyUi();
      if (editor) {
        const action = editor.actionPath ? getActionByPath(editor.actionPath) : null;
        // Never leave a stale textarea pointing at a removed or reordered action.
        if (isNew || (editor.actionPath && (!action || action.id !== previous?.id || action.actionType !== previous?.actionType))) {
          closeCodeEditorModal();
        } else {
          openCodeEditorModal(editor.kind, editor.actionPath);
          pState.editorModal.initialValue = editor.initialValue;
          updateCodeEditorStats();
        }
      }
      if (!document.getElementById('pipelineScheduleModal').classList.contains('hidden')) renderScheduleCommands();
      if (!document.getElementById('pipelineEnvModal').classList.contains('hidden')) renderPipelineEnvModal();
      // A new pipeline starts its own history, as a new draft does: undoing into the previous pipeline's
      // content under the new key would mix the two.
      if (isNew) resetPipelineHistory();
      ensurePipelineProfilesLoaded();
      window.renderChatContext?.();
    }
  };

  /* ===== Portable export (pipeline + needed profiles -> self-contained folder / zip) ===== */
  const portable = {
    el: null, mode: 'full', includeTests: true, includeSample: false, createZip: true,
    outputDir: '', outputEdited: false, analysis: null, runtime: null, analyzeError: '',
    analyzing: false, seq: 0, debounce: null, pollTimer: null, pollToken: 0,
    key: '', wasDirty: false, job: null, jobId: null, exporting: false, cancelRequested: false, cancelling: false, observer: null, lastFocus: null
  };

  function portableSavedKey() {
    return pState.savedSnapshot && pState.currentKey ? pState.currentKey : '';
  }

  function updatePortableButton() {
    const btn = document.getElementById('pipelinePortableBtn');
    if (!btn) return;
    const ok = !!portableSavedKey();
    btn.disabled = !ok;
    btn.title = ok ? t('pipe.portableHint') : t('pipe.portableNeedSave');
  }

  function portableMb(bytes) {
    const mb = (Number(bytes) || 0) / 1048576;
    return mb >= 100 ? mb.toFixed(0) : mb.toFixed(1);
  }

  function portableBody(extra) {
    return JSON.stringify({
      pipelineKey: portable.key,
      includeRuntime: portable.mode === 'full',
      includeTests: portable.includeTests,
      includeSampleInput: portable.includeSample,
      ...(extra || {})
    });
  }

  function stopPortablePolling() {
    portable.pollToken++;
    clearTimeout(portable.pollTimer);
    portable.pollTimer = null;
  }

  // Stops the server-side job (and its cleanup) when the user leaves while an export runs. Safe to call repeatedly.
  function cancelPortableJob() {
    if (!portable.exporting) return Promise.resolve();
    portable.cancelRequested = true;
    if (!portable.jobId) return Promise.resolve(); // job id not known yet: startPortableExport cancels once it arrives
    portable.cancelling = true;
    return api(`/api/pipelines/portable/export/${encodeURIComponent(portable.jobId)}/cancel`, { method: 'POST', body: '{}' }).catch(() => {});
  }

  function closePortableModal() {
    cancelPortableJob();
    clearTimeout(portable.debounce);
    stopPortablePolling();
    portable.seq++;
    if (portable.el && !portable.el.classList.contains('hidden')) portable.el.classList.add('hidden');
    document.removeEventListener('keydown', onPortableKeydown, true);
    const f = portable.lastFocus;
    portable.lastFocus = null;
    if (f && document.contains(f)) f.focus();
  }

  function onPortableKeydown(e) {
    if (e.key === 'Escape' && !e.isComposing && getTopOpenModal() === portable.el && !e.target.closest?.('#chatDrawer')) {
      e.stopPropagation();
      closePortableModal();
      return;
    }
    // Tab is handled together with the shared drawer by setupModalA11y.
  }

  function ensurePortableModal() {
    if (portable.el) return portable.el;
    const el = document.createElement('div');
    el.id = 'pipelinePortableModal';
    el.dataset.chatModal = '';
    el.className = 'modal-backdrop hidden';
    el.addEventListener('mousedown', e => { if (e.target === el) closePortableModal(); });
    el.innerHTML = `
      <div class="modal-dialog modal-lg portable-dialog" role="dialog" aria-modal="true" aria-labelledby="portableTitle">
        <div class="modal-head">
          <h3 id="portableTitle"></h3>
          <button class="icon-btn" type="button" id="portableCloseX" aria-label="Close">✕</button>
        </div>
        <div class="modal-body" id="portableBody"></div>
      </div>`;
    setupModalChat(el);
    document.body.appendChild(el);
    el.querySelector('#portableCloseX').addEventListener('click', closePortableModal);
    // Backdrop clicks handled by app.js (closeModalOnBackdrop) or other code hide the modal without calling close:
    // watch the class so polling never outlives the dialog.
    portable.observer = new MutationObserver(() => {
      window.renderChatContext?.();
      if (el.classList.contains('hidden')) {
        cancelPortableJob();
        clearTimeout(portable.debounce);
        stopPortablePolling();
        portable.seq++;
        document.removeEventListener('keydown', onPortableKeydown, true);
      }
    });
    portable.observer.observe(el, { attributes: true, attributeFilter: ['class'] });
    portable.el = el;
    return el;
  }

  async function openPortableExport() {
    const key = portableSavedKey();
    if (!key) { showToast(t('pipe.portableNeedSave'), true); return; }
    if (!(await ensureSavedForPortable())) return;
    const el = ensurePortableModal();
    Object.assign(portable, {
      mode: 'full', includeTests: true, includeSample: false, createZip: true, outputDir: '', outputEdited: false,
      analysis: null, runtime: null, analyzeError: '', key, job: null, jobId: null, exporting: false,
      cancelRequested: false, cancelling: false
    });
    portable.wasDirty = isPipelineDirty();
    portable.lastFocus = document.activeElement;
    el.querySelector('.modal-dialog').setAttribute('aria-modal', String(!document.documentElement.classList.contains('chat-open')));
    el.classList.remove('hidden');
    document.addEventListener('keydown', onPortableKeydown, true);
    renderPortableModal();
    runPortableAnalyze();
    el.querySelector('.portable-dialog')?.focus?.();
    setTimeout(() => el.querySelector('input, button.btn')?.focus(), 0);
  }

  // Unsaved edits are not exported: the server reads the saved file. Tell the user once, keep going.
  async function ensureSavedForPortable() { return true; }

  async function runPortableAnalyze() {
    clearTimeout(portable.debounce);
    const mySeq = ++portable.seq;
    portable.analyzing = true;
    portable.analyzeError = '';
    renderPortablePreview();
    try {
      // Always ask with includeRuntime so the runtime size is known even while "definitions only" is selected.
      const res = await api('/api/pipelines/portable/analyze', { method: 'POST', body: portableBody({ includeRuntime: true }) });
      if (mySeq !== portable.seq) return;
      portable.analysis = res;
      portable.runtime = res?.runtime || portable.runtime;
      if (res?.runtime && res.runtime.found === false && portable.mode === 'full') portable.mode = 'definitions';
      if (!portable.outputEdited) portable.outputDir = res?.defaultOutputDirectory || portable.outputDir;
    } catch (err) {
      if (mySeq !== portable.seq) return;
      portable.analysis = null;
      portable.analyzeError = err.message || String(err);
    } finally {
      if (mySeq === portable.seq) {
        portable.analyzing = false;
        renderPortableModal(true);
      }
    }
  }

  function schedulePortableAnalyze() {
    clearTimeout(portable.debounce);
    portable.debounce = setTimeout(runPortableAnalyze, 350);
  }

  function portableWarningHtml(list) {
    if (!list?.length) return '';
    return `<ul class="portable-list portable-warn-list">${list.map(w =>
      `<li>${esc(w.message || w.code || '')}${w.actionId ? ` <span class="portable-tag">${esc(w.actionId)}</span>` : ''}</li>`).join('')}</ul>`;
  }

  function renderPortableModal(keepFocus) {
    const root = portable.el?.querySelector('#portableBody');
    if (!root) return;
    portable.el.querySelector('#portableTitle').textContent = t('pipe.portableTitle');
    portable.el.querySelector('#portableCloseX').setAttribute('aria-label', t('pipe.portableClose'));
    const focusId = keepFocus ? document.activeElement?.id : null;
    const sel = focusId === 'portableOutDir' ? [document.activeElement.selectionStart, document.activeElement.selectionEnd] : null;
    const rt = portable.runtime;
    const rtFound = !rt || rt.found !== false;
    const busy = portable.exporting || portable.job?.status === 'completed';
    const sizeTxt = rt?.sizeBytes ? t('pipe.portableSizeMb', { n: portableMb(rt.sizeBytes) }) : '';
    const dis = busy ? ' disabled' : '';
    root.innerHTML = `
      <p class="portable-intro">${esc(t('pipe.portableIntro'))}</p>
      ${typeof IS_MAC !== 'undefined' && IS_MAC ? `<div class="portable-note is-warn" role="status">${esc(t('pipe.portableMacNote'))}</div>` : ''}
      ${portable.wasDirty ? `<div class="portable-note is-warn" role="alert">${esc(t('pipe.portableDirtyWarn'))}</div>` : ''}
      <fieldset class="portable-group"${dis}>
        <legend>${esc(t('pipe.portableModeLegend'))}</legend>
        <label class="portable-radio${rtFound ? '' : ' is-disabled'}">
          <input type="radio" name="portableMode" value="full" ${portable.mode === 'full' ? 'checked' : ''} ${rtFound ? '' : 'disabled'} />
          <span><strong>${esc(t('pipe.portableModeFull'))}</strong>${sizeTxt ? ` <span class="muted">${esc(sizeTxt)}</span>` : ''}
            <small>${esc(t('pipe.portableModeFullDesc'))}</small>
            ${rtFound ? '' : `<small class="portable-inline-warn">${esc(t('pipe.portableNoRuntime'))}</small>`}</span>
        </label>
        <label class="portable-radio">
          <input type="radio" name="portableMode" value="definitions" ${portable.mode === 'definitions' ? 'checked' : ''} />
          <span><strong>${esc(t('pipe.portableModeDefs'))}</strong>
            <small>${esc(t('pipe.portableModeDefsDesc'))}</small></span>
        </label>
      </fieldset>
      <fieldset class="portable-group"${dis}>
        <legend>${esc(t('pipe.portableOptLegend'))}</legend>
        <label class="portable-check"><input type="checkbox" id="portableTests" ${portable.includeTests ? 'checked' : ''} /> <span>${esc(t('pipe.portableTests'))}</span></label>
        <label class="portable-check"><input type="checkbox" id="portableSample" ${portable.includeSample ? 'checked' : ''} /> <span>${esc(t('pipe.portableSample'))}
          <small class="portable-inline-warn">${esc(t('pipe.portableSampleNote'))}</small></span></label>
        <label class="portable-check"><input type="checkbox" id="portableZip" ${portable.createZip ? 'checked' : ''} /> <span>${esc(t('pipe.portableZip'))}</span></label>
        <label class="field portable-out"><span>${esc(t('pipe.portableOutDir'))}</span>
          <input id="portableOutDir" class="input mono" type="text" spellcheck="false" value="${esc(portable.outputDir)}" /></label>
      </fieldset>
      <section class="portable-preview" aria-live="polite">
        <h4>${esc(t('pipe.portablePreview'))}</h4>
        <div id="portablePreview"></div>
      </section>
      <div id="portableProgress"></div>
      <div class="modal-footer" id="portableFooter"></div>`;
    root.querySelectorAll('input[name="portableMode"]').forEach(r => r.addEventListener('change', () => { portable.mode = r.value; renderPortablePreview(); }));
    root.querySelector('#portableTests')?.addEventListener('change', e => { portable.includeTests = e.target.checked; schedulePortableAnalyze(); });
    root.querySelector('#portableSample')?.addEventListener('change', e => { portable.includeSample = e.target.checked; schedulePortableAnalyze(); });
    root.querySelector('#portableZip')?.addEventListener('change', e => { portable.createZip = e.target.checked; });
    root.querySelector('#portableOutDir')?.addEventListener('input', e => { portable.outputDir = e.target.value; portable.outputEdited = true; });
    renderPortablePreview();
    renderPortableProgress();
    if (focusId) {
      const f = root.querySelector('#' + focusId);
      if (f) { f.focus(); if (sel && f.setSelectionRange) f.setSelectionRange(sel[0], sel[1]); }
    }
  }

  function portableSection(titleKey, count, bodyHtml, cls) {
    return `<div class="portable-sec ${cls || ''}"><div class="portable-sec-title">${esc(t(titleKey))}${count != null ? ` <span class="portable-count">${count}</span>` : ''}</div>${bodyHtml}</div>`;
  }

  function renderPortablePreview() {
    const host = portable.el?.querySelector('#portablePreview');
    if (!host) return;
    if (portable.analyzing && !portable.analysis) { host.innerHTML = `<p class="muted">${esc(t('pipe.portableAnalyzing'))}</p>`; return; }
    if (portable.analyzeError) { host.innerHTML = `<div class="portable-note is-err" role="alert">${esc(portable.analyzeError)}</div>`; return; }
    const a = portable.analysis;
    if (!a) { host.innerHTML = ''; return; }
    const parts = [];
    const profiles = a.profiles || [];
    parts.push(portableSection('pipe.portableProfiles', profiles.length, profiles.length
      ? `<ul class="portable-list">${profiles.map(p => `<li class="mono">${esc(p.key)}${p.hasTests ? '' : ` <span class="portable-tag">${esc(t('pipe.portableNoTests'))}</span>`}</li>`).join('')}</ul>`
      : `<p class="muted">${esc(t('pipe.portableNone'))}</p>`));
    const files = a.files || [];
    if (files.length) parts.push(portableSection('pipe.portableFiles', files.length,
      `<ul class="portable-list">${files.map(f => `<li class="mono" title="${esc(f.source)}">${esc(f.destination)}</li>`).join('')}</ul>`));
    const appr = a.approvalActions || [];
    if (appr.length) parts.push(portableSection('pipe.portableApproval', appr.length,
      `<p class="portable-hint">${esc(t('pipe.portableApprovalDesc'))}</p><ul class="portable-list">${appr.map(x =>
        `<li><span class="mono">${esc(x.id)}</span> <span class="portable-tag">${esc(x.actionType || '')}</span>${x.routeId ? ` <span class="portable-tag">${esc(x.routeId)}</span>` : ''}${x.description ? ` <span class="muted">${esc(x.description)}</span>` : ''}</li>`).join('')}</ul>`));
    const ai = a.aiSteps || [];
    if (ai.length) parts.push(portableSection('pipe.portableAi', ai.length,
      `<p class="portable-hint">${esc(t('pipe.portableAiDesc'))}</p><ul class="portable-list">${ai.map(x =>
        `<li><span class="mono">${esc(x.id)}</span> <span class="portable-tag">${esc(x.actionType || '')}</span>${x.engine ? ` <span class="muted">${esc(t('pipe.portableAiDefault', { engine: x.engine }))}</span>` : ''}</li>`).join('')}</ul>`));
    const req = a.requirements || {};
    if (req.needsCopilotLogin || req.aiStepsPresent) {
      const items = [];
      if (req.needsCopilotLogin) items.push(t('pipe.portableReqCopilot'));
      if (req.aiStepsPresent) items.push(t('pipe.portableReqAi'));
      parts.push(portableSection('pipe.portableReq', null, `<ul class="portable-list">${items.map(s => `<li>${esc(s)}</li>`).join('')}</ul>`));
    }
    // Analyze always asks with includeRuntime (to learn the size), so runtime warnings only matter in "full" mode;
    // a missing runtime is already explained next to the disabled radio.
    const warns = (a.warnings || []).filter(w => w.code !== 'RUNTIME_NOT_FOUND' && (portable.mode === 'full' || !String(w.code || '').startsWith('RUNTIME_')));
    if (warns.length) parts.push(portableSection('pipe.portableWarnings', warns.length, portableWarningHtml(warns), 'is-warn'));
    host.innerHTML = parts.join('') + (portable.analyzing ? `<p class="muted">${esc(t('pipe.portableAnalyzing'))}</p>` : '');
  }

  function renderPortableProgress() {
    const host = portable.el?.querySelector('#portableProgress');
    const foot = portable.el?.querySelector('#portableFooter');
    if (!host || !foot) return;
    const j = portable.job;
    const status = j?.status;
    let html = '';
    if (portable.exporting && (!j || status === 'running')) {
      const total = Number(j?.totalBytes) || 0, done = Number(j?.bytesCopied) || 0;
      // The zip step has no byte progress: show an indeterminate bar instead of a full one.
      const pct = total > 0 && j?.phase !== 'zip' ? Math.min(100, Math.round(done / total * 100)) : null;
      const phaseKey = j?.phase ? 'pipe.portablePhase.' + j.phase : '';
      const phase = portable.cancelling ? t('pipe.portableCancelling') : !j?.phase ? t('pipe.portableStarting') : (t(phaseKey) === phaseKey ? j.phase : t(phaseKey));
      html = `<div class="portable-progress" role="progressbar" aria-valuemin="0" aria-valuemax="100" ${pct != null ? `aria-valuenow="${pct}"` : ''}>
        <div class="portable-bar${pct == null ? ' is-indeterminate' : ''}"><span style="width:${pct == null ? 40 : pct}%"></span></div>
        <div class="portable-progress-meta"><span>${esc(phase)}</span><span>${total > 0 && j?.phase !== 'zip' ? esc(t('pipe.portableCopied', { done: portableMb(done), total: portableMb(total) })) : ''}</span></div></div>`;
    } else if (status === 'cancelled') {
      html = `<div class="portable-note" role="status"><strong>${esc(t('pipe.portableCancelled'))}</strong> ${esc(t('pipe.portableCancelledHint'))}</div>`;
    } else if (status === 'failed') {
      html = `<div class="portable-note is-err" role="alert"><strong>${esc(t('pipe.portableFailed'))}</strong> ${esc(j.error || '')}</div>`;
    } else if (status === 'completed') {
      html = `<div class="portable-note is-ok" role="status"><strong>${esc(t('pipe.portableDone'))}</strong>
        <div class="mono portable-path">${esc(j.outputDirectory || '')}</div>
        ${j.zipPath ? `<div class="mono portable-path">${esc(j.zipPath)}</div>` : ''}
        <small>${esc(t('pipe.portableDoneHint'))}</small></div>
        ${j.warnings?.length ? portableSection('pipe.portableWarnings', j.warnings.length, portableWarningHtml(j.warnings), 'is-warn') : ''}`;
    }
    host.innerHTML = ctx.detail ? `<div class="pc-detail-root">${html}</div>` : html;
    const btns = [];
    if (status === 'completed') {
      btns.push(`<button type="button" class="btn btn-default" id="portableReveal">${esc(t('pipe.portableReveal'))}</button>`);
      if (j.zipPath) btns.push(`<button type="button" class="btn btn-default" id="portableDownload">${esc(t('pipe.portableDownload'))}</button>`);
      btns.push(`<button type="button" class="btn btn-primary" id="portableCloseBtn">${esc(t('pipe.portableClose'))}</button>`);
    } else {
      // While exporting, Cancel stops the job (and removes what it wrote) but keeps the dialog so the result is visible.
      btns.push(`<button type="button" class="btn btn-default" id="${portable.exporting ? 'portableCancelExport' : 'portableCloseBtn'}" ${portable.exporting && portable.cancelling ? 'disabled' : ''}>${esc(t('pipe.portableCancel'))}</button>`);
      const cantExport = portable.exporting || portable.analyzing || !!portable.analyzeError || !portable.analysis;
      btns.push(`<button type="button" class="btn btn-primary" id="portableExport" ${cantExport ? 'disabled' : ''}>${esc(t(status === 'failed' || status === 'cancelled' ? 'pipe.portableRetry' : 'pipe.portableExportBtn'))}</button>`);
    }
    foot.innerHTML = btns.join('');
    foot.querySelector('#portableCloseBtn')?.addEventListener('click', closePortableModal);
    foot.querySelector('#portableCancelExport')?.addEventListener('click', async () => {
      await cancelPortableJob();
      renderPortableProgress();
    });
    foot.querySelector('#portableExport')?.addEventListener('click', startPortableExport);
    foot.querySelector('#portableReveal')?.addEventListener('click', revealPortableOutput);
    foot.querySelector('#portableDownload')?.addEventListener('click', downloadPortableZip);
  }

  async function startPortableExport() {
    if (portable.exporting) return;
    portable.exporting = true;
    portable.cancelRequested = false;
    portable.cancelling = false;
    portable.job = null;
    renderPortableModal();
    try {
      const out = (portable.outputDir || '').trim();
      const res = await api('/api/pipelines/portable/export', {
        method: 'POST',
        body: portableBody({ ...(out ? { outputDirectory: out } : {}), createZip: portable.createZip })
      });
      portable.jobId = res.jobId;
      pollPortableJob();
      if (portable.cancelRequested) cancelPortableJob(); // the user cancelled before the job id came back
    } catch (err) {
      portable.exporting = false;
      portable.job = { status: 'failed', error: err.message || String(err) };
      renderPortableModal();
    }
  }

  function pollPortableJob() {
    stopPortablePolling();
    const token = portable.pollToken;
    const id = portable.jobId;
    const tick = async () => {
      if (token !== portable.pollToken) return;
      try {
        const j = await api(`/api/pipelines/portable/export/${encodeURIComponent(id)}`);
        if (token !== portable.pollToken) return;
        portable.job = j;
        if (j.status === 'running') {
          renderPortableProgress();
          portable.pollTimer = setTimeout(tick, 500);
          return;
        }
        portable.exporting = false;
        portable.cancelling = false;
        renderPortableModal();
      } catch (err) {
        if (token !== portable.pollToken) return;
        portable.exporting = false;
        portable.job = { status: 'failed', error: err.message || String(err) };
        renderPortableModal();
      }
    };
    portable.pollTimer = setTimeout(tick, 300);
  }

  async function revealPortableOutput() {
    try {
      await api(`/api/pipelines/portable/export/${encodeURIComponent(portable.jobId)}/reveal`, { method: 'POST', body: '{}' });
    } catch (err) { showToast(err.message || String(err), true); }
  }

  async function downloadPortableZip() {
    const url = `/api/pipelines/portable/export/${encodeURIComponent(portable.jobId)}/download`;
    try {
      const res = await fetch(url);
      if (!res.ok) throw new Error('HTTP ' + res.status);
      const blob = await res.blob();
      const disp = res.headers.get('Content-Disposition') || '';
      const match = /filename\*?=(?:UTF-8'')?["']?([^"';]+)/i.exec(disp);
      const fileName = match ? decodeURIComponent(match[1]) : 'portable.zip';
      const blobUrl = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = blobUrl;
      a.download = fileName;
      document.body.appendChild(a);
      a.click();
      a.remove();
      setTimeout(() => URL.revokeObjectURL(blobUrl), 60000);
    } catch (err) {
      showToast(err.message || String(err), true);
    }
  }

  // Expose hooks globally for inline HTML handlers & app.js
  Object.assign(window, {
    undoPipelineEdit,
    redoPipelineEdit,
    zoomPipelineCanvas,
    resetPipelineZoom,
    fitPipelineCanvas,
    togglePipelineFullscreen,
    selectPipelineNode,
    togglePipelineCanvasBranch,
    togglePipelineBranchSection,
    setPipelineDecisionMode,
    addPipelineBranch,
    removePipelineBranch,
    movePipelineBranch,
    updatePipelineBranchField,
    setPipelineBranchTargetMode,
    setPipelineBranchCondMode,
    updatePipelineBranchCondLeaf,
    addPipelineBranchCondItem,
    removePipelineBranchCondItem,
    setPipelineResultBranchFilter,
    enterPipelineCanvas,
    onPipelineMinimapClick,
    onPipelineCanvasDragStart,
    onPipelineCanvasDragEnd,
    onPipelineCanvasDragOver,
    onPipelineCanvasDrop,
    togglePrecheckPopover,
    focusPipelineIssue,
    openPipelineDetails, showPreTab, showLlmField, togglePipelineFocus,
    setPipelineView,
    setPipelineFlowDir,
    togglePipelineCanvasDetail,
    togglePipelineDrawer, toggleResultsSize,
    chooseTplSuggest,
    showPipelineTrailOnCanvas,
    showPipelineTrailNode,
    clearPipelineTrail,
    confirmLeavePipeline,
    initPipelineWorkspace,
    openPipelinesTab,
    openPipelineView,
    ensurePipelineList,
    reloadPipelineList,
    refreshSavedPipeline,
    renderPipelineTree,
    newPipelineFromSidebar,
    newPipelineForProfile,
    togglePipelineFolder,
    togglePipelineProfiles,
    pipelineUsageKnown: () => pState.listLoaded,
    collectPipelineFolderPaths,
    submitPipelineFolderChange,
    deletePipelineFolder,
    submitPipelineTransfer,
    confirmDeletePipelineKey,
    setPipelineRunScope,
    openPipelineEnvModal,
    selectConnector,
    addPipelineEnvRow,
    removePipelineEnvRow,
    onPipelineEnvFieldChanged,
    onPipelineEnvSecretToggle,
    onPipelineEnvSecretInput,
    clearPipelineEnvSecret,
    savePipelineEnvFromModal,
    openPipelineScheduleModal,
    loadWindowsTask: () => loadWindowsTask(),
    confirmWindowsTask,
    downloadPipelineTask,
    downloadLaunchdPlist,
    openPendingApprovals,
    openPipelineProfile,
    pipelinesUsingProfile,
    pipelinesUsingConnector,
    connectorTargets,
    addConnectorToPipeline,
    currentPipelineKey: () => pState.currentKey,
    onPipelineSelectChanged,
    createNewPipelineDraft,
    saveCurrentPipeline,
    duplicateCurrentPipeline,
    deleteCurrentPipeline,
    loadSavedPipelineRun,
    togglePipelineFlowCard,
    renderPipelineFlowDiagram,
    updatePostActionNote,
    scrollToPipelineStep,
    setPipelineSourceType,
    browsePipelineFolder,
    pickPipelineBrowserFolder,
    pickPipelineBrowserFiles,
    onPipelineBrowserFilesPicked,
    clearPipelineBrowserFiles,
    onPreprocessEnabledChanged,
    onPreprocessLlmEnabledChanged,
    onNewOnlyChanged,
    forgetNewOnlyMemory,
    enableNewOnlyFromSchedule,
    applyPreprocessScriptTemplate,
    insertTemplateField,
    insertPreprocessVar,
    insertPostScriptVar,
    chooseScriptSuggest,
    openScriptVarsHelp,
    openCodeEditorModal,
    closeCodeEditorModal,
    revertCodeEditorModal,
    onCodeEditorInput,
    onCodeEditorEngineChanged,
    onCodeEditorModeChanged,
    onCodeEditorFormatChanged,
    pickScriptFileFromEditor,
    openCodeEditorHelp,
    insertCodeEditorToken,
    toggleCodeEditorInspector,
    setCodeEditorInspectorView,
    stepCodeEditorInspectorRecord,
    copyCodeEditorInspectorJson,
    copyVarTooltipSample,
    openCodeEditorFind,
    closeCodeEditorFind,
    onCodeEditorFindInput,
    toggleCodeEditorFindCase,
    stepCodeEditorFind,
    formatCodeEditorScript,
    checkCodeEditorSyntax,
    testRunCodeEditorScript,
    refreshCodeEditorDeps,
    installCodeEditorDependency,
    closeCodeEditorTestResult,
    jumpCodeEditorToLine,
    copyGuideSnippet,
    pickScriptFile,
    onScriptFileLoaded,
    runPipelinePreprocessOnly,
    runFullPipeline,
    cancelPipelineRun,
    syncPipelineFromForm,
    switchPipelineSubTab,
    inspectPreviewRecord,
    renderPipelineResultsTable,
    filterByRouteBadge,
    toggleColumnPickerPopover,
    toggleColumnVisibility,
    toggleColumnPin,
    toggleColumnSort,
    openColumnFilter,
    setRecordDetailJsonView,
    copyRecordDetailInput,
    keepRecordDetailOpen,
    toggleSelectPipelineRecord,
    toggleSelectAllFiltered,
    selectPipelineRecord,
    openPipelineRecordDetail,
    openPipelineRecordFromTable,
    stepPipelineRecordDetail,
    addPipelineRecordAsTest,
    rerunSelectedPipelineRecords,
    openChainProfileModal,
    submitChainProfileModal,
    openAdhocScriptModal,
    submitAdhocScriptModal,
    useSelectedAsNextInput,
    addPipelinePostAction,
    addPipelinePostActionForRoute,
    removePipelinePostAction,
    togglePostActionCard,
    updatePostActionField,
    updatePostActionAiField,
    updatePostActionAgentTools,
    insertAiTemplateToken,
    toggleAiOutputSchema,
    updateAiSchemaField,
    addAiSchemaField,
    removeAiSchemaField,
    updateAiOutputSchemaJson,
    setAgentTool,
    setAgentWritePattern,
    onAgentWorkFolderInput,
    pickAgentWorkFolder,
    updatePostActionTimeout,
    togglePipelineStep,
    toggleAllPipelineSteps,
    focusPipelineStep,
    onPipelineProfileSelectChanged,
    runConfiguredPostActionNow,
    executeConfirmedScriptAction,
    approvePendingPostAction,
    openPostActionResult,
    openPostOutputPath,
    copyPostOutputPath,
    jumpToPipelineResults,
    openBulkApproveModal,
    toggleBulkApproveAll,
    updateBulkApproveSummary,
    executeBulkApprove,
    exportPipelineCsv,
    exportPipelineXlsx,
    clearHandedRecords,
    exportPipelineJson,
    askPipelineAi,
    focusMemoOnOpen,
    openAddActionMenu,
    openPortableExport,
    closePortableModal,
    onPipelineProfileContextChanged: () => {
      pState.profileCache.clear();
      if (pState.initialized) {
        refreshProfileSelects();
        ensurePipelineProfilesLoaded();
      }
      renderPipelineTree();
    },
    renderPipelineUi: () => {
      renderPipelineTree();
      if (!pState.initialized) return;
      renderPipelineSelect();
      renderStep3DecisionUi();
      renderPipelineRunsSelects();
      renderPreprocessVarChips();
      renderConnectorInputPanel();
      renderPostActionsEditor();
      enhanceAllScriptEditors();
      renderPreviewTable();
      renderPipelineResultsTable();
      renderPostResults();
      renderInspectorHead();
      renderPipelineFlowDiagram();
      renderRecordTrail();
      updateStepSummaries();
      updateScheduleButton();
      updateEnvButton();
      updatePortableButton();
      applyRunScopeUi();
    }
  });

})();
