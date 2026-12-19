/* Decision Studio — Pipeline Workspace */
(function () {
  // Records judged at the same time. Mirrors PipelineConcurrency on the server.
  const PIPE_CONCURRENCY_DEFAULT = 4;
  const PIPE_CONCURRENCY_MAX = 64;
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

  const pState = {
    // > 0 while pState.pipeline has been replaced but the form still shows the previous pipeline.
    formSyncSuspended: 0,
    pipelines: [],
    currentKey: '',
    pipeline: createBlankPipeline(),
    runs: [],
    currentRunId: '',
    previewResult: null,
    runResult: null,
    inlineFiles: [],
    selectedRecordIds: new Set(),
    hiddenColumns: new Set(),
    activeSubTab: 'setup',
    selectedRecordIndex: -1,
    flowVisible: true,
    pendingScriptConfirm: null,
    scriptFileTarget: null,
    abortController: null,
    initialized: false,
    listLoaded: false,
    profileCache: new Map(),
    openSteps: new Set(['input', 'decision', 'post']),
    expandedPostActions: new Set(),
    folders: [],
    expandedFolders: loadExpandedPipelineFolders(),
    newDraftFolder: '',
    runScope: localStorage.getItem('ds.pipeRunScope') || 'post',
    view: localStorage.getItem('ds.pipeView') === 'outline' ? 'outline' : 'canvas',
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
    zoom: 1,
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

  function createBlankPipeline() {
    const profileKey = state?.selectedKey || '';
    return {
      id: 'new-pipeline',
      name: 'New Pipeline',
      description: '',
      profileKey,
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
      tableConfig: { hiddenColumns: [], columnOrder: [] },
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
    applyRunScopeUi();
    installTemplateAssist();
    installCanvasViewport();
    await Promise.all([loadPipelinesList(), loadPipelineRunsList()]);
    const preferred = preferredKey && pState.pipelines.find(d => d.pipelineKey === preferredKey);
    if (preferred) {
      loadPipelineIntoForm(preferred);
    } else if (pState.pipelines.length > 0 && !pState.currentKey) {
      loadPipelineIntoForm(pState.pipelines[0]);
    } else {
      if (!pState.pipeline.profileKey && state?.selectedKey) {
        pState.pipeline.profileKey = state.selectedKey;
      }
      renderPipelineForm();
      await ensurePipelineProfilesLoaded();
    }
    setPipelineView(pState.view);
  }

  async function loadPipelinesList() {
    const [pipelines, folders] = await Promise.all([
      api('/api/pipelines').catch(() => []),
      api('/api/pipeline-folders').catch(() => [])
    ]);
    pState.pipelines = pipelines || [];
    pState.folders = folders || [];
    pState.listLoaded = true;
    renderPipelineSelect();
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
    if (state?.view !== 'pipeline' && typeof navigateTo === 'function') await navigateTo('pipeline');
    if (!(await confirmLeavePipeline())) return;
    pState.newDraftFolder = typeof folder === 'string' ? folder : '';
    createNewPipelineDraft();
  }

  function openPipelineProfile() {
    const key = document.getElementById('pipeProfileSelect')?.value || pState.pipeline.profileKey;
    if (key && typeof navigateTo === 'function') navigateTo('profile', key);
  }

  function walkAllPostActions(actions, fn, parent = null) {
    for (const act of actions || []) {
      fn(act, parent);
      if (act?.postActions?.length) {
        walkAllPostActions(act.postActions, fn, act);
      }
    }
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

  function getActionListAndIndex(path) {
    const parts = String(path ?? '').split('.').filter(Boolean).map(Number);
    if (!parts.length || parts.some(Number.isNaN)) return { list: null, idx: -1, parent: null };
    let list = pState.pipeline.postActions || [];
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

  function pipelinesUsingProfile(profileKey) {
    return pState.pipelines.filter(doc => {
      const p = doc.pipeline || {};
      if (p.profileKey === profileKey) return true;
      let used = false;
      walkAllPostActions(p.postActions || [], a => {
        if (a.targetProfileKey === profileKey) used = true;
      });
      return used;
    });
  }

  const PIPELINE_TREE_ICON = '<svg viewBox="0 0 20 20" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="2.5" y="4" width="4.5" height="4" rx="1"></rect><rect x="8" y="8" width="4.5" height="4" rx="1"></rect><rect x="13" y="12" width="4.5" height="4" rx="1"></rect><path d="M7 6h2.5v2M12.5 10H15v2"></path></svg>';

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
    return node.kind === 'folder' && node.children.some(c => pipelineNodeMatches(c, filter));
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
        html += `<div class="tree-item" style="padding-left:${indent}px;" role="treeitem" aria-expanded="${expanded}" onclick="togglePipelineFolder('${jsAttr(safePath)}')">
            <span class="tree-caret ${expanded ? 'is-open' : ''}" aria-hidden="true">${icons.chevron || ''}</span>
            <span class="tree-icon" aria-hidden="true">${expanded ? (icons.folderOpen || '') : (icons.folder || '')}</span>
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
        html += `<div class="tree-item ${selected ? 'selected' : ''}" role="treeitem" style="padding-left:${indent + 12}px;" onclick="navigateTo('pipeline', '${jsAttr(safePath)}')">
            <span class="tree-icon" aria-hidden="true">${PIPELINE_TREE_ICON}</span>
            <span class="tree-label" title="${esc(node.name)}&#10;${safePath}">${esc(node.name)}</span>
            ${sched ? `<span class="tree-meta" title="${esc(t('pipe.schedOnTitle'))}">⏱</span>` : ''}
            <span class="tree-row-actions" onclick="event.stopPropagation()">
              <button class="tree-mini-btn" title="${esc(t('common.duplicate'))}" aria-label="${esc(t('common.duplicate'))}" onclick="openTransferProfileModal('duplicate', '${jsAttr(safePath)}', 'pipeline')">${icons.copy || ''}</button>
              <button class="tree-mini-btn" title="${esc(t('tree.move'))}" aria-label="${esc(t('tree.move'))}" onclick="openTransferProfileModal('move', '${jsAttr(safePath)}', 'pipeline')">${icons.move || ''}</button>
              <button class="tree-mini-btn" title="${esc(t('common.delete'))}" aria-label="${esc(t('common.delete'))}" onclick="confirmDeletePipelineKey('${jsAttr(safePath)}')">${icons.trash || ''}</button>
            </span>
          </div>`;
      }
    }
    return html;
  }

  function renderPipelineTree() {
    const el = document.getElementById('pipelineTree');
    if (!el) return;
    const filter = (document.getElementById('treeFilterInput')?.value || '').trim().toLowerCase();
    const onView = state?.view === 'pipeline';
    let html = '';
    if (pState.initialized && !pState.currentKey) {
      html += `<div class="tree-item ${onView ? 'selected' : ''}" role="treeitem" style="padding-left:8px;">
          <span class="tree-icon" aria-hidden="true">${PIPELINE_TREE_ICON}</span>
          <span class="tree-label">${esc(pState.pipeline.name || t('pipe.draftOption'))}</span>
          <span class="tree-meta">${esc(t('pipe.draftBadge'))}</span>
        </div>`;
    }
    html += renderPipelineTreeNodes(buildPipelineTreeNodes(), 0, filter, onView);
    el.innerHTML = html || `<div class="muted small" style="padding:14px;">${esc(t(filter ? 'tree.noMatch' : 'pipe.noneYet'))}</div>`;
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
    if (pState.currentKey && pState.currentKey.startsWith(sourcePath + '/')) {
      pState.currentKey = res.path + pState.currentKey.slice(sourcePath.length);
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
      createNewPipelineDraft();
    } else {
      renderPipelineSelect();
    }
  }

  async function submitPipelineTransfer(mode, sourceKey, targetKey) {
    const endpoint = mode === 'duplicate' ? '/api/pipelines/duplicate' : '/api/pipelines/move';
    if (mode === 'move' && sourceKey === pState.currentKey && isPipelineDirty() && !(await confirmLeavePipeline())) return null;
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
    return res.document.pipelineKey;
  }

  function confirmDeletePipelineKey(key) {
    openConfirmModal(t('common.delete'), t('pipe.deleteConfirm', { key }), async () => {
      const res = await api(`/api/pipelines/${encodeURIComponent(key)}`, { method: 'DELETE' });
      pState.pipelines = res.pipelines || [];
      if (key === pState.currentKey) createNewPipelineDraft();
      else renderPipelineSelect();
      showToast(t('pipe.toastDeleted', { key }));
    });
  }

  async function loadPipelineRunsList() {
    try {
      pState.runs = await api('/api/pipeline-runs?limit=50');
    } catch {
      pState.runs = [];
    }
    renderPipelineRunsSelects();
  }

  function renderPipelineSelect() {
    renderPipelineTree();
    const title = document.getElementById('pipelineTitle');
    if (title) title.textContent = pState.pipeline?.name || t('pipe.draftOption');
    const desc = document.getElementById('pipelineHeadDesc');
    if (desc) desc.textContent = pState.pipeline?.description || '';
    if (state?.view === 'pipeline') document.title = `${pState.pipeline?.name || t('pipe.draftOption')} — Decision Studio`;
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
        pState.runs.map(r => {
          const ts = formatShortTime(r.timestamp);
          return `<option value="${esc(r.runId)}">${esc(ts)} · ${esc(r.pipelineName || r.pipelineKey || r.runId)} (${r.processedCount})</option>`;
        }).join('');
      histSel.value = pState.currentRunId || '';
    }

    const prevSel = document.getElementById('pipePrevRunId');
    if (prevSel) {
      if (!pState.runs.length) {
        prevSel.innerHTML = `<option value="">${esc(t('pipe.noPrevRuns'))}</option>`;
      } else {
        prevSel.innerHTML = pState.runs.map(r => {
          const ts = formatShortTime(r.timestamp);
          return `<option value="${esc(r.runId)}">${esc(ts)} · ${esc(r.pipelineName || r.runId)} (${r.processedCount})</option>`;
        }).join('');
        if (pState.pipeline.input?.previousRunId) {
          prevSel.value = pState.pipeline.input.previousRunId;
        } else if (pState.runs[0]) {
          pState.pipeline.input.previousRunId = pState.runs[0].runId;
          prevSel.value = pState.runs[0].runId;
        }
      }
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
    return list;
  }

  function refreshProfileSelects() {
    const profiles = getAllProfileItems();
    const pipeSel = document.getElementById('pipeProfileSelect');
    if (pipeSel) {
      const cur = pState.pipeline.profileKey || state?.selectedKey || profiles[0]?.key || '';
      pipeSel.innerHTML = profiles.map(p => `<option value="${esc(p.key)}">${esc(p.name)} (${esc(p.key)})</option>`).join('');
      if (cur) pipeSel.value = cur;
      if (!pState.pipeline.profileKey && pipeSel.value) pState.pipeline.profileKey = pipeSel.value;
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
    walkAllPostActions(p?.postActions || [], act => {
      if (act?.actionType === 'profile' && act.targetProfileKey) {
        keys.add(act.targetProfileKey);
      }
    });
    if (!keys.size) return;
    const loadedForKey = p?.profileKey;
    await Promise.all(Array.from(keys).map(k => ensureProfileLoaded(k)));
    if (pState.pipeline.profileKey !== loadedForKey) return;
    updateProfileSummaryLabel();
    renderPostActionsEditor();
    renderPipelineFlowDiagram();
    updateStepSummaries();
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
    const key = pState.pipeline.profileKey || state?.selectedKey || '';
    if (!key) {
      el.textContent = '-';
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

  function createNewPipelineDraft() {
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
    document.getElementById('pipelineMetaMenu')?.setAttribute('open', '');
    window.renderChatContext?.();
  }

  function fillNewPipelineDraftState() {
    pState.currentKey = '';
    pState.pipeline = createBlankPipeline();
    pState.previewResult = null;
    pState.runResult = null;
    pState.selectedRecordIds.clear();
    pState.hiddenColumns = new Set();
    pState.openSteps = new Set(['input', 'decision', 'post']);
    pState.expandedPostActions.clear();
    pState.canvasRoot = '';
    pState.canvasOpen.clear();
    pState.canvasClosed.clear();
    pState.trail = null;
    pState.selectedRecordIndex = -1;
    pState.centerPending = true;
    pState.sel = { kind: 'step', step: 'input' };
    applyOpenStepsToDom();
    switchPipelineSubTab('setup');
    renderPipelineSelect();
    renderPipelineForm();
  }

  function loadPipelineIntoForm(doc) {
    withFormSyncSuspended(() => fillPipelineState(doc));
    renderPreviewTable();
    renderPipelineResultsTable();
    renderPostResults();
    renderPipelineLogs();
    applyPipelineSelection();
    markPipelineClean();
    resetPipelineHistory();
    ensurePipelineProfilesLoaded();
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
    pState.currentKey = doc.pipelineKey;
    if (pState.expandedFolders && doc.folderPath) expandPipelineFolderPath(doc.folderPath);
    pState.pipeline = cloneJson(doc.pipeline);
    pState.pipeline.input = pState.pipeline.input || createBlankPipeline().input;
    pState.pipeline.preprocess = pState.pipeline.preprocess || createBlankPipeline().preprocess;
    pState.pipeline.postActions = pState.pipeline.postActions || [];
    pState.pipeline.tableConfig = pState.pipeline.tableConfig || { hiddenColumns: [], columnOrder: [] };
    pState.pipeline.schedule = pState.pipeline.schedule || { enabled: false, intervalMinutes: 60, mode: 'mock', allowAutoScripts: false };
    pState.hiddenColumns = new Set(pState.pipeline.tableConfig.hiddenColumns || []);
    pState.previewResult = null;
    pState.runResult = null;
    pState.selectedRecordIds.clear();
    pState.openSteps = new Set(['input', 'decision', 'post']);
    pState.expandedPostActions.clear();
    pState.canvasRoot = '';
    pState.canvasOpen.clear();
    pState.canvasClosed.clear();
    pState.trail = null;
    pState.selectedRecordIndex = -1;
    pState.centerPending = true;
    pState.sel = { kind: 'step', step: 'decision' };
    applyOpenStepsToDom();
    switchPipelineSubTab('setup');
    document.getElementById('pipelineMetaMenu')?.removeAttribute('open');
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
  function updatePipelineDirtyUi() {
    const dirty = pState.savedSnapshot != null && buildRawSnapshot() !== pState.savedSnapshot;
    document.getElementById('pipelineDirtyBadge')?.classList.toggle('hidden', !dirty);
    const saveBtn = document.getElementById('pipelineSaveBtn');
    if (saveBtn) {
      saveBtn.classList.toggle('is-dirty', dirty);
    }
    recordPipelineHistory();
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
      withFormSyncSuspended(() => {
        renderPipelineForm();
        setVal('pipelineKeyInput', data.key);
      });
      const titleEl = document.getElementById('pipelineTitle');
      if (titleEl) titleEl.textContent = pState.pipeline.name || t('pipe.draftOption');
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
  document.addEventListener('keydown', ev => {
    if (ev.isComposing || ev.altKey || !(ev.ctrlKey || ev.metaKey)) return;
    const key = ev.key.toLowerCase();
    const isUndo = key === 'z' && !ev.shiftKey;
    const isRedo = key === 'y' || (key === 'z' && ev.shiftKey);
    if (!isUndo && !isRedo) return;
    // Not offsetParent: the full-screen canvas is position: fixed, which makes offsetParent null.
    if (document.getElementById('pipelineWorkspace')?.classList.contains('hidden')) return;
    const studio = document.getElementById('pipeStudio');
    if (!studio || !studio.getClientRects().length) return;
    if (document.querySelector('.modal-backdrop:not(.hidden)')) return;
    // Text fields keep their own native undo while they have focus. Checkboxes, selects and buttons have none,
    // so the pipeline history handles Ctrl+Z right after toggling one in the inspector.
    if (isTextEditTarget(ev.target)) return;
    ev.preventDefault();
    if (isUndo) undoPipelineEdit(); else redoPipelineEdit();
  });
  function isPipelineDirty() {
    return pState.savedSnapshot != null && pipelineSnapshot() !== pState.savedSnapshot;
  }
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
    setVal('pipeFilePathsInput', (inp.filePaths || []).join('\n'));
    setVal('pipePrevRouteFilter', inp.previousRouteFilter || '');
    setVal('pipeConcurrency', String(pipelineConcurrency(p)));

    const pre = p.preprocess || {};
    setChecked('pipePreEnabled', !!pre.enabled);
    setVal('pipePreEngine', pre.engine || 'powershell');
    setVal('pipePreScript', pre.script || '');
    setVal('pipeContextKind', pre.contextKind || 'text');
    setVal('pipeContextTemplate', pre.contextTemplate || '');
    onPreprocessEnabledChanged(false);

    const sched = p.schedule || {};
    setChecked('pipeSchedEnabled', !!sched.enabled);
    setChecked('pipeSchedAllowScripts', !!sched.allowAutoScripts);
    setVal('pipeSchedInterval', String(sched.intervalMinutes || 60));
    setVal('pipeSchedMode', sched.mode || 'mock');
    updateScheduleButton();

    refreshProfileSelects();
    renderPipelineRunsSelects();
    renderPreprocessVarChips();
    renderPostActionsEditor();
    enhanceAllScriptEditors();
    if (typeof renderBatchFilterChips === 'function') renderBatchFilterChips();
    updateStepperBadges();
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
    if (pState.formSyncSuspended > 0) return;
    const p = pState.pipeline;
    p.name = document.getElementById('pipelineNameInput')?.value.trim() || p.name;
    const rawKey = document.getElementById('pipelineKeyInput')?.value.trim() || '';
    if (rawKey) {
      p.id = rawKey.split('/').pop();
    }
    p.description = document.getElementById('pipelineDescInput')?.value || '';
    const titleEl = document.getElementById('pipelineTitle');
    if (titleEl) titleEl.textContent = p.name || t('pipe.draftOption');
    const headDesc = document.getElementById('pipelineHeadDesc');
    if (headDesc) headDesc.textContent = p.description || '';
    const profSel = document.getElementById('pipeProfileSelect');
    if (profSel && profSel.value) p.profileKey = profSel.value;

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
    p.input.maxRecords = Math.min(5000, Math.max(1, Number(document.getElementById('batchMaxFiles')?.value || 500)));
    p.input.maxCharsPerRecord = Math.min(200000, Math.max(500, Number(document.getElementById('batchMaxChars')?.value || 32000)));
    const fileLines = (document.getElementById('pipeFilePathsInput')?.value || '')
      .split(/\r?\n/).map(s => s.trim()).filter(Boolean);
    p.input.filePaths = fileLines;
    p.input.previousRunId = document.getElementById('pipePrevRunId')?.value || '';
    p.input.previousRouteFilter = document.getElementById('pipePrevRouteFilter')?.value.trim() || '';
    const concEl = document.getElementById('pipeConcurrency');
    if (concEl) p.concurrency = pipelineConcurrency({ concurrency: concEl.value });

    p.preprocess = p.preprocess || {};
    p.preprocess.enabled = !!document.getElementById('pipePreEnabled')?.checked;
    p.preprocess.engine = document.getElementById('pipePreEngine')?.value || 'powershell';
    p.preprocess.script = document.getElementById('pipePreScript')?.value || '';
    p.preprocess.contextKind = document.getElementById('pipeContextKind')?.value || 'text';
    p.preprocess.contextTemplate = document.getElementById('pipeContextTemplate')?.value || '';

    p.tableConfig = p.tableConfig || {};
    p.tableConfig.hiddenColumns = Array.from(pState.hiddenColumns);

    p.schedule = p.schedule || {};
    p.schedule.enabled = !!document.getElementById('pipeSchedEnabled')?.checked;
    p.schedule.allowAutoScripts = !!document.getElementById('pipeSchedAllowScripts')?.checked;
    p.schedule.intervalMinutes = Math.max(1, Number(document.getElementById('pipeSchedInterval')?.value || 60));
    p.schedule.mode = document.getElementById('pipeSchedMode')?.value || 'mock';
    updateScheduleButton();

    updateProfileSummaryLabel();
    updateStepperBadges();
    renderPreprocessVarChips();
    syncCodeHighlight(document.getElementById('pipePreScript'));
    renderPipelineFlowDiagram();
    updatePipelineDirtyUi();
  }

  function setPipelineSourceType(srcType, sync = true) {
    pState.pipeline.input = pState.pipeline.input || {};
    pState.pipeline.input.sourceType = srcType;
    document.querySelectorAll('.pipe-src-btn').forEach(b => {
      b.classList.toggle('active', b.dataset.src === srcType);
    });
    document.querySelectorAll('.pipe-src-panel').forEach(panel => {
      panel.classList.toggle('hidden', panel.id !== `pipeSrcPanel-${srcType}`);
    });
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

  function renderDetectedFieldChips(columns) {
    const box = document.getElementById('pipeFieldChips');
    if (!box) return;
    const cols = [...(columns || []), '_source'];
    box.innerHTML = cols.map(c =>
      `<button type="button" class="pipe-field-chip" onclick="insertTemplateField('${jsAttr(esc(c))}')">{{${esc(c)}}}</button>`
    ).join('');
    renderPostActionsEditor();
  }

  async function saveCurrentPipeline() {
    syncPipelineFromForm();
    const keyInput = document.getElementById('pipelineKeyInput')?.value.trim();
    const targetKey = keyInput || pState.currentKey || pState.pipeline.id || 'my-pipeline';
    pState.pipeline.id = targetKey.split('/').pop();
    try {
      const res = await api(`/api/pipelines/${encodeURIComponent(targetKey)}`, {
        method: 'PUT',
        body: JSON.stringify(pState.pipeline)
      });
      pState.pipelines = res.pipelines || [];
      pState.currentKey = res.document.pipelineKey;
      pState.pipeline = res.document.pipeline;
      // The server sends back its normalised copy: that is the same edit state, not a new step to undo.
      rebasePipelineHistory(() => {
        renderPipelineSelect();
        renderPipelineForm();
        markPipelineClean();
      });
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
    const targetKey = `${pState.currentKey}-copy`;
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
      createNewPipelineDraft();
      return;
    }
    const key = pState.currentKey;
    openConfirmModal(t('common.delete'), t('pipe.deleteConfirm', { key }), async () => {
      const res = await api(`/api/pipelines/${encodeURIComponent(key)}`, { method: 'DELETE' });
      pState.pipelines = res.pipelines || [];
      createNewPipelineDraft();
      showToast(t('pipe.toastDeleted', { key }));
    });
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
          sizeBytes: (it.text || '').length,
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
        const text = await f.text();
        loaded.push({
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

  function updateInlineFilesHint() {
    const count = pState.inlineFiles.length;
    const el = document.getElementById('pipeBrowserFilesHint');
    if (el) {
      el.textContent = count ? t('pipe.stagedFiles', { n: count }) : '';
    }
    const badge = document.getElementById('pipeFolderStagedBadge');
    const txt = document.getElementById('pipeFolderStagedText');
    if (badge && txt) {
      badge.classList.toggle('hidden', count === 0);
      txt.textContent = count ? t('pipe.stagedFiles', { n: count }) : '';
    }
    updateStepperBadges();
    renderPipelineFlowDiagram();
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

  /* Preprocess & Run */
  async function runPipelinePreprocessOnly() {
    syncPipelineFromForm();
    if (!guardPipelineRun('input')) return;
    const btn = document.getElementById('pipelinePreprocessBtn');
    const headBtn = document.getElementById('pipelineRunBtn');
    setBusy(btn, true);
    setBusy(headBtn, true);
    try {
      const res = await api('/api/pipelines/preprocess', {
        method: 'POST',
        body: JSON.stringify({
          pipeline: pState.pipeline,
          inlineFiles: pState.inlineFiles.length ? pState.inlineFiles : null
        })
      });
      pState.previewResult = res;
      if (!res.success) {
        showToast(t('pipe.toastPreErr', { msg: res.errorMessage || 'Error' }), true);
      } else {
        showToast(t('pipe.toastPreOk', { n: res.recordCount, ms: res.durationMs }));
      }
      renderDetectedFieldChips(res.columns || []);
      renderPreviewTable();
      renderPipelineLogs();
      renderPipelineFlowDiagram();
      updateStepperBadges();
      switchPipelineSubTab('preview');
    } catch (e) {
      showToast(t('pipe.toastPreErr', { msg: e.message }), true);
    } finally {
      setBusy(btn, false);
      setBusy(headBtn, false);
    }
  }

  /* The single Run button: the header's run-scope switch decides how far the run goes. */
  async function runFullPipeline() {
    if (pState.runScope === 'input') {
      await runPipelinePreprocessOnly();
      return;
    }
    syncPipelineFromForm();
    if (!guardPipelineRun(pState.runScope === 'decision' ? 'decision' : 'all')) return;
    const btn = document.getElementById('pipelineRunBtn');
    const cancelBtn = document.getElementById('pipelineCancelBtn');
    setBusy(btn, true);
    cancelBtn?.classList.remove('hidden');
    pState.abortController = new AbortController();

    const useProfileDraft = state?.doc && state.doc.profileKey === pState.pipeline.profileKey ? state.doc.profile : null;
    const autoPost = pState.runScope !== 'decision';

    try {
      /* Live runs show the estimate first (kit.js); Cancel stops here. */
      if (typeof window.kitGateLiveRun === 'function' && !(await window.kitGateLiveRun())) return;
      const runBody = {
          pipelineKey: pState.currentKey || pState.pipeline.id,
          pipeline: pState.pipeline,
          profile: useProfileDraft,
          mode: state?.mode || 'mock',
          thresholdOverride: useProfileDraft ? Number(useProfileDraft.threshold ?? 0.75) : null,
          dryRun: false,
          autoRunPostActions: autoPost,
          allowAutoScripts: false,
          preloadedRecords: pState.previewResult?.success ? pState.previewResult.records : null,
          inlineFiles: pState.inlineFiles.length ? pState.inlineFiles : null
      };
      /* Stream records as they are judged when kit.js is loaded; fall back to the one-shot call. */
      const res = typeof window.kitRunPipelineStream === 'function'
        ? await window.kitRunPipelineStream(runBody, pState.abortController.signal)
        : await api('/api/pipelines/run', { method: 'POST', signal: pState.abortController.signal, body: JSON.stringify(runBody) });

      pState.runResult = res;
      pState.trail = null;
      pState.currentRunId = res.runId || '';
      pState.selectedRecordIds.clear();

      if (res.errorMessage) {
        showToast(t('pipe.toastRunErr', { msg: res.errorMessage }), true);
      } else {
        showToast(t('pipe.toastRunOk', { n: res.processedCount, e: res.errorCount, ms: res.durationMs }));
      }

      renderDetectedFieldChips(res.columns || []);
      renderPipelineResultsTable();
      renderPostResults();
      renderPipelineLogs();
      renderPipelineFlowDiagram();
      updateStepperBadges();
      switchPipelineSubTab('results');
      await loadPipelineRunsList();

      const firstOk = (res.records || []).findIndex(r => r.execution);
      if (firstOk >= 0) selectPipelineRecord(firstOk);
    } catch (e) {
      if (e.name !== 'AbortError') {
        showToast(t('pipe.toastRunErr', { msg: e.message }), true);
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

  async function loadSavedPipelineRun(runId) {
    if (!runId) {
      pState.currentRunId = '';
      return;
    }
    try {
      const run = await api(`/api/pipeline-runs/${encodeURIComponent(runId)}`);
      pState.runResult = run;
      pState.currentRunId = run.runId;
      pState.selectedRecordIds.clear();
      renderDetectedFieldChips(run.columns || []);
      renderPipelineResultsTable();
      renderPostResults();
      renderPipelineLogs();
      renderPipelineFlowDiagram();
      updateStepperBadges();
      switchPipelineSubTab('results');
      showToast(t('pipe.toastLoadedRun', { id: run.runId }));
    } catch (e) {
      showToast(e.message, true);
    }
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
    if (countEl) countEl.textContent = String(records.length);
    if (hintEl) {
      hintEl.textContent = pre
        ? (pre.success ? `${pre.recordCount} record(s) · ${pre.durationMs} ms` : `Error: ${pre.errorMessage}`)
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
    thead.innerHTML = `<tr>
      <th style="width:46px;">#</th>
      <th>${esc(t('pipe.colSource'))}</th>
      ${cols.map(c => `<th>${esc(c)}</th>`).join('')}
      <th>${esc(t('pipe.colPromptPreview'))}</th>
    </tr>`;

    tbody.innerHTML = records.map((rec, idx) => `
      <tr class="batch-row-clickable" onclick="inspectPreviewRecord(${idx})">
        <td class="mono">${rec.index}</td>
        <td class="mono">${esc(rec.source)}</td>
        ${cols.map(c => `<td>${esc(formatFieldVal(rec.fields, c))}</td>`).join('')}
        <td class="pipe-cell-wrap small muted">${esc(rec.contextPreview || '')}</td>
      </tr>
    `).join('');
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
    try { window.kitAfterPipelineResults?.(); } catch (e) { console.warn('[kit] results', e); }
  }

  function renderPipelineResultsTableCore() {
    const run = pState.runResult;
    const records = run?.records || [];
    const countEl = document.getElementById('pipeResultCount');
    if (countEl) countEl.textContent = String(records.length);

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

    // Summary bar + clickable route badges
    const targetProf = getProfileByKey(pState.pipeline.profileKey);
    const routeColors = new Map((targetProf?.routes || []).map(r => [r.id, r.color || 'info']));
    for (const r of records) {
      if (r.execution?.route && !routeColors.has(r.execution.route)) {
        routeColors.set(r.execution.route, r.execution.routeColor || 'info');
      }
    }

    const routeSelect = document.getElementById('pipeRouteFilterSelect');
    const prevFilter = routeSelect?.value || '';
    if (routeSelect) {
      const routeOpts = Object.keys(run.routeCounts || {}).map(rid => `<option value="${esc(rid)}">${esc(rid)} (${run.routeCounts[rid]})</option>`);
      routeSelect.innerHTML = `<option value="">${esc(t('pipe.allRoutes'))}</option>` + routeOpts.join('');
      routeSelect.value = prevFilter;
    }

    const routeBadges = Object.entries(run.routeCounts || {}).map(([rid, cnt]) => {
      const col = routeColors.get(rid) || 'info';
      return `<button type="button" class="pipe-route-chip-btn" onclick="filterByRouteBadge('${jsAttr(esc(rid))}')"><span class="badge badge-${esc(col)}">${esc(rid)}: ${cnt}</span></button>`;
    }).join('');

    summaryBar.innerHTML = `
      <span class="badge">${esc(t('pipe.totalCount', { n: run.totalRecords }))}</span>
      <span class="badge">${esc(t('batch.processed'))}: ${run.processedCount}</span>
      ${run.errorCount > 0 ? `<span class="badge badge-fail">${esc(t('batch.errors'))}: ${run.errorCount}</span>` : ''}
      ${routeBadges}
      <span class="muted small mono" style="margin-left:auto;">${esc(run.mode)} · ${run.durationMs} ms</span>
    `;

    const inputCols = (run.columns || []).filter(c => c.toLowerCase() !== 'content' || (run.columns || []).length === 1);
    const qCols = run.questionColumns || [];
    const hasChained = records.some(r => r.chainedResults?.length > 0);
    renderColumnsPopover(inputCols, qCols, hasChained);

    const visibleInputCols = inputCols.filter(c => !pState.hiddenColumns.has(`in:${c}`));
    const visibleQCols = qCols.filter(q => !pState.hiddenColumns.has(`q:${q.name}`));
    const showChained = hasChained && !pState.hiddenColumns.has('meta:chained');

    const routeFilter = document.getElementById('pipeRouteFilterSelect')?.value || '';
    const keyword = (document.getElementById('pipeResultSearchInput')?.value || '').trim().toLowerCase();

    const filtered = records
      .map((r, idx) => ({ r, idx }))
      .filter(({ r }) => {
        if (routeFilter && (r.execution?.route || '').toLowerCase() !== routeFilter.toLowerCase()) return false;
        if (!keyword) return true;
        const blob = `${r.source} ${r.execution?.route || ''} ${r.execution?.routeLabel || ''} ${JSON.stringify(r.fields || {})}`.toLowerCase();
        return blob.includes(keyword);
      });

    const allFilteredSelected = filtered.length > 0 && filtered.every(({ r }) => pState.selectedRecordIds.has(r.recordId));

    thead.innerHTML = `<tr>
      <th style="width:34px;"><input type="checkbox" ${allFilteredSelected ? 'checked' : ''} onchange="toggleSelectAllFiltered(this.checked)" aria-label="Select all" /></th>
      <th style="width:42px;">#</th>
      <th>${esc(t('pipe.colRoute'))}</th>
      ${showChained ? `<th>${esc(t('pipe.colChained'))}</th>` : ''}
      <th>${esc(t('pipe.colStatus'))}</th>
      <th>${esc(t('pipe.colSource'))}</th>
      ${visibleInputCols.map(c => `<th>${esc(c)}</th>`).join('')}
      ${visibleQCols.map(q => `<th>${esc(q.name)}</th>`).join('')}
      <th style="width:136px;">${esc(t('tests.colActions'))}</th>
    </tr>`;

    pState.tableOrder = filtered.map(({ idx }) => idx);
    tbody.innerHTML = filtered.map(({ r, idx }) => {
      const exec = r.execution;
      const checked = pState.selectedRecordIds.has(r.recordId);
      const selected = idx === pState.selectedRecordIndex ? 'batch-row-selected' : '';
      const routeHtml = exec
        ? `<span class="badge badge-${esc(exec.routeColor || 'info')}">${esc(exec.routeLabel || exec.route)}</span>`
        : '-';
      const chainedHtml = (r.chainedResults || [])
        .map(c => `<span class="badge badge-${esc(c.execution?.routeColor || 'info')}" title="${esc(c.targetProfileKey)}">${esc(c.execution?.routeLabel || c.execution?.route)}</span>`)
        .join(' ');
      const statusBadge = r.status === 'ok' ? 'badge-pass' : r.status === 'ready' ? 'badge-info' : 'badge-fail';

      return `<tr class="batch-row-clickable ${selected}" onclick="openPipelineRecordFromTable(${idx})">
        <td onclick="event.stopPropagation()"><input type="checkbox" ${checked ? 'checked' : ''} onchange="toggleSelectPipelineRecord('${jsAttr(esc(r.recordId))}', this.checked)" /></td>
        <td class="mono">${r.index}</td>
        <td>${routeHtml}</td>
        ${showChained ? `<td>${chainedHtml || '-'}</td>` : ''}
        <td><span class="badge ${statusBadge}">${esc(r.status.toUpperCase())}</span></td>
        <td class="mono" title="${esc(r.source)}">${esc(r.source)}</td>
        ${visibleInputCols.map(c => `<td title="${esc(formatFieldVal(r.fields, c))}">${esc(formatFieldVal(r.fields, c))}</td>`).join('')}
        ${visibleQCols.map(q => `<td class="mono">${esc(formatQuestionCell(exec, q.name))}</td>`).join('')}
        <td onclick="event.stopPropagation()">
          ${exec ? `<button class="btn btn-default btn-sm" type="button" onclick="selectPipelineRecord(${idx})">${esc(t('batch.showFlow'))}</button>
                    <button class="btn btn-default btn-sm" type="button" onclick="addPipelineRecordAsTest(${idx})">${esc(t('batch.addTest'))}</button>` : '-'}
        </td>
      </tr>`;
    }).join('');

    updateSelectionBar();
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
    sel.value = sel.value === routeId ? '' : routeId;
    renderPipelineResultsTable();
  }

  function toggleColumnPickerPopover() {
    document.getElementById('pipeColumnsPopover')?.classList.toggle('hidden');
  }

  function renderColumnsPopover(inputCols, qCols, hasChained) {
    const pop = document.getElementById('pipeColumnsPopover');
    if (!pop) return;
    const item = (id, label) => {
      const on = !pState.hiddenColumns.has(id);
      return `<label class="checkbox-inline"><input type="checkbox" ${on ? 'checked' : ''} onchange="toggleColumnVisibility('${jsAttr(esc(id))}', this.checked)" /><span>${esc(label)}</span></label>`;
    };
    pop.innerHTML = `
      <div class="pipe-col-group-title">${esc(t('pipe.colShowInput'))}</div>
      ${inputCols.map(c => item(`in:${c}`, c)).join('')}
      <div class="pipe-col-group-title">${esc(t('pipe.colShowQuestions'))}</div>
      ${qCols.map(q => item(`q:${q.name}`, q.name)).join('')}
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

  function toggleSelectPipelineRecord(recordId, checked) {
    if (checked) pState.selectedRecordIds.add(recordId);
    else pState.selectedRecordIds.delete(recordId);
    updateSelectionBar();
  }

  function toggleSelectAllFiltered(checked) {
    const records = pState.runResult?.records || [];
    const routeFilter = document.getElementById('pipeRouteFilterSelect')?.value || '';
    const keyword = (document.getElementById('pipeResultSearchInput')?.value || '').trim().toLowerCase();
    for (const r of records) {
      if (routeFilter && (r.execution?.route || '').toLowerCase() !== routeFilter.toLowerCase()) continue;
      if (keyword) {
        const blob = `${r.source} ${r.execution?.route || ''} ${r.execution?.routeLabel || ''} ${JSON.stringify(r.fields || {})}`.toLowerCase();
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
    renderPipelineResultsTable();
    renderRecordTrail();
  }

  /* Record detail: the full input, every answer against its criteria, and where the record went,
     so a reviewer can check the judgment before approving post-actions. ←/→ walk the same lane. */
  function openPipelineRecordDetail(idx, laneIdx) {
    const recs = pState.runResult?.records || [];
    if (!recs[idx]) return;
    const route = recs[idx].execution?.route;
    pState.recordDetail = {
      idx,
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
    selectPipelineRecord(next);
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
    return `${q.instructions ? `<p class="criteria-q">${esc(q.instructions)}</p>` : ''}${items ? `<ul class="criteria-list">${items}</ul>` : ''}`;
  }

  function renderPipelineRecordDetail() {
    const d = pState.recordDetail;
    const rec = pState.runResult?.records?.[d?.idx];
    const head = document.getElementById('recordDetailHead');
    const body = document.getElementById('recordDetailBody');
    const posEl = document.getElementById('recordDetailPos');
    if (!rec || !head || !body) return;
    const ex = rec.execution;
    const profile = getProfileByKey(ex?.profileKey) || getProfileByKey(pState.pipeline.profileKey);
    const questions = profile?.questions || [];
    if (posEl) posEl.textContent = `${d.list.indexOf(d.idx) + 1} / ${d.list.length}`;

    head.innerHTML = `
      <h3 class="mono">${esc(rec.source || rec.recordId)}</h3>
      ${ex ? `<span class="badge badge-${esc(ex.routeColor || 'info')}">${esc(ex.routeLabel || ex.route)}</span>` : `<span class="badge badge-fail">${esc(rec.status)}</span>`}`;

    const p = ex?.primaryProbability;
    const gauge = ex && p != null ? `
      <div class="rec-detail-gauge">
        <div class="rec-detail-gauge-top">
          <span class="mono">${esc(ex.primaryQuestion || profile?.primaryQuestion || '')}</span>
          <strong class="mono">${Number(p).toFixed(2)}</strong>
        </div>
        <div class="rec-detail-track">
          <i class="fill" style="width:${Math.min(100, Math.max(0, p * 100))}%"></i>
          <i class="mark warn" style="left:${ex.warnThreshold * 100}%" title="warn ${ex.warnThreshold.toFixed(2)}"></i>
          <i class="mark thr" style="left:${ex.threshold * 100}%" title="threshold ${ex.threshold.toFixed(2)}"></i>
        </div>
        <div class="muted small mono">warn ${ex.warnThreshold.toFixed(2)} · threshold ${ex.threshold.toFixed(2)} · ${esc(ex.mode || '')}${ex.model ? ` · ${esc(ex.model)}` : ''} · ${ex.latencyMs} ms</div>
      </div>` : '';

    const answers = (ex?.answers || []).map(a => {
      const q = questions.find(x => x.name === a.name);
      const itemHtml = typeof renderAnswerItem === 'function' ? renderAnswerItem(a) : `<div class="ans-item mono">${esc(a.name)}</div>`;
      const crit = recordCriteriaHtml(q, a);
      return crit ? itemHtml.replace(/<\/div>\s*$/, `<div class="rec-detail-criteria">${crit}</div></div>`) : itemHtml;
    }).join('');

    const fieldEntries = Object.entries(rec.fields || {}).filter(([k]) => !/^(content|text|body|contextText)$/i.test(k));
    const fmt = v => v == null ? '' : typeof v === 'object' ? JSON.stringify(v) : String(v);
    const fields = fieldEntries.length ? `
      <div class="rec-detail-section">
        <div class="rec-detail-label">${esc(t('pipe.detailFields'))}</div>
        <table class="rec-detail-fields">${fieldEntries.map(([k, v]) => `<tr><th class="mono">${esc(k)}</th><td class="mono">${esc(fmt(v))}</td></tr>`).join('')}</table>
      </div>` : '';

    const trail = ex ? buildRecordTrail(rec) : { steps: [] };
    const after = trail.steps.filter(s => s.kind === 'script').map(s => {
      const cls = s.status === 'ok' ? 'badge-pass' : s.status === 'pending_approval' ? 'badge-warn' : s.status === 'skipped' ? '' : 'badge-fail';
      const st = s.status === 'pending_approval' ? t('pipe.pendingApproval') : String(s.status || '').toUpperCase();
      return `<li><span>⚙ ${esc(s.title)}</span> <span class="badge ${cls}">${esc(st)}</span></li>`;
    }).join('');

    body.innerHTML = `
      <div class="rec-detail-grid">
        <div class="rec-detail-col">
          <div class="rec-detail-label">${esc(t('pipe.detailInput'))}${rec.truncated ? ` <span class="badge badge-warn">truncated</span>` : ''}</div>
          <pre class="code-pre rec-detail-text">${esc(rec.contextText || rec.contextPreview || '')}</pre>
        </div>
        <div class="rec-detail-col">
          ${gauge}
          ${ex?.errorMessage || rec.note ? `<div class="small" style="color:var(--danger-fg);">${esc(ex?.errorMessage || rec.note)}</div>` : ''}
          ${answers ? `<div class="rec-detail-section"><div class="rec-detail-label">${esc(t('pipe.detailAnswers'))}</div><div class="rec-detail-answers">${answers}</div></div>` : ''}
          ${fields}
          ${after ? `<div class="rec-detail-section"><div class="rec-detail-label">${esc(t('pipe.detailAfter'))}</div><ul class="rec-detail-after">${after}</ul></div>` : ''}
        </div>
      </div>
      <div class="modal-footer">
        <span class="muted small">${esc(t('pipe.detailKeys'))}</span>
        ${state?.doc ? `<button class="btn btn-default btn-sm" type="button" onclick="addPipelineRecordAsTest(${d.idx})">${esc(t('pipe.detailAddTest'))}</button>` : ''}
        <button class="btn btn-default btn-sm" type="button" onclick="closeModal('recordDetailModal')">${esc(t('common.close'))}</button>
      </div>`;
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
    if (!state?.doc || !rec) return;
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
    const selected = getSelectedPipelineRecords();
    if (!selected.length) return;
    const profileKey = pState.pipeline.profileKey || state?.selectedKey;
    const profileDraft = state?.doc && state.doc.profileKey === profileKey ? state.doc.profile : null;
    try {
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
    pState.runResult.records = pState.runResult.records.map(r => map.get(r.recordId) || r);
    for (const r of pState.runResult.records) {
      if (r.status === 'error') errors++;
      else if (r.execution) {
        processed++;
        counts[r.execution.route] = (counts[r.execution.route] || 0) + 1;
      }
    }
    pState.runResult.routeCounts = counts;
    pState.runResult.errorCount = errors;
    pState.runResult.processedCount = processed;
    renderPipelineResultsTable();
    renderPipelineFlowDiagram();
  }

  function openChainProfileModal() {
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
    pState.previewResult = {
      success: true,
      recordCount: records.length,
      columns: Object.keys(records[0]?.fields || {}),
      records,
      logs: [],
      durationMs: 0
    };
    renderDetectedFieldChips(pState.previewResult.columns);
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
    if (parentPath) {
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
    }
    const routes = getProfileByKey(profileKey)?.routes || [];
    const resolvedRouteId = trigger === 'route' ? (routeId || routes[0]?.id || '') : '';
    const newId = `action-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 5)}`;
    targetList.push({
      id: newId,
      trigger,
      routeId: resolvedRouteId,
      actionType: actionType === 'profile' ? 'profile' : 'script',
      executionMode: 'batch',
      enabled: true,
      requireConfirmation: true,
      targetProfileKey: '',
      contextTemplate: '',
      scriptEngine: 'powershell',
      script: actionType === 'profile' ? '' : '$Records |\n  Select-Object _source, _routeLabel, _primaryProbability |\n  Export-Csv -Path "C:\\temp\\decision-output.csv" -NoTypeInformation -Encoding UTF8\nWrite-Output "Exported $($Records.Count) records"',
      timeoutSec: 60,
      description: '',
      postActions: []
    });
    pState.openSteps.add('post');
    applyOpenStepsToDom();
    pState.expandedPostActions.add(newId);
    if (parentPath) {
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
      pState.sel = removed?.trigger === 'complete'
        ? { kind: 'complete', parentPath: parent }
        : { kind: 'route', parentPath: parent, routeId: removed?.routeId || '' };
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
    const hasRunResults = !!(pState.runResult?.records?.length);
    const safePath = esc(actionPath);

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
      targetName = targetProfMeta?.name || chainedProf?.name || (act.targetProfileKey || '(未選択)');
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
            <button type="button" class="pipe-insp-route-add" title="${esc(t('pipe.cvAdd'))}" onclick="addPipelinePostActionForRoute('route', '${jsAttr(esc(cr.id))}', '${jsAttr(safePath)}', 'script')">+</button>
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
            <button class="icon-btn" type="button" onclick="removePipelinePostAction('${jsAttr(safePath)}')" title="${esc(t('common.delete'))}">✕</button>
          </div>
        </div>
        ${expanded ? `
          <div class="pipe-post-body">
            ${isUnmatched ? `<div class="pipe-post-warn">⚠ ${esc(t('pipe.routeMismatchWarn', { route: act.routeId || '(empty)' }))}</div>` : ''}
            <div class="pipe-post-form-grid">
              <label class="field">
                <span>${esc(t('pipe.triggerLabel'))}</span>
                <select class="input input-sm" data-act-field="trigger" onchange="updatePostActionField('${jsAttr(safePath)}', 'trigger', this.value)">
                  <option value="route" ${isRoute ? 'selected' : ''}>${esc(t('pipe.triggerRoute'))}</option>
                  <option value="complete" ${!isRoute ? 'selected' : ''}>${esc(t('pipe.triggerComplete'))}</option>
                </select>
              </label>
              ${isRoute ? `
                <label class="field">
                  <span>${esc(t('pipe.routeLabel'))}</span>
                  ${routes.length
                    ? `<select class="input input-sm mono" data-act-field="routeId" onchange="updatePostActionField('${jsAttr(safePath)}', 'routeId', this.value)"><option value="">(select)</option>${routeOptions}</select>`
                    : `<input class="input input-sm mono" value="${esc(act.routeId || '')}" placeholder="routeId" oninput="updatePostActionField('${jsAttr(safePath)}', 'routeId', this.value)" />`}
                </label>
              ` : `<div class="field"><span>${esc(t('pipe.routeLabel'))}</span><div class="pipe-static-val muted small">${esc(t('pipe.triggerComplete'))}</div></div>`}
              <label class="field">
                <span>${esc(t('pipe.actionTypeLabel'))}</span>
                <select class="input input-sm" data-act-field="actionType" onchange="updatePostActionField('${jsAttr(safePath)}', 'actionType', this.value)">
                  <option value="none" ${actType === 'none' ? 'selected' : ''}>${esc(t('pipe.actNone'))}</option>
                  <option value="profile" ${actType === 'profile' ? 'selected' : ''}>${esc(t('pipe.actProfile'))}</option>
                  <option value="script" ${actType === 'script' ? 'selected' : ''}>${esc(t('pipe.actScript'))}</option>
                </select>
              </label>
            </div>
            <label class="field">
              <span>${esc(t('pipe.descLabel'))}</span>
              <input class="input input-sm" value="${esc(act.description || '')}" placeholder="${esc(t('pipe.postDescPh'))}" oninput="updatePostActionField('${jsAttr(safePath)}', 'description', this.value)" />
            </label>
            <label class="field pipe-memo-field">
              <span>${esc(t('memo.label'))} <span class="field-key">note</span></span>
              <textarea class="input input-sm" rows="2" placeholder="${esc(t('memo.ph'))}" oninput="updatePostActionNote('${jsAttr(safePath)}', this.value)">${esc(act.note || '')}</textarea>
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
              <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('route', '${jsAttr(esc(r.id))}', '${jsAttr(safeParentPath)}')">${esc(t('pipe.addForRoute'))}</button>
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
            <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('route', '', '${jsAttr(safeParentPath)}')">${esc(t('pipe.addForRoute'))}</button>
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
          <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('complete', '', '${jsAttr(safeParentPath)}')">${esc(t('pipe.addForRoute'))}</button>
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
      enhanceAllScriptEditors();
      return;
    }
    if (inspBox) inspBox.innerHTML = '';
    const ancestors = new Set();
    if (pState.pipeline.profileKey) ancestors.add(pState.pipeline.profileKey);

    list.innerHTML = renderRouteLanesHtml(actions, pState.pipeline.profileKey, '', 0, ancestors);
    syncPostActionSelects(list, actions, '');
    enhanceAllScriptEditors();
  }

  function updatePostActionField(path, field, val) {
    const act = getActionByPath(path);
    if (!act) return;
    act[field] = val;
    if (field === 'trigger' || field === 'routeId' || field === 'actionType' || field === 'enabled' || field === 'targetProfileKey' || field === 'scriptEngine' || field === 'executionMode') {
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

  /** Puts a memo field at the top of each step card (STEP 1-4) and fills it from the pipeline. */
  function renderStepNoteFields() {
    for (const step of ['input', 'preprocess', 'decision', 'post']) {
      const body = document.querySelector(`.pipe-acc-card[data-acc-step="${step}"] > .pipe-acc-body`);
      if (!body) continue;
      let ta = body.querySelector(':scope > .pipe-memo-field textarea');
      if (!ta) {
        const label = document.createElement('label');
        label.className = 'field pipe-memo-field';
        label.innerHTML = `<span>${esc(t('memo.label'))} <span class="field-key">stepNotes.${step}</span></span>
          <textarea class="input input-sm" rows="2" data-step-note="${step}" placeholder="${esc(t('memo.ph'))}"></textarea>`;
        body.prepend(label);
        ta = label.querySelector('textarea');
        ta.addEventListener('input', () => setPipelineStepNote(step, ta.value));
      }
      if (document.activeElement !== ta) ta.value = stepNoteOf(step);
      // On the canvas, STEP 4's card also hosts a selected action or route: show the step memo only for the step itself.
      const own = pState.view !== 'canvas' || step !== 'post' || pState.sel?.kind === 'step';
      ta.closest('.pipe-memo-field').classList.toggle('hidden', !own);
    }
  }

  function memoHtml(note) {
    const text = String(note || '').trim();
    return text ? `<span class="pc-memo" title="${esc(text)}">${esc(text)}</span>` : '';
  }

  function runConfiguredPostActionNow(path) {
    const { list, idx, parent } = getActionListAndIndex(path);
    const act = list && idx >= 0 ? list[idx] : null;
    const records = pState.runResult?.records || [];
    if (!act || !records.length) return;
    const resolveExec = r => parent
      ? r.chainedResults?.find(c => c.actionId === parent.id)?.execution
      : r.execution;
    const targets = act.trigger === 'complete'
      ? records.filter(r => resolveExec(r))
      : records.filter(r => (resolveExec(r)?.route || '').toLowerCase() === (act.routeId || '').toLowerCase());
    if (act.actionType === 'script' && act.requireConfirmation !== false) {
      openScriptConfirmModal(act, targets, parent?.id || null);
    } else {
      executePostActionDirect(act, targets, parent?.id || null);
    }
  }

  function openScriptConfirmModal(action, targetRecords, parentActionId = null) {
    pState.pendingScriptConfirm = { action, targetRecords, parentActionId };
    const meta = document.getElementById('scriptConfirmMeta');
    const code = document.getElementById('scriptConfirmCode');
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
    await executePostActionDirect(pending.action, pending.targetRecords, pending.parentActionId || null);
  }

  async function executePostActionDirect(action, targetRecords, parentActionId = null, opts = {}) {
    try {
      const res = await api('/api/pipelines/post-action', {
        method: 'POST',
        body: JSON.stringify({
          action,
          records: targetRecords,
          mode: state?.mode || 'mock',
          concurrency: pipelineConcurrency(),
          pipelineKey: pState.currentKey || pState.pipeline.id,
          runId: pState.currentRunId || null,
          parentActionId
        })
      });
      if (pState.runResult) {
        const updatedMap = new Map((res.records || []).map(r => [r.recordId, r]));
        pState.runResult.records = pState.runResult.records.map(r => updatedMap.get(r.recordId) || r);
        const toMerge = [res.actionResult, ...(res.childActionResults || [])].filter(Boolean);
        for (const item of toMerge) {
          const existingIdx = (pState.runResult.postActionResults || []).findIndex(p => p.actionId === item.actionId);
          if (existingIdx >= 0) pState.runResult.postActionResults[existingIdx] = item;
          else pState.runResult.postActionResults = [...(pState.runResult.postActionResults || []), item];
        }
        renderPipelineResultsTable();
        renderPostResults();
      }
      if (!opts.silent) showToast(t('pipe.toastPostOk', { id: action.id, status: res.actionResult.status }));
      return res.actionResult?.status === 'ok';
    } catch (e) {
      if (!opts.silent) showToast(e.message, true);
      return false;
    }
  }

  /* Post-action results as a tree that mirrors the configured chain, so each result shows where it hangs. */
  function postRouteContextHtml(parentAct, act) {
    const profileKey = parentAct ? parentAct.targetProfileKey : pState.pipeline.profileKey;
    const prof = getProfileByKey(profileKey);
    const profName = prof?.name || profileKey || '-';
    if (act.trigger === 'complete') {
      return `<span class="pipe-post-ctx">${esc(profName)} <span class="pipe-post-ctx-sep">›</span> <span class="badge badge-purple">${esc(t('pipe.triggerComplete'))}</span></span>`;
    }
    const route = (prof?.routes || []).find(r => (r.id || '').toLowerCase() === (act.routeId || '').toLowerCase());
    return `<span class="pipe-post-ctx">${esc(profName)} <span class="pipe-post-ctx-sep">›</span> <span class="badge badge-${esc(route?.color || 'info')}">${esc(route?.label || act.routeId || '-')}</span></span>`;
  }

  function postResultCardHtml(pr, idx, act, parentAct) {
    const badgeCls = pr.status === 'ok' ? 'badge-pass' : pr.status === 'pending_approval' ? 'badge-warn' : pr.status === 'skipped' ? '' : 'badge-fail';
    const statusTxt = pr.status === 'pending_approval' ? t('pipe.pendingApproval') : pr.status.toUpperCase();
    const ctx = act
      ? postRouteContextHtml(parentAct, act)
      : `<span class="pipe-post-ctx mono">${esc(pr.trigger)}${pr.routeId ? `=${esc(pr.routeId)}` : ''}</span>`;
    const kind = pr.actionType === 'profile'
      ? `↗ ${esc(getProfileByKey(pr.targetProfileKey || act?.targetProfileKey)?.name || pr.targetProfileKey || act?.targetProfileKey || 'profile')}`
      : pr.actionType === 'script' ? '⚙ script' : esc(pr.actionType);
    return `
      <div class="pipe-post-result-card ${pr.status === 'pending_approval' ? 'is-pending' : ''}" data-post-result-idx="${idx}">
        <div class="pipe-post-result-head">
          <div class="pipe-post-result-title">
            ${ctx}
            <strong>${esc(pr.description || pr.actionId)}</strong>
            <span class="muted small mono">${kind} · ${pr.targetRecordCount} record(s)</span>
          </div>
          <div class="panel-head-actions">
            <span class="badge ${badgeCls}">${esc(statusTxt)}</span>
            ${pr.status === 'pending_approval'
              ? `<button class="btn btn-primary btn-sm" type="button" onclick="approvePendingPostAction(${idx})">${esc(t('pipe.approveAndRun'))}</button>`
              : ''}
          </div>
        </div>
        ${pr.outputPreview ? `<pre class="code-pre" style="max-height:140px;">${esc(pr.outputPreview)}</pre>` : ''}
        ${pr.errorMessage ? `<div class="small" style="color:var(--danger-fg);">${esc(pr.errorMessage)}</div>` : ''}
      </div>`;
  }

  function renderPostResults() {
    const list = document.getElementById('pipePostResultsList');
    const countEl = document.getElementById('pipePostCount');
    const results = pState.runResult?.postActionResults || [];
    if (countEl) countEl.textContent = String(results.length);
    updatePendingApprovalsUi();
    if (!list) return;

    if (!results.length) {
      list.innerHTML = `<div class="muted small" style="padding:18px 0;">${esc(t('pipe.postResultsEmpty'))}</div>`;
      return;
    }

    const byId = new Map(results.map((pr, idx) => [pr.actionId, { pr, idx }]));
    const used = new Set();
    const renderLevel = (actions, parentAct) => (actions || []).map(act => {
      const hit = byId.get(act.id);
      const childHtml = renderLevel(act.postActions, act);
      if (!hit && !childHtml) return '';
      if (hit) used.add(act.id);
      const card = hit
        ? postResultCardHtml(hit.pr, hit.idx, act, parentAct)
        : `<div class="pipe-post-result-card is-ghost"><div class="pipe-post-result-title">${postRouteContextHtml(parentAct, act)}<strong>${esc(act.description || act.id)}</strong></div></div>`;
      return `<div class="pipe-post-tree-node">${card}${childHtml ? `<div class="pipe-post-tree-children">${childHtml}</div>` : ''}</div>`;
    }).join('');

    let html = renderLevel(pState.pipeline.postActions, null);
    // Results whose action is no longer in the configuration (edited since the run) go last, flat.
    html += results.map((pr, idx) => used.has(pr.actionId) ? '' : `<div class="pipe-post-tree-node">${postResultCardHtml(pr, idx, null, null)}</div>`).join('');
    list.innerHTML = html;
  }

  function updatePendingApprovalsUi() {
    const results = pState.runResult?.postActionResults || [];
    const n = results.filter(pr => pr.status === 'pending_approval').length;
    const btn = document.getElementById('pipelinePendingBtn');
    const countEl = document.getElementById('pipelinePendingCount');
    if (countEl) countEl.textContent = String(n);
    btn?.classList.toggle('hidden', n === 0);
    const bulkBtn = document.getElementById('pipePostApproveAllBtn');
    const bulkCount = document.getElementById('pipePostApproveAllCount');
    if (bulkCount) bulkCount.textContent = String(n);
    bulkBtn?.classList.toggle('hidden', n === 0);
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
    openScriptConfirmModal(entry.action, entry.targets, entry.parentActionId);
  }

  /* Bulk approval: review every pending post-action in one dialog and run the checked ones in order. */
  function listPendingEntries() {
    const results = pState.runResult?.postActionResults || [];
    const entries = results
      .map((pr, idx) => pr.status === 'pending_approval' ? resolvePendingEntry(idx) : null)
      .filter(Boolean);
    // Configured order (route lanes first, "on complete" last) so summary steps see the copies done.
    const order = [];
    const walk = list => (list || []).forEach(a => { order.push(a.id); walk(a.postActions); });
    walk(pState.pipeline.postActions);
    const rank = e => {
      const i = order.indexOf(e.pr.actionId);
      return (e.action.trigger === 'complete' ? 100000 : 0) + (i < 0 ? 50000 + e.idx : i);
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
        const parentAct = e.parentActionId ? findPostActionById(pState.pipeline.postActions || [], e.parentActionId)?.action : null;
        const ctx = action && findPostActionById(pState.pipeline.postActions || [], pr.actionId)
          ? postRouteContextHtml(parentAct, action)
          : `<span class="pipe-post-ctx mono">${esc(pr.trigger)}${pr.routeId ? `=${esc(pr.routeId)}` : ''}</span>`;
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
              <span class="muted small mono">${esc(action.scriptEngine || 'powershell')} · ${esc(action.executionMode || 'batch')} · ${e.targets.length} record(s)</span>
              <details class="bulk-approve-details" onclick="event.stopPropagation()">
                <summary class="small">${esc(t('pipe.bulkApproveDetails'))}</summary>
                <div class="bulk-approve-records small mono">${shown.map(ri => `<button type="button" class="bulk-approve-rec" title="${esc(allRecs[ri].execution?.routeLabel || '')}" onclick="event.preventDefault(); openPipelineRecordDetail(${ri}, [${idxs.join(',')}])">${esc(allRecs[ri].source || allRecs[ri].recordId)}</button>`).join('')}${ids.length > shown.length ? `<span class="muted">… +${ids.length - shown.length}</span>` : ''}</div>
                <pre class="code-pre" style="max-height:200px;">${esc(action.script || '')}</pre>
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
      const success = await executePostActionDirect(e.action, targets, e.parentActionId, { silent: true });
      if (success) ok++; else failed++;
    }
    showToast(t('pipe.bulkApproveDone', { ok, failed }), failed > 0);
  }

  function resolvePendingEntry(idx) {
    const pr = pState.runResult?.postActionResults?.[idx];
    if (!pr) return null;
    const found = findPostActionById(pState.pipeline.postActions || [], pr.actionId);
    const configured = found?.action || null;
    const action = configured || {
      id: pr.actionId,
      trigger: pr.trigger,
      routeId: pr.routeId,
      actionType: pr.actionType,
      executionMode: pr.executionMode,
      scriptEngine: 'powershell',
      script: pr.scriptPreview || '',
      requireConfirmation: true,
      description: pr.description
    };
    const idSet = new Set(pr.targetRecordIds || []);
    const targets = (pState.runResult?.records || []).filter(r => idSet.has(r.recordId));
    return { idx, pr, action, targets, parentActionId: found?.parent?.id || null };
  }

  /* Logs */
  function renderPipelineLogs() {
    const list = document.getElementById('pipeLogsList');
    const countEl = document.getElementById('pipeLogCount');
    const logs = pState.runResult?.logs || pState.previewResult?.logs || [];
    if (countEl) countEl.textContent = String(logs.length);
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
    return path === '' || path == null ? 0 : String(path).split('.').length;
  }

  function profileKeyForParent(parentPath) {
    if (!parentPath) return pState.pipeline.profileKey || '';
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
    walk(pState.pipeline.postActions, '');
    return found;
  }

  function countProfileUses() {
    const uses = new Map();
    const add = k => { if (k) uses.set(k, (uses.get(k) || 0) + 1); };
    add(pState.pipeline.profileKey);
    const walk = list => (list || []).forEach(a => {
      if (a.enabled !== false && a.actionType === 'profile') add(a.targetProfileKey);
      walk(a.postActions);
    });
    walk(pState.pipeline.postActions);
    return uses;
  }

  function lowerCountMap(obj) {
    const m = new Map();
    for (const [k, v] of Object.entries(obj || {})) m.set(String(k).toLowerCase(), v);
    return m;
  }

  /** Route counts for the fan under parentPath ('' = the pipeline's own profile). */
  function routeCountsFor(parentPath) {
    const run = pState.runResult;
    if (!run) return null;
    if (!parentPath) return lowerCountMap(run.routeCounts);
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

  function postResultFor(actionId) {
    const list = pState.runResult?.postActionResults || [];
    for (let i = list.length - 1; i >= 0; i--) {
      if (list[i].actionId === actionId) return list[i];
    }
    return null;
  }

  function isCanvasBranchOpen(act, path) {
    const id = ensureActionId(act, path);
    if (pState.canvasOpen.has(id)) return true;
    if (pState.canvasClosed.has(id)) return false;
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
    if (sel.kind === 'action') return `action:${sel.path}`;
    if (sel.kind === 'route') return `route:${sel.parentPath}|${(sel.routeId || '').toLowerCase()}`;
    if (sel.kind === 'complete') return `complete:${sel.parentPath}`;
    return '';
  }

  function selectPipelineNode(kind, a = '', b = '') {
    pState.userPicked = true;
    if (kind === 'step') pState.sel = { kind, step: a || 'decision' };
    else if (kind === 'action') pState.sel = { kind, path: String(a) };
    else if (kind === 'route') pState.sel = { kind, parentPath: String(a || ''), routeId: b || '' };
    else if (kind === 'complete') pState.sel = { kind, parentPath: String(a || '') };
    applyPipelineSelection();
  }

  function validateSelection() {
    const sel = pState.sel;
    if (!sel) { pState.sel = { kind: 'step', step: 'decision' }; return; }
    if (sel.kind === 'action' && !getActionByPath(sel.path)) {
      pState.sel = { kind: 'step', step: 'post' };
    } else if ((sel.kind === 'route' || sel.kind === 'complete') && sel.parentPath && !getActionByPath(sel.parentPath)) {
      pState.sel = { kind: 'step', step: 'post' };
    }
  }

  function applyPipelineSelection() {
    validateSelection();
    const sel = pState.sel;
    const stepOf = sel.kind === 'step' ? sel.step : 'post';
    document.querySelectorAll('#pipeSubPanel-setup .pipe-acc-card').forEach(c => {
      c.classList.toggle('is-insp-active', c.dataset.accStep === stepOf);
    });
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
        decision: ['STEP 3', t('pipe.step3Title')],
        post: ['STEP 4', t('pipe.step4Title')]
      };
      [kicker, title] = map[sel.step] || map.decision;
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
      ctx = `<span class="pipe-post-ctx">${esc(profileDisplayName(profileKeyForParent(sel.parentPath)) || '-')}</span>`;
    } else if (sel.kind === 'complete') {
      kicker = t('pipe.inspRoute');
      title = t('pipe.laneCompleteTitle');
      ctx = `<span class="pipe-post-ctx">${esc(profileDisplayName(profileKeyForParent(sel.parentPath)) || '-')}</span>`;
    }
    head.innerHTML = `
      <span class="pipe-insp-kicker">${esc(kicker)}</span>
      <h2 class="pipe-insp-title">${esc(title)}</h2>
      ${ctx ? `<div class="pipe-insp-ctx">${ctx}</div>` : ''}`;
  }

  function inspectorContextHtml(parentPath, act) {
    const parentAct = parentPath ? getActionByPath(parentPath) : null;
    const crumbs = [];
    const segs = String(parentPath || '').split('.').filter(s => s !== '');
    crumbs.push(esc(profileDisplayName(pState.pipeline.profileKey) || '-'));
    for (let i = 1; i <= segs.length; i++) {
      const a = getActionByPath(segs.slice(0, i).join('.'));
      if (a) crumbs.push(esc(profileDisplayName(a.targetProfileKey)));
    }
    const last = postRouteContextHtml(parentAct, act);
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
    return `• ${t('pipe.actNone')}`;
  }

  /* ---------- inspector: post-action content ---------- */

  function renderInspectorPostHtml() {
    const sel = pState.sel || {};
    const profiles = getAllProfileItems();
    if (sel.kind === 'action') {
      const act = getActionByPath(sel.path);
      if (!act) return '';
      const parentPath = parentPathOf(sel.path);
      const routes = getProfileByKey(profileKeyForParent(parentPath))?.routes || [];
      const isRoute = (act.trigger || 'route') === 'route';
      const unmatched = isRoute && routes.length && !routes.some(r => r.id.toLowerCase() === (act.routeId || '').toLowerCase());
      return renderPostActionCardHtml(act, sel.path, routes, profiles, !!unmatched, pathDepth(parentPath), ancestorProfilesOf(parentPath), { inspector: true });
    }
    if (sel.kind === 'route' || sel.kind === 'complete') {
      const parentPath = sel.parentPath || '';
      const parentAct = parentPath ? getActionByPath(parentPath) : null;
      const list = parentAct ? (parentAct.postActions || []) : (pState.pipeline.postActions || []);
      const isComplete = sel.kind === 'complete';
      const prof = getProfileByKey(profileKeyForParent(parentPath));
      const r = isComplete ? null : (prof?.routes || []).find(x => x.id.toLowerCase() === (sel.routeId || '').toLowerCase());
      const counts = routeCountsFor(parentPath);
      const cnt = !isComplete && counts ? (counts.get((sel.routeId || '').toLowerCase()) || 0) : null;
      const lane = list
        .map((a, i) => ({ a, path: parentPath ? `${parentPath}.${i}` : String(i) }))
        .filter(({ a }) => isComplete
          ? a.trigger === 'complete'
          : (a.trigger || 'route') === 'route' && (a.routeId || '').toLowerCase() === (sel.routeId || '').toLowerCase());
      const trig = isComplete ? 'complete' : 'route';
      const rid = esc(isComplete ? '' : (sel.routeId || ''));
      const pp = esc(parentPath);
      return `
        <div class="pipe-insp-route">
          <div class="pipe-insp-route-head">
            ${isComplete
              ? `<span class="badge badge-purple">${esc(t('pipe.laneCompleteTitle'))}</span>`
              : `<span class="badge badge-${esc(r?.color || 'info')}">${esc(r?.label || sel.routeId)}</span> <code class="pipe-route-id-code">${esc(sel.routeId)}</code>`}
            ${cnt != null ? `<span class="pc-count">${esc(t('pipe.recordsCountUnit', { n: cnt }))}</span>` : ''}
          </div>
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
          </div>
        </div>`;
    }
    // STEP 4 overview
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
      <button type="button" class="pc-node pc-step ${selected ? 'is-selected' : ''} ${opts.warn ? 'is-warn' : ''} ${opts.accent ? 'is-accent' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('step', '${step}')">
        <span class="pc-node-kicker">${esc(kicker)}</span>
        <span class="pc-node-title">${esc(title)}</span>
        ${sub ? `<span class="pc-node-sub">${esc(sub)}</span>` : ''}
        ${opts.meta ? `<span class="pc-node-meta">${opts.meta}</span>` : ''}
        ${memoHtml(stepNoteOf(step))}
        ${canvasIssueDot(opts.issue)}
      </button>`;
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
    const pr = postResultFor(aid);
    const uses = type === 'profile' && act.targetProfileKey ? (ctx.uses.get(act.targetProfileKey) || 0) : 0;
    const metas = [];
    if (!enabled) metas.push(`<span class="pc-tag">${esc(t('pipe.disabledBadge'))}</span>`);
    if (type === 'script') {
      metas.push(`<span class="pc-tag">${esc(act.executionMode === 'per-item' ? t('pipe.modePerItem') : t('pipe.modeBatch'))}</span>`);
      if (act.requireConfirmation !== false) metas.push(`<span class="pc-tag is-confirm">${esc(t('pipe.cvConfirm'))}</span>`);
    }
    if (uses > 1) metas.push(`<span class="pc-tag is-reuse" title="${esc(t('pipe.cvReuseTitle'))}">${esc(t('pipe.cvReuse', { n: uses }))}</span>`);
    if (pr) {
      const cls = pr.status === 'ok' ? 'is-ok' : pr.status === 'pending_approval' ? 'is-pending' : pr.status === 'skipped' ? '' : 'is-error';
      const txt = pr.status === 'pending_approval' ? t('pipe.pendingApproval') : pr.status.toUpperCase();
      metas.push(`<span class="pc-status ${cls}">${esc(txt)} · ${esc(t('pipe.recordsCountUnit', { n: pr.targetRecordCount }))}</span>`);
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

    return `
      <div class="pc-act-wrap" data-drag-path="${esc(path)}"
        ondragover="onPipelineCanvasDragOver(event, '${esc(parentPathOf(path))}')"
        ondrop="onPipelineCanvasDrop(event, 'action', '${esc(path)}')">
        ${wireHtml()}
        <button type="button" class="pc-node pc-act is-${esc(type)} ${enabled ? '' : 'is-disabled'} ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}" draggable="true"
          ondragstart="onPipelineCanvasDragStart(event, '${esc(path)}')" ondragend="onPipelineCanvasDragEnd(event)"
          onclick="selectPipelineNode('action', '${jsAttr(esc(path))}')">
          <span class="pc-node-title">${esc(nodeTitleFor(act))}</span>
          ${act.description ? `<span class="pc-node-sub">${esc(act.description)}</span>` : ''}
          ${metas.length ? `<span class="pc-node-meta">${metas.join('')}</span>` : ''}
          ${memoHtml(act.note)}
          ${canvasIssueDot(ctx.issues.get(key))}
        </button>
        ${below}
      </div>`;
  }

  function laneColumnHtml(headHtml, color, actions, prefix, ctx, addTrigger, addRouteId, dropKind, dropRouteId) {
    const pp = esc(prefix);
    return `
      <div class="pc-col" style="--lane:${color}">
        <div class="pc-col-head"
          ondragover="onPipelineCanvasDragOver(event, '${pp}')"
          ondrop="onPipelineCanvasDrop(event, '${dropKind}', '${pp}', '${esc(dropRouteId)}')">${headHtml}</div>
        ${actions.map(({ act, path }) => actionNodeHtml(act, path, ctx)).join('')}
        <div class="pc-col-foot">
          ${wireHtml('', 'is-ghost')}
          <button type="button" class="pc-add" onclick="addPipelinePostActionForRoute('${addTrigger}', '${jsAttr(esc(addRouteId))}', '${pp}', 'script')">${esc(t('pipe.cvAdd'))}</button>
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
          cols.push(laneColumnHtml(routeHead(r, key), LANE_COLOR[r.color] || 'var(--border-strong)', lane, prefix, ctx, 'route', r.id, 'route', r.id));
        } else {
          // Rule A: routes without actions collapse into chips.
          const cnt = counts ? (counts.get(r.id.toLowerCase()) || 0) : null;
          const selected = selKey(pState.sel) === key;
          const onTrail = pState.trail?.routes.has(`${prefix}|${r.id.toLowerCase()}`);
          const logOnly = (document.documentElement.lang || '').startsWith('ja') ? '記録のみ' : 'Log only';
          chips.push(`
            <div class="pc-chip ${selected ? 'is-selected' : ''} ${onTrail ? 'is-trail' : ''}" data-node="${esc(key)}"
              ondragover="onPipelineCanvasDragOver(event, '${esc(prefix)}')"
              ondrop="onPipelineCanvasDrop(event, 'route', '${esc(prefix)}', '${esc(r.id)}')">
              <button type="button" class="pc-chip-main" onclick="selectPipelineNode('route', '${jsAttr(esc(prefix))}', '${jsAttr(esc(r.id))}')">
                <span class="pc-chip-dot" style="background:${LANE_COLOR[r.color] || 'var(--fg-muted)'}"></span>
                <span class="pc-chip-label">${esc(r.label || r.id)}</span>
                ${r.note ? `<span class="pc-memo-mark" title="${esc(r.note)}">✎</span>` : ''}
                <span class="pc-chip-state">${cnt != null ? esc(String(cnt)) : esc(logOnly)}</span>
              </button>
              <button type="button" class="pc-chip-add" title="${esc(t('pipe.cvAdd'))}" onclick="addPipelinePostActionForRoute('route', '${jsAttr(esc(r.id))}', '${jsAttr(esc(prefix))}', 'script')">+</button>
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
        cols.push(laneColumnHtml(head, 'var(--border-strong)', routeActs, prefix, ctx, 'route', '', 'none', ''));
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
        ondragover="onPipelineCanvasDragOver(event, '${esc(prefix)}')"
        ondrop="onPipelineCanvasDrop(event, 'complete', '${esc(prefix)}', '')"
        onclick="addPipelinePostActionForRoute('complete', '', '${jsAttr(esc(prefix))}', 'script')">${esc(t('pipe.cvAddComplete'))}</button>`;
    const title = ctx.fanTitle ? `<div class="pc-fan-title">${esc(t('pipe.cvFanTitle', { profile: profileDisplayName(profileKey) || '-' }))}</div>` : '';
    return `<div class="pc-fan-wrap">${title}<div class="pc-fan ${cols.length === 1 ? 'is-single' : ''}">${cols.join('')}</div>${completeBtn}</div>`;
  }

  function renderPipelineCanvas() {
    const host = document.getElementById('pipeCanvas');
    if (!host) return;
    const p = pState.pipeline;
    let rootAct = pState.canvasRoot ? getActionByPath(pState.canvasRoot) : null;
    if (pState.canvasRoot && (!rootAct || rootAct.actionType !== 'profile' || !rootAct.targetProfileKey)) {
      pState.canvasRoot = '';
      rootAct = null;
    }
    const issues = collectPipelineIssues();
    const ctx = { uses: countProfileUses(), issues: issuesByNode(issues), ancestors: new Set() };
    const run = pState.runResult;
    let html = '';

    if (!rootAct) {
      const srcType = p.input?.sourceType || 'folder';
      const srcName = { folder: t('pipe.srcFolder'), files: t('pipe.srcFiles'), script: t('pipe.srcScript'), 'previous-run': t('pipe.srcPrev') }[srcType] || srcType;
      let inSub = '';
      if (srcType === 'folder') inSub = p.input?.folderPath || (pState.inlineFiles.length ? t('pipe.stagedFiles', { n: pState.inlineFiles.length }) : t('pipe.folderMissing'));
      else if (srcType === 'files') inSub = t('pipe.srcFiles') + ` (${(p.input?.filePaths?.length || 0) + pState.inlineFiles.length})`;
      else if (srcType === 'previous-run') inSub = p.input?.previousRunId || '-';
      else inSub = t('pipe.scriptSourceShort');
      const preOn = !!p.preprocess?.enabled || srcType === 'script';
      const preSub = preOn
        ? `${p.preprocess?.engine || 'powershell'}${p.preprocess?.contextTemplate ? ' + template' : ''}`
        : (p.preprocess?.contextTemplate ? 'template' : t('pipe.step2Direct'));
      const recCount = run?.totalRecords ?? pState.previewResult?.recordCount ?? null;
      const prof = getProfileByKey(p.profileKey);
      const qs = prof?.questions?.length || 0;
      const decSub = p.profileKey ? `${p.profileKey}${qs ? ` · ${t('pipe.cvQuestions', { n: qs })}` : ''}` : t('pipe.chkNoProfile');
      const uses = ctx.uses.get(p.profileKey) || 0;
      const decMeta = uses > 1 ? `<span class="pc-tag is-reuse" title="${esc(t('pipe.cvReuseTitle'))}">${esc(t('pipe.cvReuse', { n: uses }))}</span>` : '';
      const ancestors = new Set();
      if (p.profileKey) ancestors.add(p.profileKey);
      html += `<div class="pc-trunk">
        ${stepNodeHtml('input', inSub, srcName, `1 · ${t('pipe.cvInput')}`, { issue: ctx.issues.get('step:input') })}
        ${wireHtml(recCount != null ? t('pipe.recordsCountUnit', { n: recCount }) : '')}
        ${stepNodeHtml('preprocess', preSub, preOn ? t('pipe.cvPreOn') : t('pipe.cvPreOff'), `2 · ${t('pipe.cvPre')}`, { issue: ctx.issues.get('step:preprocess') })}
        ${wireHtml()}
        ${stepNodeHtml('decision', decSub, prof?.name || profileDisplayName(p.profileKey) || '-', `3 · ${t('pipe.cvDecision')}`, { accent: true, warn: !p.profileKey, meta: decMeta, issue: ctx.issues.get('step:decision') })}
        ${wireHtml('', 'is-fan-in')}
      </div>`;
      html += fanHtml(p.postActions || [], p.profileKey, '', { ...ctx, ancestors });
    } else {
      const path = pState.canvasRoot;
      const key = `action:${path}`;
      html += `<div class="pc-trunk">
        <button type="button" class="pc-node pc-act is-profile is-accent ${selKey(pState.sel) === key ? 'is-selected' : ''}" data-node="${esc(key)}" onclick="selectPipelineNode('action', '${jsAttr(esc(path))}')">
          <span class="pc-node-kicker">${esc(t('pipe.cvEntered'))}</span>
          <span class="pc-node-title">${esc(nodeTitleFor(rootAct))}</span>
          ${rootAct.description ? `<span class="pc-node-sub">${esc(rootAct.description)}</span>` : ''}
          ${memoHtml(rootAct.note)}
        </button>
        ${wireHtml('', 'is-fan-in')}
      </div>`;
      const anc = ancestorProfilesOf(path);
      html += fanHtml(rootAct.postActions || [], rootAct.targetProfileKey, path, { ...ctx, ancestors: anc, fanTitle: true });
    }

    host.innerHTML = html;
    host.style.zoom = String(pState.zoom);
    renderStepNoteFields();
    // Keep the trunk centred until the user scrolls the canvas themselves (profiles load later and widen it).
    if (pState.centerPending) {
      const scroll = document.getElementById('pipeCanvasScroll');
      const trunk = host.querySelector('.pc-trunk');
      if (scroll && trunk) {
        scroll.scrollTop = 0;
        const tr = trunk.getBoundingClientRect();
        const sr = scroll.getBoundingClientRect();
        scroll.scrollLeft += (tr.left + tr.width / 2) - (sr.left + scroll.clientWidth / 2);
      }
    }
    renderCanvasCrumbs();
    renderPrecheck(issues);
    requestAnimationFrame(updatePipelineMinimap);
  }

  function renderCanvasCrumbs() {
    const el = document.getElementById('pipeCanvasCrumbs');
    if (!el) return;
    const parts = [`<button type="button" class="pipe-crumb ${pState.canvasRoot ? '' : 'is-current'}" onclick="enterPipelineCanvas('')">${esc(t('pipe.cvRoot'))}</button>`];
    const segs = String(pState.canvasRoot || '').split('.').filter(s => s !== '');
    for (let i = 1; i <= segs.length; i++) {
      const path = segs.slice(0, i).join('.');
      const a = getActionByPath(path);
      if (!a) continue;
      const cur = i === segs.length;
      parts.push(`<span class="pipe-crumb-sep">›</span><button type="button" class="pipe-crumb ${cur ? 'is-current' : ''}" onclick="enterPipelineCanvas('${jsAttr(esc(path))}')">↗ ${esc(profileDisplayName(a.targetProfileKey))}</button>`);
    }
    if (pState.trail) {
      parts.push(`<span class="pipe-trail-pill">${esc(t('pipe.trailOnCanvas', { id: pState.trail.label }))} <button type="button" class="pc-mini" onclick="clearPipelineTrail()">✕</button></span>`);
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

  const ZOOM_MIN = 0.3;
  const ZOOM_MAX = 1.6;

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
    host.style.zoom = String(next);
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
    setPipelineZoom(1);
  }

  function fitPipelineCanvas() {
    const scroll = document.getElementById('pipeCanvasScroll');
    const host = document.getElementById('pipeCanvas');
    if (!scroll || !host) return;
    // Measure the content itself at 100%: the canvas stretches to the viewport (min-width: 100%),
    // so measuring it while zoomed out would shrink the result a little more on every click.
    host.style.zoom = '1';
    host.style.minWidth = '0';
    const natW = host.scrollWidth;
    const natH = host.scrollHeight;
    host.style.minWidth = '';
    const z = Math.min(1, (scroll.clientWidth - 16) / natW, (scroll.clientHeight - 16) / natH);
    pState.zoom = Math.min(ZOOM_MAX, Math.max(ZOOM_MIN, Math.floor(z * 100) / 100));
    host.style.zoom = String(pState.zoom);
    scroll.scrollTop = 0;
    scroll.scrollLeft = Math.max(0, (scroll.scrollWidth - scroll.clientWidth) / 2);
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
    requestAnimationFrame(updatePipelineMinimap);
  }

  function togglePipelineFullscreen() {
    setPipelineFullscreen(!pState.fullscreen);
  }

  function installCanvasViewport() {
    const scroll = document.getElementById('pipeCanvasScroll');
    if (!scroll || scroll.dataset.viewportReady) return;
    scroll.dataset.viewportReady = '1';
    // Ctrl / Cmd + wheel (and trackpad pinch) zooms around the cursor; plain wheel scrolls as usual.
    scroll.addEventListener('wheel', ev => {
      if (!(ev.ctrlKey || ev.metaKey)) return;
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
      if (!pState.fullscreen || ev.key !== 'Escape') return;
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
    }
    if ((srcType === 'script' || p.preprocess?.enabled) && !(p.preprocess?.script || '').trim()) {
      push('error', t('pipe.chkNoPreScript'), { kind: 'step', step: 'preprocess' }, 'input');
    }
    const items = getAllProfileItems();
    if (!p.profileKey) {
      push('error', t('pipe.chkNoProfile'), { kind: 'step', step: 'decision' });
    } else if (items.length && !items.some(it => it.key === p.profileKey)) {
      push('error', t('pipe.chkProfileMissing', { key: p.profileKey }), { kind: 'step', step: 'decision' });
    }
    const walk = (list, profKey, prefix, ancestors) => {
      const routes = getProfileByKey(profKey)?.routes || [];
      (list || []).forEach((a, i) => {
        const path = prefix ? `${prefix}.${i}` : String(i);
        if (a.enabled === false || (a.actionType || 'none') === 'none') return;
        const node = { kind: 'action', path };
        if (routes.length && (a.trigger || 'route') === 'route' && !routes.some(r => r.id.toLowerCase() === (a.routeId || '').toLowerCase())) {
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
            walk(a.postActions, a.targetProfileKey, path, next);
          }
        } else if (a.actionType === 'script' && !(a.script || '').trim()) {
          push('error', t('pipe.chkNoScriptAction'), node);
        }
      });
    };
    const anc = new Set();
    if (p.profileKey) anc.add(p.profileKey);
    walk(p.postActions, p.profileKey, '', anc);
    return issues;
  }

  function renderPrecheck(issues = collectPipelineIssues()) {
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
    pop.classList.toggle('hidden', !open);
  }

  function focusPipelineIssue(i) {
    const it = pState.lastIssues?.[i];
    if (!it) return;
    togglePrecheckPopover(false);
    if (pState.view !== 'canvas') setPipelineView('canvas');
    if (it.node.kind === 'action') {
      // Make sure the node is visible: open the path and leave any unrelated "entered" view.
      const segs = it.node.path.split('.');
      if (pState.canvasRoot && !it.node.path.startsWith(pState.canvasRoot + '.') && it.node.path !== pState.canvasRoot) pState.canvasRoot = '';
      for (let k = 1; k < segs.length; k++) {
        const ap = segs.slice(0, k).join('.');
        const a = getActionByPath(ap);
        if (a) { pState.canvasClosed.delete(a.id); pState.canvasOpen.add(ensureActionId(a, ap)); }
      }
      selectPipelineNode('action', it.node.path);
    } else {
      selectPipelineNode('step', it.node.step);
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

  function setPipelineView(view) {
    pState.view = view === 'outline' ? 'outline' : 'canvas';
    localStorage.setItem('ds.pipeView', pState.view);
    const studio = document.getElementById('pipeStudio');
    if (studio) studio.dataset.view = pState.view;
    if (pState.view === 'canvas') pState.centerPending = true;
    document.querySelectorAll('.pipe-view-switch .mode-btn').forEach(b => b.classList.toggle('active', b.dataset.view === pState.view));
    applyOpenStepsToDom();
    applyPipelineSelection();
  }

  function setPipelineDrawerOpen(open) {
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
    if (el.id === 'pipeContextTemplate' || el.dataset?.tplField) return el;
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
    const names = templateFieldNames(!!el.dataset?.tplField).filter(n => n.toLowerCase().startsWith(partial)).slice(0, 12);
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
      if (isCodeEditorModalOpen()) {
        const keyLow = (ev.key || '').toLowerCase();
        if ((ev.ctrlKey || ev.metaKey) && !ev.altKey && keyLow === 'f') {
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
      if (ev.target?.id === 'pipeCodeEditorTextarea' && ev.key === 'Enter' && (ev.ctrlKey || ev.metaKey)) {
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
    const exec = rec.execution;
    if (!exec) return { steps, paths, routes };
    steps.push({ kind: 'decision', title: profileDisplayName(pState.pipeline.profileKey), route: exec.routeLabel || exec.route, color: exec.routeColor || 'info' });
    routes.add(`|${(exec.route || '').toLowerCase()}`);
    const walk = (list, prefix, routeId, depth) => {
      (list || []).forEach((a, i) => {
        const path = prefix ? `${prefix}.${i}` : String(i);
        if (a.enabled === false || (a.actionType || 'none') === 'none') return;
        const matches = a.trigger === 'complete' || (a.routeId || '').toLowerCase() === (routeId || '').toLowerCase();
        if (!matches) return;
        if (a.actionType === 'profile') {
          const c = (rec.chainedResults || []).find(x => x.actionId === a.id);
          if (!c) return;
          paths.add(path);
          const r = c.execution?.route || '';
          routes.add(`${path}|${r.toLowerCase()}`);
          steps.push({ kind: 'profile', depth, path, title: profileDisplayName(a.targetProfileKey) || c.targetProfileName, route: c.execution?.routeLabel || r, color: c.execution?.routeColor || 'info' });
          walk(a.postActions, path, r, depth + 1);
        } else if (a.actionType === 'script') {
          const pr = postResultFor(a.id);
          const hit = pr && (!pr.targetRecordIds?.length || pr.targetRecordIds.includes(rec.recordId));
          if (!hit) return;
          paths.add(path);
          steps.push({ kind: 'script', depth, path, title: a.description || nodeTitleFor(a), status: pr.status });
        }
      });
    };
    walk(pState.pipeline.postActions, '', exec.route, 0);
    return { steps, paths, routes };
  }

  function renderRecordTrail() {
    const box = document.getElementById('pipeTrail');
    if (!box) return;
    const rec = pState.runResult?.records?.[pState.selectedRecordIndex];
    if (!rec?.execution) { box.classList.add('hidden'); box.innerHTML = ''; return; }
    const trail = buildRecordTrail(rec);
    const label = rec.fields?.id || rec.source || `#${rec.index}`;
    const stepHtml = trail.steps.map(s => {
      if (s.kind === 'script') {
        const cls = s.status === 'ok' ? 'badge-pass' : s.status === 'pending_approval' ? 'badge-warn' : s.status === 'skipped' ? '' : 'badge-fail';
        const st = s.status === 'pending_approval' ? t('pipe.pendingApproval') : String(s.status || '').toUpperCase();
        return `<button type="button" class="pipe-trail-step" onclick="showPipelineTrailNode('${jsAttr(esc(s.path))}')"><span class="muted small">⚙ ${esc(s.title)}</span> <span class="badge ${cls}">${esc(st)}</span></button>`;
      }
      const click = s.path ? `onclick="showPipelineTrailNode('${jsAttr(esc(s.path))}')"` : `onclick="showPipelineTrailNode('')"`;
      return `<button type="button" class="pipe-trail-step" ${click}><span class="muted small">${s.kind === 'profile' ? '↗ ' : ''}${esc(s.title)}</span> <span class="badge badge-${esc(s.color)}">${esc(s.route)}</span></button>`;
    }).join('<span class="pipe-trail-arrow">→</span>');
    box.classList.remove('hidden');
    box.innerHTML = `
      <div class="pipe-trail-head">
        <strong>${esc(t('pipe.trailTitle'))}</strong>
        <span class="mono small">${esc(String(label))}</span>
        <button type="button" class="btn btn-default btn-sm" onclick="showPipelineTrailOnCanvas()">${esc(t('pipe.trailShowOnCanvas'))}</button>
      </div>
      <div class="pipe-trail-steps">${stepHtml}${trail.steps.length <= 1 ? `<span class="muted small">${esc(t('pipe.trailNoPost'))}</span>` : ''}</div>`;
  }

  function showPipelineTrailOnCanvas() {
    const rec = pState.runResult?.records?.[pState.selectedRecordIndex];
    if (!rec) return;
    const trail = buildRecordTrail(rec);
    pState.trail = { paths: trail.paths, routes: trail.routes, label: String(rec.fields?.id || rec.source || `#${rec.index}`) };
    pState.canvasRoot = '';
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
    if (path) selectPipelineNode('action', path);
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
    const csvEsc = v => `"${String(v ?? '').replace(/"/g, '""')}"`;
    const inputCols = (run.columns || []).filter(c => !pState.hiddenColumns.has(`in:${c}`) && (c.toLowerCase() !== 'content' || run.columns.length === 1));
    const qCols = (run.questionColumns || []).filter(q => !pState.hiddenColumns.has(`q:${q.name}`));
    const headers = ['index', 'source', ...inputCols, ...qCols.map(q => q.name), 'route', 'routeLabel', 'primaryProbability', 'status', 'latencyMs'];
    const rows = [headers.map(csvEsc).join(',')];
    for (const r of run.records) {
      const vals = [
        r.index,
        csvEsc(r.source),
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

  async function exportPipelineXlsx() {
    const run = pState.runResult;
    if (!run?.records?.length) return;
    const visibleCols = (run.columns || []).filter(c => !pState.hiddenColumns.has(`in:${c}`));
    try {
      const res = await fetch('/api/pipelines/export-xlsx', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ run, visibleColumns: visibleCols })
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
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    a.click();
    URL.revokeObjectURL(url);
  }

  /* Subtabs, Accordions, Modals */
  function switchPipelineSubTab(name) {
    if (name === 'setup') return;
    if (!pState.drawerOpen) {
      pState.drawerOpen = true;
      document.getElementById('pipeDrawer')?.classList.remove('is-collapsed');
      document.getElementById('pipeDrawerToggle')?.setAttribute('aria-expanded', 'true');
    }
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
      if (p.input?.folderPath) {
        inSummary = `${t('pipe.srcFolder')}: ${p.input.folderPath}`;
        inDot = 'is-ok';
      } else if (pState.inlineFiles.length) {
        inSummary = t('pipe.stagedFiles', { n: pState.inlineFiles.length });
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
    }

    const preEnabled = !!p.preprocess?.enabled || srcType === 'script';
    const preSummary = preEnabled
      ? `${p.preprocess?.engine || 'powershell'}${p.preprocess?.contextTemplate ? ' + template' : ''}`
      : t('pipe.step2Direct');
    const preDot = preEnabled ? 'is-ok' : 'is-idle';

    const targetProf = getProfileByKey(p.profileKey);
    const decSummary = targetProf
      ? `${targetProf.name} (${(targetProf.routes || []).length} routes)`
      : (p.profileKey || '-');
    const decDot = p.profileKey ? 'is-ok' : 'is-warn';

    let activeCount = 0;
    let mismatchCount = 0;
    const countTree = (actions, profKey) => {
      const profRoutes = getProfileByKey(profKey)?.routes || [];
      const routeIdsLower = new Set(profRoutes.map(r => r.id.toLowerCase()));
      for (const a of actions || []) {
        if (a.enabled !== false && a.actionType !== 'none') activeCount++;
        if (profRoutes.length && (a.trigger || 'route') === 'route' && !routeIdsLower.has((a.routeId || '').toLowerCase())) {
          mismatchCount++;
        }
        if (a.actionType === 'profile' && a.targetProfileKey && a.postActions?.length) {
          countTree(a.postActions, a.targetProfileKey);
        }
      }
    };
    countTree(p.postActions || [], p.profileKey);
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
      return { fields: inferred, source: inferred.length ? 'inferred' : 'unknown' };
    }

    ['source', 'fileName', 'sizeBytes', 'content'].forEach(pushInf);
    return { fields: inferred, source: 'direct' };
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
      `<button type="button" class="pipe-field-chip ${cls || ''}" data-var-tip="1" data-var-field="${esc(fieldKey || '')}" data-var-token="${esc(token)}" data-var-desc="${esc(tip || token)}" data-var-engine="${esc(engine)}" data-var-mode="${esc(mode)}" data-var-path="${esc(safePath)}" onclick="insertPostScriptVar('${jsAttr(safePath)}', '${esc(token).replace(/'/g, "\\'")}')">${esc(label)}</button>`;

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
          { label: '/csv', insert: `import csv\nwith open(r"C:\\temp\\decision-output.csv", "w", newline="", encoding="utf-8-sig") as f:\n    cols = ${JSON.stringify(cols)}\n    w = csv.DictWriter(f, fieldnames=cols, extrasaction="ignore")\n    w.writeheader()\n    w.writerows(Records)\nprint(f"Exported {len(Records)} records")`, desc: t('pipe.snipCsv'), tag: 'snippet' },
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
        { label: '/csv', insert: `$Records |\n  Select-Object ${uniqueCols.join(', ')} |\n  Export-Csv -Path "C:\\temp\\decision-output.csv" -NoTypeInformation -Encoding UTF8\nWrite-Output "Exported $($Records.Count) records"`, desc: t('pipe.snipCsv'), tag: 'snippet' },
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
      if (typeof showToast === 'function') showToast(t('common.copied') || 'Copied');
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
        else base += /^[A-Za-z_]\w*$/.test(seg) ? `.${seg}` : `.'${String(seg).replace(/'/g, "''")}'`;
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
        expr += /^[A-Za-z_]\w*$/.test(seg) ? `.${seg}` : `.'${String(seg).replace(/'/g, "''")}'`;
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
    out._route = rec?.execution?.route ?? (fallbackRouteId || 'approve');
    out._routeLabel = rec?.execution?.routeLabel ?? out._route;
    out._primaryProbability = rec?.execution?.primaryProbability ?? 0.85;
    out._answers = rec?.execution?.answers ?? [];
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
        out[f] = 'C:\\data';
      } else if (low.includes('path')) {
        out[f] = 'C:\\data\\input\\sample.txt';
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
    const depth = pathDepth(actionPath || '');
    const runRecs = Array.isArray(pState.runResult?.records) ? pState.runResult.records : [];
    if (runRecs.length > 0) {
      let filtered = runRecs;
      let isFiltered = false;
      if (act && act.trigger === 'route' && act.routeId) {
        const parentPath = String(actionPath || '').includes('.') ? String(actionPath).split('.').slice(0, -1).join('.') : '';
        const parentAct = parentPath ? getActionByPath(parentPath) : null;
        const matched = runRecs.filter(r => {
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
    if (prevRecs.length > 0) {
      return {
        payloads: prevRecs.map(r => recordToScriptPayload(r, act?.routeId || '', depth > 0)),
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
    const folder = inp.folderPath || 'C:\\data\\input';
    const staged = Array.isArray(pState.browserFiles) ? pState.browserFiles : [];
    const prevRecs = Array.isArray(pState.previewResult?.records) ? pState.previewResult.records : [];
    const files = staged.length
      ? staged.slice(0, 5).map(f => f.relativePath || f.name)
      : prevRecs.length
        ? prevRecs.slice(0, 5).map(r => r.fields?.path || r.source || 'file.txt')
        : [`${folder.replace(/[\\\/]+$/, '')}\\sample-001.txt`, `${folder.replace(/[\\\/]+$/, '')}\\sample-002.txt`];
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
      if (typeof showToast === 'function') showToast(t('common.copied') || 'Copied');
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
      if (typeof showToast === 'function') showToast(t('common.copied') || 'Copied');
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
          <button type="button" class="icon-btn pipe-test-close" onclick="closeCodeEditorTestResult()">✕</button>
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
        <button type="button" class="icon-btn pipe-test-close" onclick="closeCodeEditorTestResult()">✕</button>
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
          timeoutSec: 30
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
          + `<button type="button" class="btn btn-primary btn-sm pipe-dep-install" ${busy ? 'disabled' : ''} onclick="installCodeEditorDependency('${jsAttr(dep.name || '')}')">${esc(installing ? t('pipe.depsInstalling') : t('pipe.depsInstall'))}</button></span>`;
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
            { token: 'output_records = []', tip: t('pipe.varDescPyOutput') }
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
            ${vars.map(v => `<button type="button" class="pipe-field-chip" data-var-tip="1" data-var-field="__pre__" data-var-token="${esc(v.token)}" data-var-desc="${esc(v.tip)}" data-var-engine="${esc(engine)}" onclick="insertCodeEditorToken('${esc(v.token).replace(/'/g, "\\'")}')">${esc(v.token)}</button>`).join('')}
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
        `<button type="button" class="pipe-field-chip ${cls || ''}" data-var-tip="1" data-var-field="${esc(fieldKey || '')}" data-var-token="${esc(token)}" data-var-desc="${esc(tip || token)}" data-var-engine="${esc(engine)}" data-var-mode="${esc(mode)}" data-var-path="${esc(m.actionPath)}" onclick="insertCodeEditorToken('${esc(token).replace(/'/g, "\\'")}')">${esc(label)}</button>`;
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

    const isChain = m.kind === 'post-template';
    const names = templateFieldNames(isChain);
    box.innerHTML = names.length ? `
      <div class="pipe-var-bar">
        <div class="pipe-var-row">
          <span class="pipe-var-label">${esc(t('pipe.varInsertLabel'))}</span>
          ${names.map(f => `<button type="button" class="pipe-field-chip" onclick="insertCodeEditorToken('{{${esc(f).replace(/'/g, "\\'")}}}')">{{${esc(f)}}}</button>`).join('')}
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
    toolbarEl?.classList.toggle('hidden', kind === 'post-template');

    ta.dataset.modalEditorKind = kind;
    if (kind === 'post-template') ta.dataset.tplField = '1';
    else delete ta.dataset.tplField;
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
      depth = String(actionPath).split('.').length - 1;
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

    const psBatchEx = `$Records |\n  Select-Object ${colsUnique.join(', ')} |\n  Export-Csv -Path "C:\\temp\\decision-output.csv" -NoTypeInformation -Encoding UTF8\nWrite-Output "Exported $($Records.Count) records"`;
    const psItemEx = `Write-Output "$($Record.${firstField}) -> $($Record.${depth > 0 ? '_chainedRouteLabel' : '_routeLabel'}) ($($Record._primaryProbability))"`;
    const pyBatchEx = `import csv\ncols = ${JSON.stringify(colsUnique)}\nwith open(r"C:\\temp\\decision-output.csv", "w", newline="", encoding="utf-8-sig") as f:\n    w = csv.DictWriter(f, fieldnames=cols, extrasaction="ignore")\n    w.writeheader()\n    w.writerows(Records)\nprint(f"Exported {len(Records)} records")`;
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

  function openPipelineAiModal() {
    syncPipelineFromForm();
    const key = pState.currentKey || pState.pipeline.id || 'my-pipeline';
    const profKey = pState.pipeline.profileKey || state?.selectedKey || '<profileKey>';
    const promptEl = document.getElementById('pipeAiPromptPre');
    if (promptEl) {
      promptEl.textContent = [
        `Using the Decision Studio MCP server (decision-studio), design and save a preprocessing script + pipeline "${key}" targeting profile "${profKey}".`,
        `1. Inspect my sample files/schema and write a PowerShell (or Python) script that outputs PSCustomObject records with clean fields.`,
        `2. Call get_authoring_guide to review pipelineSchema and preprocessConventions.`,
        `3. Call save_decision_pipeline(pipelineKey="${key}", pipeline={...}) with contextTemplate using {{field}} placeholders.`,
        `4. Test with run_decision_pipeline(pipelineKey="${key}", dryRun=true) and report the extracted record count.`
      ].join('\n');
    }

    openModalById('pipelineAiModal');
  }

  function openPipelineScheduleModal() {
    syncPipelineFromForm();
    const key = pState.currentKey || pState.pipeline.id || 'my-pipeline';
    const cliCmd = state?.meta?.cliCommand || 'dotnet run --project src\\Decision.Cli --';
    const schedEl = document.getElementById('pipeCliSnippetPre');
    if (schedEl) {
      schedEl.textContent = [
        `# Run pipeline from CLI / PowerShell`,
        `${cliCmd} pipeline-run "${key}" --mode ${pState.pipeline.schedule?.mode || 'mock'} --output ".\\out\\${key}.xlsx"`,
        ``,
        `# Register Windows Task Scheduler job (daily 09:00)`,
        `${cliCmd} pipeline-schedule "${key}" --mode ${pState.pipeline.schedule?.mode || 'mock'}`
      ].join('\n');
    }
    openModalById('pipelineScheduleModal');
  }

  /* Header button shows whether the schedule is on, so it is visible without opening the dialog. */
  function updateScheduleButton() {
    const label = document.getElementById('pipelineScheduleLabel');
    const btn = document.getElementById('pipelineScheduleBtn');
    if (!label) return;
    const sch = pState.pipeline?.schedule || {};
    label.textContent = sch.enabled
      ? t('pipe.schedBtnOn', { n: sch.intervalMinutes || 60, mode: sch.mode || 'mock' })
      : t('pipe.schedBtnOff');
    btn?.classList.toggle('is-on', !!sch.enabled);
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
    renderPipelineResultsTable,
    selectPipelineRecord,
    openPipelineRecordDetail,
    switchPipelineSubTab
  };

  // Bridge for chat.js: reads current pipeline draft and applies AI proposals as unsaved edits.
  function formatPipelineSelection(sel) {
    if (!sel) return '';
    if (sel.kind === 'step') return `step:${sel.step || 'decision'}`;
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

  window.chatPipelineBridge = {
    getContext() {
      if (!pState.initialized) {
        return { pipelineKey: pState.currentKey || '', dirty: false, pipeline: null, selection: '' };
      }
      syncPipelineFromForm();
      return {
        pipelineKey: pState.currentKey || '',
        dirty: isPipelineDirty(),
        pipeline: cloneJson(pState.pipeline),
        selection: formatPipelineSelection(pState.sel),
        scriptDependencies: scriptDependenciesForChat()
      };
    },
    exists(key) {
      return !!pState.pipelines.find(d => d.pipelineKey === key);
    },
    getCurrentPipeline() {
      if (!pState.initialized) return null;
      syncPipelineFromForm();
      return cloneJson(pState.pipeline);
    },
    applyProposal(pipelineKey, proposedPipeline, isNew) {
      const blank = createBlankPipeline();
      const next = cloneJson(proposedPipeline || {});
      const cleanKey = String(pipelineKey || next.id || 'new-pipeline').trim().replace(/\\/g, '/').replace(/^\/+|\/+$/g, '');
      next.id = next.id || cleanKey.split('/').pop();
      next.name = next.name ?? '';
      next.description = next.description ?? '';
      next.profileKey = next.profileKey ?? blank.profileKey;
      next.input = Object.assign({}, blank.input, next.input || {});
      next.preprocess = Object.assign({}, blank.preprocess, next.preprocess || {});
      next.postActions = Array.isArray(next.postActions) ? next.postActions : [];
      next.tableConfig = Object.assign({}, blank.tableConfig, next.tableConfig || {});
      next.schedule = Object.assign({}, blank.schedule, next.schedule || {});

      withFormSyncSuspended(() => {
        pState.currentKey = cleanKey;
        pState.pipeline = next;
        pState.hiddenColumns = new Set(next.tableConfig.hiddenColumns || []);
        if (isNew) {
          pState.savedSnapshot = '';
        }
        renderPipelineSelect();
        renderPipelineForm();
      });
      applyPipelineSelection();
      updatePipelineDirtyUi();
      // A new pipeline starts its own history, as a new draft does: undoing into the previous pipeline's
      // content under the new key would mix the two.
      if (isNew) resetPipelineHistory();
      ensurePipelineProfilesLoaded();
      window.renderChatContext?.();
    }
  };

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
    enterPipelineCanvas,
    onPipelineMinimapClick,
    onPipelineCanvasDragStart,
    onPipelineCanvasDragEnd,
    onPipelineCanvasDragOver,
    onPipelineCanvasDrop,
    togglePrecheckPopover,
    focusPipelineIssue,
    setPipelineView,
    togglePipelineDrawer,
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
    renderPipelineTree,
    newPipelineFromSidebar,
    togglePipelineFolder,
    collectPipelineFolderPaths,
    submitPipelineFolderChange,
    deletePipelineFolder,
    submitPipelineTransfer,
    confirmDeletePipelineKey,
    setPipelineRunScope,
    openPipelineScheduleModal,
    openPendingApprovals,
    openPipelineProfile,
    pipelinesUsingProfile,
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
    togglePipelineStep,
    toggleAllPipelineSteps,
    focusPipelineStep,
    onPipelineProfileSelectChanged,
    runConfiguredPostActionNow,
    executeConfirmedScriptAction,
    approvePendingPostAction,
    openBulkApproveModal,
    toggleBulkApproveAll,
    updateBulkApproveSummary,
    executeBulkApprove,
    exportPipelineCsv,
    exportPipelineXlsx,
    exportPipelineJson,
    openPipelineAiModal,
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
      renderPipelineRunsSelects();
      renderPreprocessVarChips();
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
      applyRunScopeUi();
    }
  });

})();
