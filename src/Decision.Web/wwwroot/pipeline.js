/* Decision Studio — Pipeline Workspace */
(function () {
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
    expandedPostActions: new Set()
  };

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
      schedule: { enabled: false, intervalMinutes: 60, mode: 'mock', allowAutoScripts: false }
    };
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
    renderPipelineFlowDiagram();
  }

  async function loadPipelinesList() {
    try {
      pState.pipelines = await api('/api/pipelines');
    } catch {
      pState.pipelines = [];
    }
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

  async function newPipelineFromSidebar() {
    if (state?.view !== 'pipeline' && typeof navigateTo === 'function') await navigateTo('pipeline');
    if (!(await confirmLeavePipeline())) return;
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

  function renderPipelineTree() {
    const el = document.getElementById('pipelineTree');
    if (!el) return;
    const filter = (document.getElementById('treeFilterInput')?.value || '').trim().toLowerCase();
    const onView = state?.view === 'pipeline';
    const items = pState.pipelines.filter(doc => !filter
      || (doc.pipeline?.name || '').toLowerCase().includes(filter)
      || doc.pipelineKey.toLowerCase().includes(filter));
    let html = '';
    if (pState.initialized && !pState.currentKey) {
      html += `<div class="tree-item ${onView ? 'selected' : ''}" role="treeitem" style="padding-left:8px;">
          <span class="tree-icon" aria-hidden="true">${PIPELINE_TREE_ICON}</span>
          <span class="tree-label">${esc(pState.pipeline.name || t('pipe.draftOption'))}</span>
          <span class="tree-meta">${esc(t('pipe.draftBadge'))}</span>
        </div>`;
    }
    html += items.map(doc => {
      const selected = onView && doc.pipelineKey === pState.currentKey;
      const key = esc(doc.pipelineKey);
      const name = doc.pipeline?.name || doc.pipelineKey;
      return `<div class="tree-item ${selected ? 'selected' : ''}" role="treeitem" style="padding-left:8px;" onclick="navigateTo('pipeline', '${key}')">
          <span class="tree-icon" aria-hidden="true">${PIPELINE_TREE_ICON}</span>
          <span class="tree-label" title="${esc(name)}&#10;${key}">${esc(name)}</span>
        </div>`;
    }).join('');
    el.innerHTML = html || `<div class="muted small" style="padding:14px;">${esc(t(filter ? 'tree.noMatch' : 'pipe.noneYet'))}</div>`;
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
      const doc = await api(`/api/profiles/${encodeURI(key)}`);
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
    pState.currentKey = '';
    pState.pipeline = createBlankPipeline();
    pState.previewResult = null;
    pState.runResult = null;
    pState.selectedRecordIds.clear();
    pState.hiddenColumns = new Set();
    pState.openSteps = new Set(['input', 'decision', 'post']);
    pState.expandedPostActions.clear();
    applyOpenStepsToDom();
    switchPipelineSubTab('setup');
    renderPipelineSelect();
    renderPipelineForm();
    renderPreviewTable();
    renderPipelineResultsTable();
    renderPostResults();
    renderPipelineLogs();
    renderPipelineFlowDiagram();
    markPipelineClean();
    ensurePipelineProfilesLoaded();
    document.getElementById('pipelineMetaMenu')?.setAttribute('open', '');
  }

  function loadPipelineIntoForm(doc) {
    pState.currentKey = doc.pipelineKey;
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
    applyOpenStepsToDom();
    switchPipelineSubTab('setup');
    document.getElementById('pipelineMetaMenu')?.removeAttribute('open');
    renderPipelineSelect();
    renderPipelineForm();
    renderPreviewTable();
    renderPipelineResultsTable();
    renderPostResults();
    renderPipelineLogs();
    renderPipelineFlowDiagram();
    markPipelineClean();
    ensurePipelineProfilesLoaded();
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
      saveBtn.classList.toggle('btn-primary', dirty);
      saveBtn.classList.toggle('btn-default', !dirty);
    }
  }
  function markPipelineClean() {
    pState.savedSnapshot = pipelineSnapshot();
    updatePipelineDirtyUi();
  }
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

    refreshProfileSelects();
    renderPipelineRunsSelects();
    renderPostActionsEditor();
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

    updateProfileSummaryLabel();
    updateStepperBadges();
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
  }

  function insertTemplateField(fieldName) {
    const ta = document.getElementById('pipeContextTemplate');
    if (!ta) return;
    const token = `{{${fieldName}}}`;
    const start = ta.selectionStart ?? ta.value.length;
    const end = ta.selectionEnd ?? ta.value.length;
    ta.value = ta.value.slice(0, start) + token + ta.value.slice(end);
    ta.focus();
    ta.setSelectionRange(start + token.length, start + token.length);
    syncPipelineFromForm();
  }

  function renderDetectedFieldChips(columns) {
    const box = document.getElementById('pipeFieldChips');
    if (!box) return;
    const cols = [...(columns || []), '_source'];
    box.innerHTML = cols.map(c =>
      `<button type="button" class="pipe-field-chip" onclick="insertTemplateField('${esc(c)}')">{{${esc(c)}}}</button>`
    ).join('');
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
      renderPipelineSelect();
      renderPipelineForm();
      markPipelineClean();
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
  }

  /* Preprocess & Run */
  async function runPipelinePreprocessOnly() {
    syncPipelineFromForm();
    const btn = document.getElementById('pipelinePreprocessBtn');
    setBusy(btn, true);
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
    }
  }

  async function runFullPipeline() {
    syncPipelineFromForm();
    const btn = document.getElementById('pipelineRunBtn');
    const stepBtn = document.getElementById('pipelineStepRunBtn');
    const cancelBtn = document.getElementById('pipelineCancelBtn');
    setBusy(btn, true);
    setBusy(stepBtn, true);
    cancelBtn?.classList.remove('hidden');
    pState.abortController = new AbortController();

    const useProfileDraft = state?.doc && state.doc.profileKey === pState.pipeline.profileKey ? state.doc.profile : null;
    const autoPost = !!document.getElementById('pipeAutoPostActions')?.checked;

    try {
      const res = await api('/api/pipelines/run', {
        method: 'POST',
        signal: pState.abortController.signal,
        body: JSON.stringify({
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
        })
      });

      pState.runResult = res;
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
      setBusy(stepBtn, false);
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
  function renderPipelineResultsTable() {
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
      return `<button type="button" class="pipe-route-chip-btn" onclick="filterByRouteBadge('${esc(rid)}')"><span class="badge badge-${esc(col)}">${esc(rid)}: ${cnt}</span></button>`;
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
      <th>${esc(t('pipe.colSource'))}</th>
      ${visibleInputCols.map(c => `<th>${esc(c)}</th>`).join('')}
      ${visibleQCols.map(q => `<th>${esc(q.name)}</th>`).join('')}
      <th>${esc(t('pipe.colRoute'))}</th>
      ${showChained ? `<th>${esc(t('pipe.colChained'))}</th>` : ''}
      <th>${esc(t('pipe.colStatus'))}</th>
      <th style="width:136px;">${esc(t('tests.colActions'))}</th>
    </tr>`;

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

      return `<tr class="batch-row-clickable ${selected}" onclick="selectPipelineRecord(${idx})">
        <td onclick="event.stopPropagation()"><input type="checkbox" ${checked ? 'checked' : ''} onchange="toggleSelectPipelineRecord('${esc(r.recordId)}', this.checked)" /></td>
        <td class="mono">${r.index}</td>
        <td class="mono" title="${esc(r.source)}">${esc(r.source)}</td>
        ${visibleInputCols.map(c => `<td title="${esc(formatFieldVal(r.fields, c))}">${esc(formatFieldVal(r.fields, c))}</td>`).join('')}
        ${visibleQCols.map(q => `<td class="mono">${esc(formatQuestionCell(exec, q.name))}</td>`).join('')}
        <td>${routeHtml}</td>
        ${showChained ? `<td>${chainedHtml || '-'}</td>` : ''}
        <td><span class="badge ${statusBadge}">${esc(r.status.toUpperCase())}</span></td>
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
      return `<label class="checkbox-inline"><input type="checkbox" ${on ? 'checked' : ''} onchange="toggleColumnVisibility('${esc(id)}', this.checked)" /><span>${esc(label)}</span></label>`;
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
  }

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

  function addPipelinePostActionForRoute(trigger = 'route', routeId = '', parentPath = '') {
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
      actionType: 'script',
      executionMode: 'batch',
      enabled: true,
      requireConfirmation: true,
      targetProfileKey: '',
      contextTemplate: '',
      scriptEngine: 'powershell',
      script: '$Records | Export-Csv -Path "decision-output.csv" -NoTypeInformation -Encoding UTF8\nWrite-Output "Exported $($Records.Count) records"',
      timeoutSec: 60,
      description: '',
      postActions: []
    });
    pState.openSteps.add('post');
    applyOpenStepsToDom();
    pState.expandedPostActions.add(newId);
    renderPostActionsEditor();
    renderPipelineFlowDiagram();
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
    renderPostActionsEditor();
    renderPipelineFlowDiagram();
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

  function renderPostActionCardHtml(act, actionPath, routes, profiles, isUnmatched, depth, ancestorProfileKeys) {
    const aid = ensureActionId(act, actionPath);
    const expanded = pState.expandedPostActions.has(aid) || isUnmatched;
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
    if (actType === 'profile') {
      typeIcon = '↗';
      const targetProfMeta = profiles.find(p => p.key === act.targetProfileKey);
      const chainedProf = act.targetProfileKey ? getProfileByKey(act.targetProfileKey) : null;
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
    if (expanded && actType === 'profile') {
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
      <div class="pipe-post-card ${expanded ? '' : 'is-collapsed'} ${enabled ? '' : 'is-disabled'} ${isUnmatched ? 'has-warning' : ''}" data-post-path="${safePath}">
        <div class="pipe-post-head">
          <label class="pipe-post-enable" title="Enabled" onclick="event.stopPropagation()">
            <input type="checkbox" ${enabled ? 'checked' : ''} onchange="updatePostActionField('${safePath}', 'enabled', this.checked)" />
          </label>
          <button type="button" class="pipe-post-summary-btn" onclick="togglePostActionCard('${esc(aid)}')">
            <span class="pipe-post-branch" aria-hidden="true">↳</span>
            <span class="pipe-post-type-pill">${esc(typeIcon)} ${esc(typeLabel)}</span>
            ${nestedBadgeHtml}
            ${act.description ? `<span class="pipe-post-desc">${esc(act.description)}</span>` : ''}
            ${!enabled ? `<span class="pipe-opt-badge">${esc(t('pipe.disabledBadge'))}</span>` : ''}
            ${chainedPreviewHtml}
          </button>
          <div class="panel-head-actions">
            <button class="btn btn-default btn-sm" type="button" onclick="togglePostActionCard('${esc(aid)}')">${esc(t(expanded ? 'pipe.closeAction' : 'pipe.editAction'))}</button>
            <button class="btn btn-default btn-sm" type="button" ${hasRunResults ? '' : 'disabled'} title="${esc(hasRunResults ? t('pipe.postRunNow') : t('pipe.runNowNeedResults'))}" onclick="runConfiguredPostActionNow('${safePath}')">${esc(t('pipe.postRunNow'))}</button>
            <button class="icon-btn" type="button" onclick="removePipelinePostAction('${safePath}')" title="${esc(t('common.delete'))}">✕</button>
          </div>
        </div>
        ${expanded ? `
          <div class="pipe-post-body">
            ${isUnmatched ? `<div class="pipe-post-warn">⚠ ${esc(t('pipe.routeMismatchWarn', { route: act.routeId || '(empty)' }))}</div>` : ''}
            <div class="pipe-post-form-grid">
              <label class="field">
                <span>${esc(t('pipe.triggerLabel'))}</span>
                <select class="input input-sm" data-act-field="trigger" onchange="updatePostActionField('${safePath}', 'trigger', this.value)">
                  <option value="route" ${isRoute ? 'selected' : ''}>${esc(t('pipe.triggerRoute'))}</option>
                  <option value="complete" ${!isRoute ? 'selected' : ''}>${esc(t('pipe.triggerComplete'))}</option>
                </select>
              </label>
              ${isRoute ? `
                <label class="field">
                  <span>${esc(t('pipe.routeLabel'))}</span>
                  ${routes.length
                    ? `<select class="input input-sm mono" data-act-field="routeId" onchange="updatePostActionField('${safePath}', 'routeId', this.value)"><option value="">(select)</option>${routeOptions}</select>`
                    : `<input class="input input-sm mono" value="${esc(act.routeId || '')}" placeholder="routeId" oninput="updatePostActionField('${safePath}', 'routeId', this.value)" />`}
                </label>
              ` : `<div class="field"><span>${esc(t('pipe.routeLabel'))}</span><div class="pipe-static-val muted small">${esc(t('pipe.triggerComplete'))}</div></div>`}
              <label class="field">
                <span>${esc(t('pipe.actionTypeLabel'))}</span>
                <select class="input input-sm" data-act-field="actionType" onchange="updatePostActionField('${safePath}', 'actionType', this.value)">
                  <option value="none" ${actType === 'none' ? 'selected' : ''}>${esc(t('pipe.actNone'))}</option>
                  <option value="profile" ${actType === 'profile' ? 'selected' : ''}>${esc(t('pipe.actProfile'))}</option>
                  <option value="script" ${actType === 'script' ? 'selected' : ''}>${esc(t('pipe.actScript'))}</option>
                </select>
              </label>
            </div>
            <label class="field">
              <span>${esc(t('pipe.descLabel'))}</span>
              <input class="input input-sm" value="${esc(act.description || '')}" placeholder="${esc(t('pipe.postDescPh'))}" oninput="updatePostActionField('${safePath}', 'description', this.value)" />
            </label>
            ${actType === 'profile' ? `
              <div class="form-grid-2">
                <label class="field">
                  <span>${esc(t('pipe.targetProfile'))}</span>
                  <select class="input input-sm mono" data-act-field="targetProfileKey" onchange="updatePostActionField('${safePath}', 'targetProfileKey', this.value)">
                    <option value="">(select)</option>${profileOptions}
                  </select>
                </label>
                <label class="field">
                  <span>${esc(t('pipe.chainTemplate'))}</span>
                  <input class="input input-sm mono" value="${esc(act.contextTemplate || '')}" placeholder="{{name}} / {{_prevRoute}}" oninput="updatePostActionField('${safePath}', 'contextTemplate', this.value)" />
                </label>
              </div>
              ${nestedHtml}
            ` : ''}
            ${actType === 'script' ? `
              <div class="pipe-post-detail">
                <div class="pipe-inline-toolbar">
                  <select class="input-sm mono" data-act-field="scriptEngine" aria-label="${esc(t('pipe.engineLabel'))}" onchange="updatePostActionField('${safePath}', 'scriptEngine', this.value)">
                    <option value="powershell" ${act.scriptEngine !== 'python' && act.scriptEngine !== 'pwsh' ? 'selected' : ''}>PowerShell</option>
                    <option value="pwsh" ${act.scriptEngine === 'pwsh' ? 'selected' : ''}>PowerShell 7 (pwsh)</option>
                    <option value="python" ${act.scriptEngine === 'python' ? 'selected' : ''}>Python</option>
                  </select>
                  <select class="input-sm" data-act-field="executionMode" aria-label="${esc(t('pipe.execMode'))}" onchange="updatePostActionField('${safePath}', 'executionMode', this.value)">
                    <option value="batch" ${act.executionMode !== 'per-item' ? 'selected' : ''}>${esc(t('pipe.modeBatch'))}</option>
                    <option value="per-item" ${act.executionMode === 'per-item' ? 'selected' : ''}>${esc(t('pipe.modePerItem'))}</option>
                  </select>
                  <label class="checkbox-inline">
                    <input type="checkbox" ${act.requireConfirmation !== false ? 'checked' : ''} onchange="updatePostActionField('${safePath}', 'requireConfirmation', this.checked)" />
                    <span>${esc(t('pipe.confirmBeforeRun'))}</span>
                  </label>
                  <button class="btn btn-default btn-sm" type="button" onclick="pickScriptFile('post', '${safePath}')">${esc(t('pipe.loadScriptFile'))}</button>
                </div>
                <div class="muted small">${esc(t('pipe.scriptVarHint'))}</div>
                <textarea class="code-textarea pipe-script-textarea" rows="4" spellcheck="false" oninput="updatePostActionField('${safePath}', 'script', this.value)">${esc(act.script || '')}</textarea>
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
              <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('route', '${esc(r.id)}', '${safeParentPath}')">${esc(t('pipe.addForRoute'))}</button>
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
            <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('route', '', '${safeParentPath}')">${esc(t('pipe.addForRoute'))}</button>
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
          <button class="btn btn-default btn-sm" type="button" onclick="addPipelinePostActionForRoute('complete', '', '${safeParentPath}')">${esc(t('pipe.addForRoute'))}</button>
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
    if (!list) return;
    const actions = pState.pipeline.postActions || [];
    const ancestors = new Set();
    if (pState.pipeline.profileKey) ancestors.add(pState.pipeline.profileKey);

    list.innerHTML = renderRouteLanesHtml(actions, pState.pipeline.profileKey, '', 0, ancestors);
    syncPostActionSelects(list, actions, '');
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
    renderPipelineFlowDiagram();
    updateStepperBadges();
    updatePipelineDirtyUi();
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

  async function executePostActionDirect(action, targetRecords, parentActionId = null) {
    try {
      const res = await api('/api/pipelines/post-action', {
        method: 'POST',
        body: JSON.stringify({
          action,
          records: targetRecords,
          mode: state?.mode || 'mock',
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
      showToast(t('pipe.toastPostOk', { id: action.id, status: res.actionResult.status }));
    } catch (e) {
      showToast(e.message, true);
    }
  }

  function renderPostResults() {
    const list = document.getElementById('pipePostResultsList');
    const countEl = document.getElementById('pipePostCount');
    const results = pState.runResult?.postActionResults || [];
    if (countEl) countEl.textContent = String(results.length);
    if (!list) return;

    if (!results.length) {
      list.innerHTML = `<div class="muted small" style="padding:18px 0;">${esc(t('pipe.postResultsEmpty'))}</div>`;
      return;
    }

    list.innerHTML = results.map((pr, idx) => {
      const badgeCls = pr.status === 'ok' ? 'badge-pass' : pr.status === 'pending_approval' ? 'badge-warn' : pr.status === 'skipped' ? '' : 'badge-fail';
      const statusTxt = pr.status === 'pending_approval' ? t('pipe.pendingApproval') : pr.status.toUpperCase();
      return `
        <div class="pipe-post-result-card">
          <div class="pipe-post-result-head">
            <div>
              <strong>${esc(pr.description || pr.actionId)}</strong>
              <span class="muted small mono">(${esc(pr.trigger)}${pr.routeId ? `=${esc(pr.routeId)}` : ''} → ${esc(pr.actionType)}) · ${pr.targetRecordCount} record(s)</span>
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
        </div>
      `;
    }).join('');
  }

  function approvePendingPostAction(idx) {
    const pr = pState.runResult?.postActionResults?.[idx];
    if (!pr) return;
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
    openScriptConfirmModal(action, targets, found?.parent?.id || null);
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
    const svg = document.getElementById('pipelineFlowSvg');
    const summaryEl = document.getElementById('pipelineFlowSummary');
    if (!svg) return;

    const p = pState.pipeline;
    const preCount = pState.runResult?.totalRecords ?? pState.previewResult?.recordCount ?? null;
    const routeCounts = pState.runResult?.routeCounts || {};
    const targetProf = getProfileByKey(p.profileKey);
    const routes = targetProf?.routes || [];
    const actions = (p.postActions || []).filter(a => a.enabled !== false && a.actionType !== 'none');
    const completeActions = actions.filter(a => a.trigger === 'complete');

    if (summaryEl) {
      summaryEl.textContent = preCount != null ? t('pipe.flowRecords', { n: preCount }) : '';
    }

    const routeRows = routes.length
      ? routes.map(r => ({ id: r.id, label: r.label || r.id, color: r.color || 'info', count: routeCounts[r.id] }))
      : Object.entries(routeCounts).map(([id, count]) => ({ id, label: id, color: 'info', count }));
    const hasNested = actions.some(a =>
      a.actionType === 'profile'
      && (a.postActions || []).some(c => c.enabled !== false && c.actionType !== 'none'));
    const totalRows = Math.max(1, routeRows.length + (completeActions.length ? 1 : 0));
    const rowPitch = 58;
    const height = Math.max(210, 32 + totalRows * rowPitch);
    const svgWidth = hasNested ? 1360 : 1120;
    svg.setAttribute('viewBox', `0 0 ${svgWidth} ${height}`);

    const midY = height / 2;
    const colorMap = {
      danger: 'var(--danger-fg)',
      warn: 'var(--warn-fg)',
      success: 'var(--success-fg)',
      info: 'var(--accent-fg)',
      purple: 'var(--purple-fg)'
    };

    const clips = [];
    let clipIdx = 0;
    const nodeBox = (x, y, w, h, title, sub, stroke, onClickExpr, tooltipText) => {
      const cid = `pfn-clip-${clipIdx++}`;
      clips.push(`<clipPath id="${cid}"><rect x="${x + 8}" y="${y}" width="${w - 16}" height="${h}" /></clipPath>`);
      const fitMax = w - 24;
      const hasSub = Boolean(sub);
      const titleY = hasSub ? (h >= 54 ? y + 23 : y + 20) : (y + h / 2 + 4.5);
      const subY = h >= 54 ? y + 41 : y + 37;
      return `
      <g class="pipe-flow-node" tabindex="0" role="button" onclick="${onClickExpr}" onkeydown="if(event.key==='Enter'||event.key===' '){event.preventDefault();${onClickExpr}}">
        <title>${esc(tooltipText || title)}</title>
        <rect class="pipe-flow-rect" x="${x}" y="${y}" width="${w}" height="${h}" rx="10" fill="var(--bg-inset)" stroke="${stroke}" stroke-width="1.5"/>
        <g clip-path="url(#${cid})">
          <text x="${x + 12}" y="${titleY}" data-fit="${fitMax}" fill="var(--fg-default)" font-size="12.5" font-weight="600">${esc(title)}</text>
          ${hasSub ? `<text x="${x + 12}" y="${subY}" data-fit="${fitMax}" fill="var(--fg-muted)" font-size="11">${esc(sub)}</text>` : ''}
        </g>
      </g>`;
    };

    const line = (x1, y1, x2, y2, stroke = 'var(--border-strong)', dashed = false) =>
      `<path d="M${x1},${y1} C${(x1 + x2) / 2},${y1} ${(x1 + x2) / 2},${y2} ${x2},${y2}" fill="none" stroke="${stroke}" stroke-width="1.6" ${dashed ? 'stroke-dasharray="4 3"' : ''}/>`;

    const srcType = p.input?.sourceType || 'folder';
    const srcDisplayMap = {
      folder: t('pipe.srcFolder'),
      files: t('pipe.srcFiles'),
      script: t('pipe.srcScript'),
      'previous-run': t('pipe.srcPrev')
    };
    const srcDisplayLabel = srcDisplayMap[srcType] || srcType;
    const hasInput = !!(p.input?.folderPath || p.input?.filePaths?.length || pState.inlineFiles.length || p.input?.previousRunId || srcType === 'script');
    const inputSub = srcType === 'folder'
      ? (p.input?.folderPath ? (p.input.folderPath.split(/[\\/]/).filter(Boolean).pop() || p.input.folderPath) : (pState.inlineFiles.length ? t('pipe.stagedFiles', { n: pState.inlineFiles.length }) : t('pipe.folderMissing')))
      : srcDisplayLabel;
    const inputStroke = hasInput ? 'var(--border-strong)' : 'var(--warn-fg)';

    const recSub = preCount != null ? t('pipe.flowRecords', { n: preCount }) : 'Ready';
    const preOn = !!p.preprocess?.enabled || srcType === 'script';
    const preSub = preOn
      ? `${p.preprocess?.engine || 'powershell'} · ${recSub}`
      : t('pipe.step2Direct');
    const profTitle = targetProf?.name || (p.profileKey ? p.profileKey.split('/').pop() : '(no profile)');
    const profSub = p.profileKey || '-';

    let parts = [
      line(176, midY, 212, midY),
      line(376, midY, 412, midY),
      nodeBox(16, midY - 28, 160, 56, `1. ${t('pipe.step1')} (${srcDisplayLabel})`, inputSub, inputStroke, "focusPipelineStep('input')", t('pipe.inputHeading')),
      nodeBox(212, midY - 28, 164, 56, `2. ${t('pipe.step2')}`, preSub, preCount != null ? 'var(--accent-fg)' : 'var(--border-strong)', "focusPipelineStep('preprocess')", t('pipe.step2Title')),
      nodeBox(412, midY - 28, 188, 56, `3. ${profTitle}`, profSub, p.profileKey ? 'var(--accent-fg)' : 'var(--warn-fg)', "focusPipelineStep('decision')", targetProf?.name || p.profileKey)
    ];

    routeRows.forEach((r, i) => {
      const ry = 16 + i * rowPitch;
      const stroke = colorMap[r.color] || 'var(--border-strong)';
      const cntTxt = r.count != null ? t('pipe.recordsCountUnit', { n: r.count }) : r.id;
      parts.push(line(600, midY, 648, ry + 24, stroke));
      parts.push(nodeBox(648, ry, 200, 48, r.label, cntTxt, stroke, `focusPipelineStep('post', '${esc(r.id)}')`, t('pipe.flowClickRoute', { route: r.label })));

      const routeActs = actions.filter(a => (a.trigger || 'route') === 'route' && (a.routeId || '').toLowerCase() === r.id.toLowerCase());
      const act = routeActs[0] || null;
      const extraSuffix = routeActs.length > 1 ? ` (+${routeActs.length - 1})` : '';
      const postTitle = formatPostNodeTitle(act, extraSuffix);
      const postSub = act ? (act.description || act.actionType) : '';
      const postStroke = act ? stroke : 'var(--border-muted)';
      parts.push(line(848, ry + 24, 886, ry + 24, act ? stroke : 'var(--border-muted)', !act));
      parts.push(nodeBox(886, ry, 218, 48, postTitle, postSub, postStroke, `focusPipelineStep('post', '${esc(r.id)}', '${esc(act?.id || '')}')`, postTitle));

      if (hasNested && act && act.actionType === 'profile') {
        const nestedActs = (act.postActions || []).filter(c => c.enabled !== false && c.actionType !== 'none');
        if (nestedActs.length) {
          const firstChild = nestedActs[0];
          const childProf = getProfileByKey(act.targetProfileKey);
          const childRoute = (firstChild.trigger || 'route') === 'route'
            ? childProf?.routes?.find(cr => cr.id.toLowerCase() === (firstChild.routeId || '').toLowerCase())
            : null;
          const childRouteLabel = childRoute?.label || (firstChild.trigger === 'complete' ? t('pipe.triggerComplete') : firstChild.routeId || '');
          const childActionShort = formatPostNodeTitle(firstChild);
          const nestedTitle = childRouteLabel ? `${childRouteLabel} → ${childActionShort}` : childActionShort;
          const nestedSub = nestedActs.length > 1
            ? t('pipe.nestedCountBadge', { n: nestedActs.length })
            : (firstChild.description || t('pipe.nestedHeading', { profile: childProf?.name || '' }));
          const nestedStroke = childRoute ? (colorMap[childRoute.color] || stroke) : stroke;
          parts.push(line(1104, ry + 24, 1136, ry + 24, nestedStroke));
          parts.push(nodeBox(1136, ry, 208, 48, nestedTitle, nestedSub, nestedStroke, `focusPipelineStep('post', '${esc(r.id)}', '${esc(act.id)}')`, nestedTitle));
        }
      }
    });

    if (completeActions.length) {
      const cy = 16 + routeRows.length * rowPitch;
      const cAct = completeActions[0];
      const extra = completeActions.length > 1 ? ` (+${completeActions.length - 1})` : '';
      const cTitle = formatPostNodeTitle(cAct, extra);
      parts.push(line(600, midY, 886, cy + 24, 'var(--border-strong)', true));
      parts.push(nodeBox(886, cy, 218, 48, cTitle, t('pipe.triggerComplete'), 'var(--border-strong)', "focusPipelineStep('post', '__complete__')", t('pipe.laneCompleteTitle')));
    }

    svg.innerHTML = `<defs>${clips.join('')}</defs>${parts.join('')}`;
    if (typeof fitFlowTexts === 'function') fitFlowTexts(svg);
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
    switchPipelineSubTab('setup');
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
    openModalById('pipelineAiModal');
  }

  function openPipelinesTab() {
    if (typeof navigateTo === 'function') navigateTo('pipeline');
  }

  document.fonts?.ready.then(() => {
    const s = document.getElementById('pipelineFlowSvg');
    if (s && typeof fitFlowTexts === 'function') fitFlowTexts(s);
  });

  // Close column picker popover when clicking outside
  document.addEventListener('click', e => {
    const wrap = document.querySelector('.pipe-col-picker-wrap');
    const pop = document.getElementById('pipeColumnsPopover');
    if (wrap && pop && !wrap.contains(e.target)) {
      pop.classList.add('hidden');
    }
  });

  // Expose hooks globally for inline HTML handlers & app.js
  Object.assign(window, {
    confirmLeavePipeline,
    initPipelineWorkspace,
    openPipelinesTab,
    openPipelineView,
    ensurePipelineList,
    reloadPipelineList,
    renderPipelineTree,
    newPipelineFromSidebar,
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
      renderPostActionsEditor();
      renderPreviewTable();
      renderPipelineResultsTable();
      renderPostResults();
      renderPipelineFlowDiagram();
      updateStepSummaries();
    }
  });

})();
