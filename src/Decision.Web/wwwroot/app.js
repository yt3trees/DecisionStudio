const PROFILE_EXPANDED_FOLDERS_KEY = 'ds.profileExpandedFolders';

function loadExpandedProfileFolders() {
  try {
    const raw = JSON.parse(localStorage.getItem(PROFILE_EXPANDED_FOLDERS_KEY) || 'null');
    return Array.isArray(raw) ? new Set(raw) : null;
  } catch {
    return null;
  }
}

function saveExpandedProfileFolders() {
  try {
    if (state.expandedFolders instanceof Set) {
      localStorage.setItem(PROFILE_EXPANDED_FOLDERS_KEY, JSON.stringify([...state.expandedFolders]));
    }
  } catch { /* ignore */ }
}

const state = {
  tree: [],
  expandedFolders: loadExpandedProfileFolders(),
  selectedKey: null,
  doc: null,
  mode: 'mock',
  dirty: false,
  selectedCaseIndex: 0,
  lastExecution: null,
  flowSelection: null,
  flowDetailed: false,
  flowFocused: false,
  suiteSeq: 0,
  previewSeq: 0,
  previewTimer: null,
  suiteInputs: [],
  logicKey: null,
  playRunHistory: {},
  playRunStamps: new WeakMap(),
  playRunSeq: 0,
  lastSuiteResult: null,
  savedProfile: null,
  testFilter: 'all',
  expandedTestRows: new Set(),
  playAbort: null,
  meta: null,
  view: 'profile',        // profile | pipeline | history
  navSeq: 0,              // counts navigations, so startup does not undo one made while it was loading
  profileSeq: 0,
  historySeq: 0,
  sidebarSearch: { profile: '', pipeline: '' },
  sidebarList: 'pipeline', // which list the sidebar shows: profile | pipeline
  profileEmpty: false,
  profileMode: 'try',     // try | editor | tests | history | json
  historyScope: null,     // profile | global (where the history panel is mounted)
  // Modals
  selectedTemplateId: 'safety-gate',
  newProfIdTouched: false,
  folderModalMode: 'create',
  folderModalSource: '',
  transferMode: 'move',
  transferSourceKey: '',
  confirmCallback: null,
  // Batch Run
  batchItems: [],
  batchSelectedIndex: -1,
  batchRunning: false,
  batchCancelRequested: false
};

const PROFILE_TEMPLATES = [
  {
    id: 'safety-gate',
    get title() { return t('tpl.safety.title'); },
    get badge() { return t('tpl.safety.badge'); },
    get desc() { return t('tpl.safety.desc'); },
    build: (id, name, desc) => ({
      profile: {
        id,
        name: name || t('tpl.safety.name', { id }),
        description: desc || t('tpl.safety.description'),
        model: null,
        timeoutMs: 5000,
        purpose: `decision-studio.${id}`,
        contextKind: 'text',
        primaryQuestion: 'hasRisk',
        threshold: 0.75,
        warnBand: 0.15,
        questions: [
          {
            kind: 'boolean',
            name: 'hasRisk',
            instructions: t('tpl.safety.q1'),
            whenTrue: t('tpl.safety.q1true'),
            whenFalse: t('tpl.safety.q1false')
          },
          {
            kind: 'score',
            name: 'severity',
            instructions: t('tpl.safety.q2'),
            levels: [
              { label: 'Low', description: t('tpl.safety.low') },
              { label: 'Medium', description: t('tpl.safety.medium') },
              { label: 'High', description: t('tpl.safety.high') }
            ]
          }
        ],
        routes: [
          {
            id: 'block',
            label: t('tpl.safety.r1'),
            color: 'danger',
            description: t('tpl.safety.r1desc'),
            condition: { question: 'hasRisk', operator: 'gte', useProfileThreshold: true }
          },
          {
            id: 'review',
            label: t('tpl.safety.r2'),
            color: 'warn',
            description: t('tpl.safety.r2desc'),
            condition: { question: 'hasRisk', operator: 'gte', useProfileWarnThreshold: true }
          },
          {
            id: 'allow',
            label: t('tpl.safety.r3'),
            color: 'success',
            description: t('tpl.safety.r3desc'),
            condition: { isDefault: true }
          }
        ]
      },
      testSuite: {
        profileId: id,
        cases: [
          {
            id: 'TC-01',
            name: t('tpl.safety.tc1'),
            caller: 'GUI Template',
            contextKind: 'text',
            contextText: t('tpl.safety.tc1text'),
            expectedRoute: 'block',
            mockAnswers: [
              { kind: 'boolean', name: 'hasRisk', probability: 0.92 },
              { kind: 'score', name: 'severity', level: 'High', score: 2.85, confidence: 0.88 }
            ]
          },
          {
            id: 'TC-02',
            name: t('tpl.safety.tc2'),
            caller: 'GUI Template',
            contextKind: 'text',
            contextText: t('tpl.safety.tc2text'),
            expectedRoute: 'review',
            mockAnswers: [
              { kind: 'boolean', name: 'hasRisk', probability: 0.66 },
              { kind: 'score', name: 'severity', level: 'Medium', score: 2.05, confidence: 0.79 }
            ]
          },
          {
            id: 'TC-03',
            name: t('tpl.safety.tc3'),
            caller: 'GUI Template',
            contextKind: 'text',
            contextText: t('tpl.safety.tc3text'),
            expectedRoute: 'allow',
            mockAnswers: [
              { kind: 'boolean', name: 'hasRisk', probability: 0.08 },
              { kind: 'score', name: 'severity', level: 'Low', score: 1.10, confidence: 0.91 }
            ]
          }
        ]
      }
    })
  },
  {
    id: 'category-routing',
    get title() { return t('tpl.category.title'); },
    get badge() { return t('tpl.category.badge'); },
    get desc() { return t('tpl.category.desc'); },
    build: (id, name, desc) => ({
      profile: {
        id,
        name: name || t('tpl.category.name', { id }),
        description: desc || t('tpl.category.description'),
        model: null,
        timeoutMs: 5000,
        purpose: `decision-studio.${id}`,
        contextKind: 'text',
        primaryQuestion: 'isUrgent',
        threshold: 0.75,
        warnBand: 0.15,
        questions: [
          {
            kind: 'boolean',
            name: 'isUrgent',
            instructions: t('tpl.category.q1'),
            whenTrue: t('tpl.category.q1true'),
            whenFalse: t('tpl.category.q1false')
          },
          {
            kind: 'choice',
            name: 'category',
            instructions: t('tpl.category.q2'),
            options: [
              { value: 'billing', description: t('tpl.category.billing') },
              { value: 'bug', description: t('tpl.category.bug') },
              { value: 'general', description: t('tpl.category.general') }
            ]
          }
        ],
        routes: [
          {
            id: 'escalate',
            label: t('tpl.category.r1'),
            color: 'danger',
            description: t('tpl.category.r1desc'),
            condition: { question: 'isUrgent', operator: 'gte', useProfileThreshold: true }
          },
          {
            id: 'billing-team',
            label: t('tpl.category.r2'),
            color: 'purple',
            description: t('tpl.category.r2desc'),
            condition: { question: 'category', operator: 'eq', stringValue: 'billing' }
          },
          {
            id: 'dev-team',
            label: t('tpl.category.r3'),
            color: 'warn',
            description: t('tpl.category.r3desc'),
            condition: { question: 'category', operator: 'eq', stringValue: 'bug' }
          },
          {
            id: 'support',
            label: t('tpl.category.r4'),
            color: 'info',
            description: t('tpl.category.r4desc'),
            condition: { isDefault: true }
          }
        ]
      },
      testSuite: {
        profileId: id,
        cases: [
          {
            id: 'TC-01',
            name: t('tpl.category.tc1'),
            caller: 'GUI Template',
            contextKind: 'text',
            contextText: t('tpl.category.tc1text'),
            expectedRoute: 'billing-team',
            mockAnswers: [
              { kind: 'boolean', name: 'isUrgent', probability: 0.18 },
              { kind: 'choice', name: 'category', value: 'billing', confidence: 0.91, probabilities: { billing: 0.91, bug: 0.03, general: 0.06 } }
            ]
          },
          {
            id: 'TC-02',
            name: t('tpl.category.tc2'),
            caller: 'GUI Template',
            contextKind: 'text',
            contextText: t('tpl.category.tc2text'),
            expectedRoute: 'escalate',
            mockAnswers: [
              { kind: 'boolean', name: 'isUrgent', probability: 0.95 },
              { kind: 'choice', name: 'category', value: 'bug', confidence: 0.94, probabilities: { billing: 0.01, bug: 0.94, general: 0.05 } }
            ]
          }
        ]
      }
    })
  },
  {
    id: 'review-score-gate',
    get title() { return t('tpl.review.title'); },
    get badge() { return t('tpl.review.badge'); },
    get desc() { return t('tpl.review.desc'); },
    build: (id, name, desc) => ({
      profile: {
        id,
        name: name || t('tpl.review.name', { id }),
        description: desc || t('tpl.review.description'),
        model: null,
        timeoutMs: 5000,
        purpose: `decision-studio.${id}`,
        contextKind: 'text',
        primaryQuestion: 'hasBlocker',
        threshold: 0.70,
        warnBand: 0.15,
        questions: [
          {
            kind: 'boolean',
            name: 'hasBlocker',
            instructions: t('tpl.review.q1'),
            whenTrue: t('tpl.review.q1true'),
            whenFalse: t('tpl.review.q1false')
          },
          {
            kind: 'score',
            name: 'quality',
            instructions: t('tpl.review.q2'),
            levels: [
              { label: 'Low', description: t('tpl.review.low') },
              { label: 'Medium', description: t('tpl.review.medium') },
              { label: 'High', description: t('tpl.review.high') }
            ]
          }
        ],
        routes: [
          {
            id: 'reject',
            label: t('tpl.review.r1'),
            color: 'danger',
            description: t('tpl.review.r1desc'),
            condition: { question: 'hasBlocker', operator: 'gte', useProfileThreshold: true }
          },
          {
            id: 'revise',
            label: t('tpl.review.r2'),
            color: 'warn',
            description: t('tpl.review.r2desc'),
            condition: { question: 'quality', operator: 'lte', value: 1.8 }
          },
          {
            id: 'approve',
            label: t('tpl.review.r3'),
            color: 'success',
            description: t('tpl.review.r3desc'),
            condition: { isDefault: true }
          }
        ]
      },
      testSuite: {
        profileId: id,
        cases: [
          {
            id: 'TC-01',
            name: t('tpl.review.tc1'),
            caller: 'GUI Template',
            contextKind: 'text',
            contextText: t('tpl.review.tc1text'),
            expectedRoute: 'approve',
            mockAnswers: [
              { kind: 'boolean', name: 'hasBlocker', probability: 0.07 },
              { kind: 'score', name: 'quality', level: 'High', score: 2.80, confidence: 0.90 }
            ]
          },
          {
            id: 'TC-02',
            name: t('tpl.review.tc2'),
            caller: 'GUI Template',
            contextKind: 'text',
            contextText: t('tpl.review.tc2text'),
            expectedRoute: 'revise',
            mockAnswers: [
              { kind: 'boolean', name: 'hasBlocker', probability: 0.30 },
              { kind: 'score', name: 'quality', level: 'Low', score: 1.25, confidence: 0.87 }
            ]
          }
        ]
      }
    })
  },
  {
    id: 'simple-yesno',
    get title() { return t('tpl.simple.title'); },
    get badge() { return t('tpl.simple.badge'); },
    get desc() { return t('tpl.simple.desc'); },
    build: (id, name, desc) => ({
      profile: {
        id,
        name: name || t('tpl.simple.name', { id }),
        description: desc || t('tpl.simple.description'),
        model: null,
        timeoutMs: 5000,
        purpose: `decision-studio.${id}`,
        contextKind: 'text',
        primaryQuestion: 'matchesRule',
        threshold: 0.75,
        warnBand: 0.10,
        questions: [
          {
            kind: 'boolean',
            name: 'matchesRule',
            instructions: t('tpl.simple.q1'),
            whenTrue: t('tpl.simple.q1true'),
            whenFalse: t('tpl.simple.q1false')
          }
        ],
        routes: [
          {
            id: 'matched',
            label: t('tpl.simple.r1'),
            color: 'info',
            description: t('tpl.simple.r1desc'),
            condition: { question: 'matchesRule', operator: 'gte', useProfileThreshold: true }
          },
          {
            id: 'unmatched',
            label: t('tpl.simple.r2'),
            color: 'success',
            description: t('tpl.simple.r2desc'),
            condition: { isDefault: true }
          }
        ]
      },
      testSuite: {
        profileId: id,
        cases: [
          {
            id: 'TC-01',
            name: t('tpl.simple.tc1'),
            caller: 'GUI Template',
            contextKind: 'text',
            contextText: t('tpl.simple.tc1text'),
            expectedRoute: 'matched',
            mockAnswers: [{ kind: 'boolean', name: 'matchesRule', probability: 0.89 }]
          },
          {
            id: 'TC-02',
            name: t('tpl.simple.tc2'),
            caller: 'GUI Template',
            contextKind: 'text',
            contextText: t('tpl.simple.tc2text'),
            expectedRoute: 'unmatched',
            mockAnswers: [{ kind: 'boolean', name: 'matchesRule', probability: 0.12 }]
          }
        ]
      }
    })
  }
];

async function api(url, options = {}) {
  const res = await fetch(url, {
    ...options,
    // After ...options: a caller's own headers add to the default instead of replacing it.
    headers: { 'Content-Type': 'application/json', ...(options.headers || {}) }
  });
  const text = await res.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { data = { raw: text }; }
  if (!res.ok) {
    throw Object.assign(new Error(data?.error || data?.message || `HTTP ${res.status}`), { status: res.status });
  }
  return data;
}

/* Errors stay until closed: a reason that vanishes in 3.4 seconds is a reason nobody read.
   Only success goes away on its own, and not while the pointer (or the keyboard) is on it.
   The note sits above any bar pinned to the bottom of the screen (the review desk and
   its kin): an error that stays must not cover the button that fixes it. The bar is
   redrawn after the note appears, so placement is redone while the note is up. */
function placeToast() {
  const el = document.getElementById('toast');
  if (!el || el.classList.contains('hidden')) return;
  el.style.top = '16px';
  el.style.right = '16px';
  el.style.bottom = 'auto';
}

function watchToast() {
  unwatchToast();
  let queued = false;
  const again = () => {
    if (queued) return;
    queued = true;
    requestAnimationFrame(() => {
      queued = false;
      if (document.getElementById('toast').classList.contains('hidden')) unwatchToast();
      else placeToast();
    });
  };
  showToast._again = again;
  showToast._obs = new MutationObserver(again);
  showToast._obs.observe(document.body, { childList: true, subtree: true });
  addEventListener('resize', again);
  addEventListener('scroll', again, { capture: true, passive: true });
}

function unwatchToast() {
  showToast._obs?.disconnect();
  showToast._obs = null;
  if (showToast._again) {
    removeEventListener('resize', showToast._again);
    removeEventListener('scroll', showToast._again, { capture: true });
    showToast._again = null;
  }
}

function hideToast() {
  document.getElementById('toast').classList.add('hidden');
  unwatchToast();
}

function showToast(msg, isError = false) {
  const el = document.getElementById('toast');
  if (!showToast._wired) {
    showToast._wired = true;
    const hold = () => { // Pause the countdown where it is.
      if (!showToast._until) return;
      showToast._left = Math.max(0, showToast._until - Date.now());
      showToast._until = 0;
      clearTimeout(showToast._t);
    };
    const resume = () => {
      if (!showToast._left || el.classList.contains('hidden')) return;
      showToast._until = Date.now() + showToast._left;
      showToast._left = 0;
      clearTimeout(showToast._t);
      showToast._t = setTimeout(hideToast, showToast._until - Date.now());
    };
    el.addEventListener('pointerenter', hold);
    el.addEventListener('pointerleave', resume);
    el.addEventListener('focusin', hold);
    el.addEventListener('focusout', resume);
    document.getElementById('toastClose').addEventListener('click', () => {
      clearTimeout(showToast._t);
      showToast._until = showToast._left = 0;
      hideToast();
    });
  }
  document.getElementById('toastText').textContent = msg;
  el.classList.toggle('is-error', !!isError);
  el.style.borderColor = '';
  el.setAttribute('role', isError ? 'alert' : 'status');
  el.setAttribute('aria-live', isError ? 'assertive' : 'polite');
  el.classList.remove('hidden');
  clearTimeout(showToast._t);
  // A new note under a resting pointer (or the keyboard) waits like a held one.
  // Errors never auto-dismiss; success dismisses after 8 seconds per unified-design-spec.
  const durationMs = 8000;
  const held = !isError && (el.matches(':hover') || el.contains(document.activeElement));
  showToast._left = held ? durationMs : 0;
  showToast._until = isError || held ? 0 : Date.now() + durationMs;
  placeToast();
  watchToast();
  if (!isError && !held) showToast._t = setTimeout(hideToast, durationMs);
}

function esc(str) {
  return String(str ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

// For text already passed through esc() that goes inside a quoted JS string of an inline handler
// (onclick="fn('${jsAttr(esc(value))}')"): the browser decodes &#39; back to ' before running the
// handler, so quotes, backslashes, and line breaks need a JS escape too, or a name like "it's" breaks the handler.
function jsAttr(escaped) {
  return String(escaped ?? '')
    .replace(/\\/g, '\\\\')
    .replace(/&#39;/g, '\\&#39;')
    .replace(/\r/g, '\\r')
    .replace(/\n/g, '\\n')
    .replace(/\u2028/g, '\\u2028')
    .replace(/\u2029/g, '\\u2029');
}

// A profile or pipeline key in an API path. encodeURI() leaves # and ? alone, so a folder named "R&D #1"
// would cut the URL short; encode each segment and keep the slashes.
function encodeKeyPath(key) {
  return String(key ?? '').split('/').map(encodeURIComponent).join('/');
}

// Gate values can be replayed. Changed questions or route definitions need fresh results.
function currentLogic() {
  const p = state.doc?.profile;
  return p && JSON.stringify([p.model, p.primaryQuestion, p.questions, p.routes, p.escalation, p.contextKind, p.inputSchema]);
}

function markDirty(flag = true) {
  if (flag) refreshProfileRawJson();
  const logic = currentLogic();
  if (flag && logic !== state.logicKey) {
    state.suiteSeq++;
    state.previewSeq++;
    if (state.lastSuiteResult || state.lastExecution) {
      state.lastSuiteResult = null;
      state.lastExecution = null;
      state.suiteInputs = [];
      renderExecutionSummary();
      renderQuickTestButtons();
      renderSuiteBadges();
      renderTestCasesTable();
      renderFlowDiagram();
    }
  }
  state.logicKey = logic;
  state.dirty = flag;
  document.getElementById('dirtyBadge').classList.toggle('hidden', !flag);
  // The save button is only emphasized while there is something to save.
  const saveBtn = document.getElementById('saveProfileBtn');
  if (saveBtn) {
    saveBtn.classList.toggle('is-dirty', flag);
    saveBtn.classList.toggle('btn-primary', flag);
    saveBtn.classList.toggle('btn-default', !flag);
  }
  const banner = document.getElementById('editorUnsavedBanner');
  if (banner) banner.classList.toggle('hidden', !flag);
  if (!flag && state.doc) {
    state.savedProfile = JSON.parse(JSON.stringify(state.doc.profile));
    state.savedSuite = JSON.stringify(state.doc.testSuite ?? null);
  }
  renderThresholdDraftHint();
  syncDesktopWindowState();
}

function renderThresholdDraftHint() {
  const el = document.getElementById('thresholdDraftHint');
  if (!el) return;
  const saved = Number(state.savedProfile?.threshold ?? NaN);
  const changed = gateChanged();
  el.classList.toggle('hidden', !changed);
  const savedEl = document.getElementById('thresholdSavedValue');
  if (savedEl && Number.isFinite(saved)) savedEl.textContent = saved.toFixed(2) + ' / warn ≥ ' + Math.max(0, saved - state.savedProfile.warnBand).toFixed(2);
}

function resetThresholdToSaved() {
  const saved = Number(state.savedProfile?.threshold);
  if (!state.doc || !Number.isFinite(saved)) return;
  state.doc.profile.warnBand = state.savedProfile.warnBand ?? 0.15;
  document.getElementById('editWarnBand').value = state.doc.profile.warnBand.toFixed(2);
  document.getElementById('editWarnBandRange').value = state.doc.profile.warnBand.toFixed(2);
  onThresholdInput(saved);
  if (JSON.stringify(state.doc.profile) === JSON.stringify(state.savedProfile)
    && JSON.stringify(state.doc.testSuite ?? null) === state.savedSuite) markDirty(false);
}

function askUnsavedChanges() {
  return new Promise(resolve => {
    openConfirmModal(
      t('unsaved.title'),
      t('unsaved.message', { name: state.doc?.profile?.name || state.selectedKey }),
      () => resolve('save'),
      {
        okLabel: t('unsaved.save'),
        okVariant: 'primary',
        altLabel: t('unsaved.discard'),
        altCallback: () => resolve('discard'),
        onCancel: () => resolve('cancel')
      }
    );
  });
}

async function confirmLeaveDirty() {
  if (!state.dirty || !state.doc) return true;
  const choice = await askUnsavedChanges();
  if (choice === 'cancel') return false;
  if (choice === 'save') return await saveCurrentProfile();
  markDirty(false);
  return true;
}

/** Leaving the profile editor itself: the same question, but the form stays loaded, so Discard puts the saved profile back. */
async function confirmLeaveProfile() {
  if (!state.dirty || !state.doc) return true;
  const choice = await askUnsavedChanges();
  if (choice === 'cancel') return false;
  if (choice === 'save') return await saveCurrentProfile();
  if (findProfileInTree(state.tree, state.selectedKey)) return await selectProfile(state.selectedKey, { force: true, keepView: true });
  markDirty(false); // Never saved (an applied proposal): there is nothing to go back to, so the first profile takes its place.
  await loadTree();
  return true;
}

/** Asks about unsaved edits of the editor on screen. False means stay. */
async function confirmLeaveView(next, opts = {}) {
  if (state.view === next) return true;
  if (state.view === 'pipeline') return await window.confirmLeavePipeline?.() ?? true;
  if (state.view === 'profile' && !opts.keepProfileDraft) return await confirmLeaveProfile();
  return true;
}

window.addEventListener('beforeunload', e => {
  if (state.dirty) {
    e.preventDefault();
    e.returnValue = '';
  }
});

const isDesktop = !!window.chrome?.webview;

function runShortcut(e) {
  const ctrl = e.ctrlKey || e.metaKey;
  const key = e.key.toLowerCase();
  // On a Mac, Cmd+H and Cmd+M hide and minimize the window.
  if (e.metaKey && !e.ctrlKey && !e.shiftKey && (key === 'h' || key === 'm')) return null;
  if (ctrl && e.shiftKey && key === 'enter') return 'run-tests';
  if (ctrl && key === 'enter') return 'run';
  if (ctrl && key === 's') return 'save';
  if (ctrl && key === 'k') return 'search';
  if (ctrl && key === 'b') return 'toggle-sidebar';
  if (ctrl && e.shiftKey && key === 'h') return 'history-all';
  if (ctrl && key === 'h') return 'history';
  if (ctrl && key === 'm') return 'toggle-mode';
  if (ctrl && key === 'n') return 'new-item';
  if (ctrl && key === 'o') return 'open-file';
  if (ctrl && !e.shiftKey && ['1', '2', '3', '4', '5'].includes(key)) return `tab-${key}`;
  if (key === 'f1') return 'manual';
  if (key === 'f5' && isDesktop) return 'reload';
  return null;
}

function handleCommand(cmd) {
  if (state.flowFocused) toggleFlowFocus(false);
  const tabs = PROFILE_MODES;
  switch (cmd) {
    // The open profile stays loaded behind the other screens: never judge or save what is not on screen.
    case 'run': {
      const active = document.activeElement;
      if (active?.id === 'chatInput' && active.closest?.('#chatDrawer:not(.hidden)')) {
        return window.sendChatMessage?.();
      }
      if (state.view === 'home') {
        if (active?.id === 'homeAsk') return window.homeSubmitGoal?.();
        if (active && ['homeQuestions', 'homeItems', 'homePaste'].includes(active.id)) return window.homeSubmitAsk?.();
        if (active?.closest?.('#homeItems')) return window.homeSubmitAsk?.();
        return undefined;
      }
      if (getTopOpenModal()) return undefined;
      return onProfileScreen() && state.doc && runPlayground();
    }
    case 'run-tests':
      if (getTopOpenModal()) return undefined;
      return onProfileScreen() && state.doc && runCurrentTests();
    case 'run-all': return runAllTests();
    case 'save':
      if (state.view === 'pipeline') return saveShownPipeline();
      return onProfileScreen() && state.doc && saveCurrentProfile();
    case 'search': {
      setSidebarCollapsed(false);
      sidebarSearchForced = true;
      updateSidebarSearchVisibility();
      const input = document.getElementById('treeFilterInput');
      input.focus();
      input.select();
      return;
    }
    case 'toggle-sidebar': return toggleSidebar();
    case 'history': return openProfileHistory();
    case 'history-all': return openGlobalHistory();
    case 'view-profile': return navigateTo('profile');
    case 'view-pipeline': return navigateTo('pipeline');
    case 'toggle-mode': return requestMode(state.mode === 'live' ? 'mock' : 'live');
    case 'new-profile': return getTopOpenModal() ? undefined : openNewProfileModal('');
    case 'new-pipeline': return getTopOpenModal() ? undefined : window.newPipelineFromSidebar?.();
    // These two follow the list on screen, so what is made shows up where the user is looking.
    case 'new-item': return getTopOpenModal() ? undefined : handleCommand(state.sidebarList === 'pipeline' ? 'new-pipeline' : 'new-profile');
    case 'new-folder': return getTopOpenModal() ? undefined : openCreateFolderModal('', state.sidebarList);
    case 'open-file': return pickSingleFile();
    case 'mcp': return openMcpModal();
    case 'settings': return openProviderModal();
    case 'print': return window.print();
    case 'manual': return window.open(manualUrl(), '_blank');
    case 'reload': return location.reload();
    case 'mode-mock': return setMode('mock');
    case 'mode-live': return requestMode('live');
    default:
      if (cmd?.startsWith('tab-')) {
        const name = tabs[Number(cmd.slice(4)) - 1];
        if (name && state.doc) {
          if (state.view !== 'profile') navigateTo('profile');
          switchMode(name);
        }
      }
  }
}
window.desktopCommand = handleCommand;

function onProfileScreen() {
  if (state.view === 'profile') return true;
  showToast(t('toast.profileScreenOnly'));
  return false;
}

function saveShownPipeline() {
  const pipe = window.kitPipeline?.state;
  // An open dialog may hold edits that are not in the pipeline yet; the Use side has nothing to save unless it is dirty.
  if (!pipe || pipe.emptyState || getTopOpenModal()) return;
  if (window.isUseSide?.() && !window.chatPipelineBridge.getContext()?.dirty) return;
  return window.saveCurrentPipeline();
}

function setSidebarCollapsed(collapsed) {
  const shell = document.getElementById('appShell');
  if (window.matchMedia('(max-width: 960px)').matches) {
    shell.classList.toggle('sidebar-open', !collapsed);
    return;
  }
  shell.classList.toggle('sidebar-collapsed', collapsed);
  localStorage.setItem('decision.sidebarCollapsed', collapsed ? '1' : '0');
}

function toggleSidebar() {
  const shell = document.getElementById('appShell');
  const narrow = window.matchMedia('(max-width: 960px)').matches;
  const collapsed = narrow ? shell.classList.contains('sidebar-open') : !shell.classList.contains('sidebar-collapsed');
  setSidebarCollapsed(collapsed);
}

function focusPlayground() {
  if (state.view !== 'profile') navigateTo('profile');
  switchMode('try');
  const ta = document.getElementById('playContextText');
  ta.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
  ta.focus();
}

/* Desktop bridge (WebView2 host): native dialogs */
const desktopRequests = new Map();
let desktopRequestSeq = 0;
let lastWindowStateJson = '';

function syncDesktopWindowState() {
  if (!isDesktop || !window.chrome?.webview?.postMessage) return;
  const pipe = window.kitPipeline?.state;
  // Read dirty state without triggering syncPipelineFromForm() -> updatePipelineDirtyUi() -> syncDesktopWindowState() recursion.
  const pipeDirty = window.kitPipeline?.isDirtyRaw
    ? !!window.kitPipeline.isDirtyRaw()
    : !!window.decisionPipelineUpdateState?.().dirty;
  const profileDirty = !!state.dirty;
  const view = state.view || 'home';
  const modalOpen = !!getTopOpenModal();
  const profileCanSave = view === 'profile' && !!state.doc && profileDirty;
  const pipeCanSave = view === 'pipeline' && !!pipe && !pipe.emptyState
    && (window.isUseSide?.() ? pipeDirty : (pipeDirty || !pipe.currentKey));
  const canSave = !modalOpen && (profileCanSave || pipeCanSave);
  const canRun = !modalOpen && view === 'profile' && !!state.doc;
  const canRunTests = !modalOpen && view === 'profile' && !!state.doc;
  const canNew = !modalOpen;
  const payload = {
    type: 'windowState',
    title: document.title || 'Decision Studio',
    dirty: profileDirty || pipeDirty,
    view,
    canSave,
    canRun,
    canRunTests,
    canNew,
    lang: getLang()
  };
  const json = JSON.stringify(payload);
  if (json === lastWindowStateJson) return;
  lastWindowStateJson = json;
  window.chrome.webview.postMessage(payload);
}
window.syncDesktopWindowState = syncDesktopWindowState;

// Keep native menu validation in sync whenever any modal opens or closes.
if (isDesktop && typeof MutationObserver !== 'undefined') {
  const watchModals = () => {
    const observer = new MutationObserver(() => syncDesktopWindowState());
    document.querySelectorAll('.modal-backdrop').forEach(el => {
      observer.observe(el, { attributes: true, attributeFilter: ['class'] });
    });
  };
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', watchModals, { once: true });
  else watchModals();
}

/**
 * Triggers a browser/WKWebView file download from a Blob.
 * Keeps the anchor in the DOM for the click and delays URL revocation so macOS WKDownload + NSSavePanel can read it.
 */
function downloadBlob(blob, filename) {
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
window.downloadBlob = downloadBlob;

function desktopRequest(type, payload = {}) {
  return new Promise((resolve, reject) => {
    const id = ++desktopRequestSeq;
    desktopRequests.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, type, ...payload });
  });
}

if (isDesktop) {
  window.chrome.webview.addEventListener('message', ev => {
    const msg = ev.data || {};
    if (msg.command) {
      handleCommand(msg.command);
      return;
    }
    const pending = desktopRequests.get(msg.id);
    if (!pending) return;
    desktopRequests.delete(msg.id);
    if (msg.error) pending.reject(new Error(msg.error));
    else pending.resolve(msg.result);
  });
}

function filesFromDesktop(items) {
  return (items || []).map(f => {
    let part;
    if (f.data) {
      const bin = atob(f.data);
      const bytes = new Uint8Array(bin.length);
      for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
      part = bytes;
    } else {
      part = f.text ?? '';
    }
    const file = new File([part], f.name, { lastModified: f.lastModified || Date.now() });
    if (f.relativePath) Object.defineProperty(file, 'webkitRelativePath', { value: f.relativePath });
    return file;
  });
}

async function pickSingleFile() {
  if (!isDesktop) {
    document.getElementById('singleFileInput').click();
    return;
  }
  try {
    const items = await desktopRequest('openFiles', { multiple: false });
    if (items?.length) await loadSingleLocalFile({ files: filesFromDesktop(items), set value(_) {} });
  } catch (e) {
    showToast(t('toast.openFileFailed', { msg: e.message }), true);
  }
}

async function pickBatchFiles() {
  if (!isDesktop) {
    document.getElementById('batchFilesInput').click();
    return;
  }
  try {
    const items = await desktopRequest('openFiles', { multiple: true });
    if (items?.length) await runBrowserBatchFiles(filesFromDesktop(items), null);
  } catch (e) {
    showToast(t('toast.openFileFailed', { msg: e.message }), true);
  }
}

async function browseBatchFolder() {
  if (!isDesktop) return null;
  const input = document.getElementById('batchFolderPath');
  const path = await desktopRequest('pickFolder', { initial: input.value.trim() });
  if (path) input.value = path;
  return path;
}

async function pickBatchFolder() {
  if (!isDesktop) {
    document.getElementById('batchDirInput').click();
    return;
  }
  try {
    const path = await browseBatchFolder();
    if (path) await runServerFolderBatch(false);
  } catch (e) {
    showToast(t('toast.openFolderFailed', { msg: e.message }), true);
  }
}

function applyMeta(meta) {
  if (!meta) return;
  state.meta = meta;
  const hint = document.getElementById('profilesPathHint');
  if (hint) {
    hint.textContent = meta.profilesDir || '';
    hint.title = meta.profilesDir || '';
  }
  const btn = document.getElementById('profilesPathBtn');
  if (btn) btn.title = meta.profilesDir || '';
  if (meta.seedWarning && !state.seedWarningShown) {
    state.seedWarningShown = true;
    showToast(t('toast.seedWarning', { msg: meta.seedWarning }), true);
  }
}

/* ---- Decision engine (GitHub Copilot / TypeSafe Jev / OpenAI / Microsoft Foundry) and connection checks ---- */
const PROVIDER_NAMES = { copilot: 'GitHub Copilot', jev: 'TypeSafe Jev', openai: 'OpenAI', foundry: 'Microsoft Foundry' };
const KEYED_PROVIDERS = ['jev', 'openai', 'foundry'];
const PROVIDER_KEY_ENV = { jev: 'TYPESAFE_API_KEY', openai: 'OPENAI_API_KEY', foundry: 'AZURE_OPENAI_API_KEY' };

async function loadProviderSettings() {
  try {
    state.providerSettings = await api('/api/settings/decision-provider');
  } catch { state.providerSettings = null; }
  renderProviderHint();
  return state.providerSettings;
}

function providerDefaultModel(ps) {
  if (!ps) return '';
  if (ps.provider === 'jev') return ps.jevDefaultModel || 'jev-latest';
  if (ps.provider === 'openai') return ps.openAiDefaultModel || 'gpt-6-luna';
  if (ps.provider === 'foundry') return ps.foundryDefaultDeployment || '';
  return '';
}

function renderProviderHint() {
  const el = document.getElementById('providerHint');
  if (!el) return;
  const ps = state.providerSettings;
  const name = PROVIDER_NAMES[ps?.provider] || PROVIDER_NAMES.copilot;
  const model = providerDefaultModel(ps);
  el.textContent = model ? `${name} · ${model}` : name;
  window.syncAiPickers?.();
}

function renderProviderKeyFields(ps) {
  KEYED_PROVIDERS.forEach(p => {
    const prefix = p === 'openai' ? 'openAi' : p;
    const source = ps?.[`${prefix}KeySource`] || null;
    const needsReentry = !!ps?.[`${prefix}KeyNeedsReentry`];
    const key = document.getElementById(`providerKey-${p}`);
    if (key) {
      key.value = '';
      key.placeholder = source === 'settings' ? t('provider.keySaved')
        : source === 'env' ? t('provider.keyEnvFor', { env: PROVIDER_KEY_ENV[p] })
        : source === 'needs_reentry' ? t('provider.keyNeedsReentryPh')
        : t(`provider.keyPh.${p}`);
    }
    const src = document.getElementById(`providerKeySource-${p}`);
    if (src) {
      const label = source === 'env' && needsReentry
        ? `${t('provider.source.env')} · ${t('provider.source.needs_reentry')}`
        : source ? t(`provider.source.${source}`) : '';
      src.textContent = label ? `(${label})` : '';
      src.classList.toggle('is-warn', needsReentry);
    }
    document.getElementById(`providerClearKeyBtn-${p}`)?.classList.toggle('hidden', source !== 'settings' && !needsReentry);
  });
}

async function openProviderModal() {
  const settingsMenu = document.getElementById('settingsMenu');
  if (settingsMenu) settingsMenu.open = false;
  const ps = await loadProviderSettings() || { provider: 'copilot', jevDefaultModel: 'jev-latest' };
  document.querySelectorAll('input[name="providerChoice"]').forEach(r => { r.checked = r.value === ps.provider; });
  renderProviderKeyFields(ps);
  document.getElementById('providerJevModel').value = ps.jevDefaultModel || 'jev-latest';
  document.getElementById('providerOpenAiModel').value = ps.openAiDefaultModel || 'gpt-6-luna';
  document.getElementById('providerOpenAiBaseUrl').value = ps.openAiBaseUrl || '';
  const endpoint = document.getElementById('providerFoundryEndpoint');
  endpoint.value = ps.foundryEndpoint || '';
  endpoint.placeholder = ps.foundryEndpointFromEnv ? t('provider.endpointEnv', { url: ps.foundryEndpointFromEnv }) : 'https://<resource>.services.ai.azure.com/';
  document.getElementById('providerFoundryDeployment').value = ps.foundryDefaultDeployment || '';
  Object.keys(PROVIDER_NAMES).forEach(p => setProviderStatus(p, '', null));
  document.getElementById('providerError').classList.add('hidden');
  document.getElementById('providerModal').classList.remove('hidden');
}

function setProviderStatus(provider, text, ok) {
  const el = document.getElementById(`providerStatus-${provider}`);
  if (!el) return;
  el.textContent = text;
  el.dataset.state = ok == null ? '' : ok ? 'ok' : 'ng';
}

/** The fields the modal edits for one provider (typed keys only when non-empty, so a blank keeps the saved key). */
function providerFormFields(provider) {
  const val = id => document.getElementById(id)?.value.trim() ?? '';
  const key = val(`providerKey-${provider}`) || null;
  if (provider === 'jev') return { jevApiKey: key, jevDefaultModel: val('providerJevModel') || 'jev-latest' };
  if (provider === 'openai') return { openAiApiKey: key, openAiDefaultModel: val('providerOpenAiModel'), openAiBaseUrl: val('providerOpenAiBaseUrl') };
  if (provider === 'foundry') return { foundryApiKey: key, foundryEndpoint: val('providerFoundryEndpoint'), foundryDefaultDeployment: val('providerFoundryDeployment') };
  return {};
}

async function checkProvider(provider) {
  // Unsaved fields (key, endpoint, model) are saved first so the check tests what the user sees.
  if (KEYED_PROVIDERS.includes(provider)) {
    try { await saveProviderSettings(providerFormFields(provider)); }
    catch (e) { setProviderStatus(provider, e.message, false); return; }
  }
  setProviderStatus(provider, t('provider.checking'), null);
  try {
    const r = await api(`/api/providers/${provider}/check`, { method: 'POST' });
    if (r.ok) {
      const models = r.models || [];
      const names = models.map(m => m.id).slice(0, 4).join(', ');
      setProviderStatus(provider, models.length
        ? t('provider.ok', { n: models.length, ms: r.latencyMs, models: names })
        : t('provider.okNoModel', { ms: r.latencyMs, msg: r.message || '' }), true);
    } else {
      setProviderStatus(provider, t('provider.ng', { kind: r.errorKind || 'error', msg: r.message || '' }), false);
    }
  } catch (e) {
    setProviderStatus(provider, e.message, false);
  }
}

async function saveProviderSettings(body) {
  delete modelSuggestionCache.live;
  state.providerSettings = await api('/api/settings/decision-provider', { method: 'PUT', body: JSON.stringify(body) });
  renderProviderHint();
  renderProviderKeyFields(state.providerSettings);
  return state.providerSettings;
}

async function clearProviderKey(provider) {
  const flag = { jev: 'clearJevApiKey', openai: 'clearOpenAiApiKey', foundry: 'clearFoundryApiKey' }[provider];
  try { await saveProviderSettings({ [flag]: true }); setProviderStatus(provider, t('provider.keyCleared'), null); }
  catch (e) { setProviderStatus(provider, e.message, false); }
}

async function submitProviderModal(event) {
  event.preventDefault();
  const provider = document.querySelector('input[name="providerChoice"]:checked')?.value || 'copilot';
  const err = document.getElementById('providerError');
  err.classList.add('hidden');
  if (provider === 'foundry' && !document.getElementById('providerFoundryDeployment').value.trim()) {
    err.textContent = t('provider.needDeployment');
    err.classList.remove('hidden');
    return;
  }
  try {
    const body = { provider, ...providerFormFields('jev'), ...providerFormFields('openai'), ...providerFormFields('foundry') };
    const ps = await saveProviderSettings(body);
    const activeKeySource = ps[`${ps.provider === 'openai' ? 'openAi' : ps.provider}KeySource`];
    if (KEYED_PROVIDERS.includes(ps.provider) && (!activeKeySource || activeKeySource === 'needs_reentry')) {
      showToast(t('provider.noKeyWarnFor', { p: PROVIDER_NAMES[ps.provider] }), true);
    } else if (ps.provider === 'foundry' && !ps.foundryEndpoint && !ps.foundryEndpointFromEnv) {
      showToast(t('provider.noEndpointWarn'), true);
    }
    closeModal('providerModal');
    showToast(t('provider.saved', { p: PROVIDER_NAMES[ps.provider] || ps.provider }));
    delete modelSuggestionCache.live;
    loadModelSuggestions();
  } catch (e) {
    err.textContent = e.message;
    err.classList.remove('hidden');
  }
}

function openProfilesDirModal() {
  const settingsMenu = document.getElementById('settingsMenu');
  if (settingsMenu) settingsMenu.open = false;

  const input = document.getElementById('profilesDirInput');
  const defText = document.getElementById('profilesDirDefaultText');
  const resetBtn = document.getElementById('profilesDirResetBtn');
  const err = document.getElementById('profilesDirError');

  if (input) input.value = state.meta?.profilesDir || '';
  if (defText) defText.textContent = state.meta?.defaultProfilesDir || state.meta?.profilesDir || '';
  if (resetBtn) {
    const isCustom = !!state.meta?.isCustomProfilesDir;
    resetBtn.classList.toggle('hidden', !isCustom);
  }
  if (err) {
    err.textContent = '';
    err.classList.add('hidden');
  }

  document.getElementById('profilesDirModal')?.classList.remove('hidden');
  if (input) {
    input.focus();
    input.select();
  }
}

async function browseProfilesDir() {
  if (!isDesktop) return;
  const input = document.getElementById('profilesDirInput');
  try {
    const path = await desktopRequest('pickFolder', {
      initial: input?.value?.trim() || state.meta?.profilesDir || '',
      allowNewFolder: true,
      title: t('profilesDirModal.pickTitle')
    });
    if (path && input) {
      input.value = path;
      const err = document.getElementById('profilesDirError');
      if (err) {
        err.textContent = '';
        err.classList.add('hidden');
      }
    }
  } catch (e) {
    showToast(t('toast.openFolderFailed', { msg: e.message }), true);
  }
}

async function applyProfilesDirChange(pathOrNull) {
  const err = document.getElementById('profilesDirError');
  const submitBtn = document.getElementById('profilesDirSubmitBtn');
  const resetBtn = document.getElementById('profilesDirResetBtn');
  if (err) {
    err.textContent = '';
    err.classList.add('hidden');
  }

  if (!(await confirmLeaveDirty())) return;

  if (submitBtn) submitBtn.disabled = true;
  if (resetBtn) resetBtn.disabled = true;
  try {
    const res = await api('/api/settings/profiles-dir', {
      method: 'PUT',
      body: JSON.stringify({ path: pathOrNull })
    });
    applyMeta(res.meta);
    closeModal('profilesDirModal');

    state.selectedKey = null;
    state.flowSelection = null;
    state.doc = null;
    state.dirty = false;
    state.expandedFolders = null;
    try { localStorage.removeItem(PROFILE_EXPANDED_FOLDERS_KEY); } catch { /* ignore */ }

    await loadTree(true);
    await window.kitPipeline?.reloadPipelineList?.();
    renderProfilePipelines();
    if (state.view === 'history' || state.activeTab === 'history') {
      await loadHistory();
    }

    if (pathOrNull === null) {
      showToast(t('profilesDirModal.resetDone'));
    } else {
      showToast(t('profilesDirModal.changed', { path: res.meta?.profilesDir || pathOrNull }));
    }
  } catch (e) {
    if (err) {
      err.textContent = t('profilesDirModal.failed', { msg: e.message });
      err.classList.remove('hidden');
    } else {
      showToast(t('profilesDirModal.failed', { msg: e.message }), true);
    }
  } finally {
    if (submitBtn) submitBtn.disabled = false;
    if (resetBtn) resetBtn.disabled = false;
  }
}

async function submitProfilesDirModal(e) {
  e.preventDefault();
  const input = document.getElementById('profilesDirInput');
  const value = input?.value?.trim() || '';
  if (!value) return;
  await applyProfilesDirChange(value);
}

async function resetProfilesDirToDefault() {
  await applyProfilesDirChange(null);
}

function setupPopoverMenus() {
  // These menus are right-aligned to their button. When the header wraps, the button moves left and the menu would be cut off.
  document.addEventListener('toggle', e => {
    if (!e.target.matches?.('details.split-menu')) return;
    const pop = e.target.querySelector('.split-pop');
    pop.style.right = '';
    if (!e.target.open) return;
    const hidden = e.target.closest('.workspace').getBoundingClientRect().left + 8 - pop.getBoundingClientRect().left;
    if (hidden > 0) pop.style.right = `${-hidden}px`;
  }, true);
  document.addEventListener('click', e => {
    document.querySelectorAll('details.split-menu[open], details.settings-menu[open], details.meta-menu[open]').forEach(menu => {
      const insidePop = menu.contains(e.target);
      const onItem = e.target.closest?.('.split-item, .foot-pop-item');
      if (!insidePop || onItem) menu.open = false;
    });
  });
  document.addEventListener('keydown', e => {
    if (e.key !== 'Escape') return;
    document.querySelectorAll('details.split-menu[open], details.settings-menu[open], details.meta-menu[open]').forEach(menu => { menu.open = false; });
  });
}

async function init() {
  setupPopoverMenus();
  document.documentElement.classList.toggle('is-desktop', isDesktop);
  if (localStorage.getItem('decision.sidebarCollapsed') === '1') {
    document.getElementById('appShell').classList.add('sidebar-collapsed');
  }
  applyFlowCollapsedForMode(state.profileMode);
  document.addEventListener('keydown', e => {
    // Keys the chat drawer already handled (Ctrl+Enter sends the message) must not also run a decision.
    if (e.defaultPrevented || (e.key === 'Enter' && e.target?.closest?.('#chatDrawer'))) return;
    const cmd = runShortcut(e);
    if (cmd) {
      e.preventDefault();
      handleCommand(cmd);
    } else if (e.key === 'Escape' && !window.isImeComposing?.(e)) {
      const top = getTopOpenModal();
      if (top) {
        // This Esc is spent on the dialog; the full-size view behind it stays.
        e.preventDefault();
        closeModal(top.id);
        return;
      }
      if (!state.playAbort && !document.querySelector('.sidebar-open')) {
        if (state.flowSelection) clearFlowSelection(true);
        else if (state.flowFocused) toggleFlowFocus(false);
      }
      if (e.target.closest?.('#chatDrawer')) return;
      document.getElementById('appShell').classList.remove('sidebar-open');
    }
  });

  // Without an address to go to, start on Home. The first profile still loads behind it.
  const route = parseHash() || { view: 'home', key: '' };
  if (route.view === 'home') {
    showView('home');
    syncHash(true);
  } else if (route.view === 'profile') {
    state.sidebarList = 'profile';
    renderSidebarChrome();
    document.documentElement.classList.remove('is-booting'); // This screen shows its own loading state.
  }

  try {
    applyMeta(await api('/api/meta'));
    if (state.meta?.defaultMode) {
      setMode(state.meta.defaultMode, true);
    }
  } catch (e) {
    console.warn('Meta load failed', e);
  }
  loadModelSuggestions();
  loadProviderSettings();
  const navSeq = state.navSeq;
  await loadTree(true, route.view === 'profile' ? route.key : '');
  await window.ensurePipelineList?.();
  renderProfilePipelines();
  // The first suite run can take seconds; stay where the user went in the meantime.
  if (navSeq !== state.navSeq) return;
  if (route.view !== 'profile') await applyRoute(route);
  else if (state.view === 'profile') { // Not when another screen was opened while this was loading.
    showView('profile');
    syncHash(true);
  }
}

function setMode(mode, silent = false) {
  state.mode = mode === 'live' ? 'live' : 'mock';
  const isLive = state.mode === 'live';
  document.querySelectorAll('[data-mode-btn]').forEach(btn => {
    const on = btn.dataset.modeBtn === state.mode;
    btn.classList.toggle('active', on);
    btn.setAttribute('aria-pressed', String(on));
  });
  document.documentElement.classList.toggle('is-live', isLive);
  window.onPipelineProfileContextChanged?.();
  document.getElementById('runRow')?.classList.toggle('is-live', isLive);
  document.getElementById('liveModeNote')?.classList.toggle('hidden', !isLive);
  const runLabel = document.querySelector('#playRunBtn .btn-label');
  if (runLabel && !state.playAbort) runLabel.textContent = t(isLive ? 'run.live' : 'run.button');
  // Results from the other mode stay on screen, so the badges have to say where they came from.
  if (state.lastSuiteResult) {
    renderSuiteBadges();
    renderTestCasesTable(); // also enables or disables "rerun failed"
  }
  if (!silent) {
    loadModelSuggestions();
    showToast(t('toast.modeSwitched', { mode: state.mode.toUpperCase() }));
    // Live costs quota, so only the free Mock run starts by itself.
    if (!isLive && state.selectedKey) {
      runCurrentTests(true);
    }
  }
}

function isOtherMode(mode, than = state.mode) {
  return Boolean(mode && than) && String(mode).toLowerCase() !== String(than).toLowerCase();
}

/* Live calls Copilot, so switching always asks first. Tests run only if the user picks that choice. */
function requestMode(mode) {
  if (mode !== 'live' || state.mode === 'live') return setMode(mode);
  const n = state.view === 'profile' ? state.doc?.testSuite?.cases?.length || 0 : 0;
  openConfirmModal(t('mode.confirmLiveTitle'), t('mode.confirmLiveMessage'), () => setMode('live'), {
    okLabel: t('mode.confirmLiveOk'),
    okVariant: 'primary',
    ...(n ? {
      altLabel: t('mode.confirmLiveAndTest', { n }),
      altCallback: () => { setMode('live'); return runCurrentTests(); }
    } : {})
  });
}

function focusThresholdSlider() {
  if (state.flowFocused) toggleFlowFocus(false);
  toggleFlowCollapsed(false);
  const slider = document.getElementById('thresholdSlider');
  slider.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
  slider.focus({ preventScroll: true });
  flashElement(slider.closest('.threshold-control'));
}

async function loadTree(autoSelectFirst = false, preferredKey = '') {
  state.tree = await api('/api/tree');
  if (state.expandedFolders === null) {
    state.expandedFolders = new Set(collectFolderPaths(state.tree));
  }
  renderTree();

  if (autoSelectFirst && !state.selectedKey) {
    const first = (preferredKey && findProfileInTree(state.tree, preferredKey)) || findFirstProfile(state.tree);
    if (first) {
      await selectProfile(first.path, { force: true, keepView: true });
    } else {
      showEmptyState(true);
    }
  } else if (state.selectedKey && !findProfileInTree(state.tree, state.selectedKey)) {
    const first = findFirstProfile(state.tree);
    if (first) {
      await selectProfile(first.path, { force: true, keepView: true });
    } else {
      state.selectedKey = null;
      state.flowSelection = null;
      state.doc = null;
      showEmptyState(true);
    }
  } else if (state.selectedKey && !state.dirty) {
    // 外部 (Claude Code / Copilot MCP) で更新されたプロファイルを再読込
    await selectProfile(state.selectedKey, { keepView: true });
  }
  window.onPipelineProfileContextChanged?.();
}

function collectFolderPaths(nodes, acc = []) {
  for (const n of nodes) {
    if (n.kind === 'folder') {
      acc.push(n.path);
      collectFolderPaths(n.children || [], acc);
    }
  }
  return acc;
}

function findFirstProfile(nodes) {
  for (const n of nodes) {
    if (n.kind === 'profile') return n;
    if (n.children?.length) {
      const found = findFirstProfile(n.children);
      if (found) return found;
    }
  }
  return null;
}

function findProfileInTree(nodes, path) {
  for (const n of nodes) {
    if (n.kind === 'profile' && n.path === path) return n;
    if (n.children?.length) {
      const found = findProfileInTree(n.children, path);
      if (found) return found;
    }
  }
  return null;
}

function showEmptyState(empty) {
  state.profileEmpty = empty;
  const onProfile = state.view === 'profile';
  document.getElementById('emptyState').classList.toggle('hidden', !(onProfile && empty));
  document.getElementById('profileWorkspace').classList.toggle('hidden', !(onProfile && !empty));
}

/* ===== Views and hash routing: #/home, #/profile/<key>, #/use/<key>, #/pipeline/<key>, #/history, #/reviews, #/connectors,
   #/ask/<id>, #/learn/<id>, #/guard ===== */
function buildHash(view, key = '') {
  const tail = key ? '/' + key.split('/').map(encodeURIComponent).join('/') : '';
  return `#/${view}${tail}`;
}

function parseHash(hash = location.hash) {
  const m = /^#\/(home|profile|use|pipeline|history|reviews|connectors|ask|learn|guard)(?:\/(.+))?$/.exec(hash || '');
  if (!m) return null;
  let key = '';
  try { key = m[2] ? m[2].split('/').map(decodeURIComponent).join('/') : ''; } catch { key = m[2] || ''; }
  // A pipeline has two sides: #/use/<key> runs it, #/pipeline/<key> edits it. Without a key the remembered side is used.
  if (m[1] === 'use') return { view: 'pipeline', key, side: key ? 'use' : '' };
  return { view: m[1], key, side: m[1] === 'pipeline' && key ? 'edit' : '' };
}

function currentRouteHash() {
  if (state.view === 'pipeline') return buildHash(window.isUseSide?.() ? 'use' : 'pipeline', window.currentPipelineKey?.() || '');
  if (['home', 'history', 'reviews', 'connectors', 'guard'].includes(state.view)) return buildHash(state.view);
  if (state.view === 'ask' || state.view === 'learn') return buildHash(state.view, WORK_VIEWS[state.view].key());
  return buildHash('profile', state.selectedKey || '');
}

/* Screens that keep one piece of work each (or none): #/ask/<id>, #/learn/<id>. Their scripts fill in open and key. */
const WORK_VIEWS = {
  ask: { title: 'ask.nav', open: key => window.openAskView?.(key), key: () => window.askKey?.() || '' },
  learn: { title: 'learn.nav', open: key => window.openLearnView?.(key), key: () => window.learnKey?.() || '' },
  guard: { title: 'guard.nav', open: () => window.openGuardView?.(), key: () => '' }
};

function syncHash(replace = false) {
  const hash = currentRouteHash();
  if (location.hash === hash) return;
  if (replace) history.replaceState(null, '', hash);
  else history.pushState(null, '', hash);
}

/* Opening a pipeline from another screen: that screen stays, out of reach, until the pipeline's page is complete.
   Otherwise the empty editor, or the pipeline opened before, would show for a moment. When it takes long, a note takes its place. */
const ARRIVAL_LIMIT = 1500;
let arrival = null; // { from, timer, settled }

function beginArrival() {
  if (state.view === 'pipeline' && !document.getElementById('pipelineWorkspace').classList.contains('hidden')) {
    if (arrival) arrival.settled = false; // Another pipeline was chosen before the first one showed.
    return;
  }
  const area = document.querySelector('.workspace'), top = area.scrollTop;
  const from = document.documentElement.classList.contains('is-booting') ? null : [...area.children].find(el => el.getClientRects().length);
  const at = from?.getBoundingClientRect(), edge = area.getBoundingClientRect();
  const place = from && { top: at.top - edge.top + top, left: at.left - edge.left, width: at.width, height: at.height };
  showView('pipeline');
  document.getElementById('pipelineWorkspace').classList.add('is-arriving');
  if (from) {
    for (const k in place) from.style[k] = place[k] + 'px';
    from.classList.remove('hidden');
    from.classList.add('is-leaving');
    from.inert = true;
    area.scrollTop = top;
  }
  arrival = { from, settled: false, timer: setTimeout(waitForArrival, ARRIVAL_LIMIT) };
}

function waitForArrival() {
  if (!arrival) return;
  leaveScreen();
  document.getElementById('pipelineOpening').classList.remove('hidden');
}

/** The screen kept in place of the pipeline's page goes away. */
function leaveScreen() {
  const { from } = arrival;
  arrival.from = null;
  if (!from) return;
  for (const k of ['top', 'left', 'width', 'height']) from.style[k] = '';
  from.classList.remove('is-leaving');
  from.classList.add('hidden');
  from.inert = false;
}

function endArrival() {
  if (!arrival) return;
  clearTimeout(arrival.timer);
  leaveScreen();
  arrival = null;
  document.getElementById('pipelineOpening').classList.add('hidden');
  document.getElementById('pipelineWorkspace').classList.remove('is-arriving');
  document.querySelector('.workspace').scrollTop = 0;
}

/** Called whenever the pipeline's page was drawn; shows it once its side is chosen and complete. */
function settleArrival() {
  if (arrival?.settled && (window.isPipelineDrawn?.() ?? true)) endArrival();
}

async function openPipelineScreen(key, side, push) {
  beginArrival();
  try {
    if (push) syncHash(); // Opening a pipeline replaces the current entry; keep the screen we came from for Back.
    const opened = await window.openPipelineView?.(key);
    window.showPipelineSide?.(opened === false ? 'keep' : side);
    window.renderPipelineTree?.();
    return opened !== false;
  } finally {
    if (arrival) arrival.settled = true;
    settleArrival();
  }
}

function showView(view) {
  if (view !== 'pipeline') endArrival();
  const changed = state.view !== view;
  state.view = view;
  document.documentElement.classList.remove('is-booting');
  // A profile opened from its pipeline stays under it in the pipeline list.
  const underPipeline = view === 'profile' && state.sidebarList === 'pipeline' &&
    (state.openingFromPipeline || (state.pipelineOrigin && state.pipelineOrigin.profileKey === state.selectedKey));
  if ((view === 'profile' || view === 'pipeline') && view !== state.sidebarList && !underPipeline) {
    const search = document.getElementById('treeFilterInput');
    state.sidebarSearch[state.sidebarList] = search.value;
    state.sidebarList = view;
    search.value = state.sidebarSearch[view];
    sidebarSearchForced = false;
  }
  showEmptyState(state.profileEmpty);
  document.getElementById('pipelineWorkspace')?.classList.toggle('hidden', view !== 'pipeline');
  document.getElementById('homeWorkspace')?.classList.toggle('hidden', view !== 'home');
  document.getElementById('homeNavBtn')?.classList.toggle('active', view === 'home');
  document.getElementById('historyWorkspace')?.classList.toggle('hidden', view !== 'history');
  document.getElementById('historyNavBtn')?.classList.toggle('active', view === 'history');
  document.getElementById('reviewsWorkspace')?.classList.toggle('hidden', view !== 'reviews');
  document.getElementById('reviewsNavBtn')?.classList.toggle('active', view === 'reviews');
  document.getElementById('connectorsWorkspace')?.classList.toggle('hidden', view !== 'connectors');
  document.getElementById('connectorsNavBtn')?.classList.toggle('active', view === 'connectors');
  document.getElementById('integrationMenuBtn')?.classList.toggle('active', view === 'connectors' || view === 'guard');
  for (const v in WORK_VIEWS) {
    document.getElementById(v + 'Workspace')?.classList.toggle('hidden', view !== v);
    document.getElementById(v + 'NavBtn')?.classList.toggle('active', view === v);
  }
  renderSidebarChrome();
  if (view === 'profile' && state.doc) {
    const p = state.doc.profile;
    document.title = `${p.name || p.id} — Decision Studio`;
  } else if (view === 'home') {
    document.title = `${t('home.nav')} — Decision Studio`;
  } else if (view === 'history') {
    document.title = `${t('tools.historyAll')} — Decision Studio`;
  } else if (view === 'reviews') {
    document.title = `${t('rev.title')} — Decision Studio`;
  } else if (view === 'connectors') {
    document.title = `${t('con.title')} — Decision Studio`;
  } else if (WORK_VIEWS[view]) {
    document.title = `${t(WORK_VIEWS[view].title)} — Decision Studio`;
  }
  if (changed) document.querySelector('.workspace').scrollTop = 0;
  // The history panel is a single element shared by two hosts: move it to whichever one is visible.
  const panelHost = document.getElementById('historyPanel')?.parentElement?.id;
  if (view === 'history' && panelHost !== 'historyHostGlobal') mountHistory('global');
  else if (view === 'profile' && state.profileMode === 'history' && panelHost !== 'historyHostProfile') mountHistory('profile');
  window.renderChatContext?.();
  window.checkGuidedTourAutoStart?.();
  syncDesktopWindowState();
}

function renderSidebarChrome() {
  const list = state.sidebarList;
  document.getElementById('profileUsage').classList.toggle('hidden', list !== 'profile');
  document.querySelectorAll('[data-view-tab]').forEach(btn => {
    const on = btn.dataset.viewTab === list;
    btn.classList.toggle('active', on);
    btn.setAttribute('aria-selected', String(on));
  });
  document.getElementById('profileTreeHead').classList.toggle('hidden', list !== 'profile');
  document.getElementById('folderTree').classList.toggle('hidden', list !== 'profile');
  document.getElementById('pipelineTreeHead').classList.toggle('hidden', list !== 'pipeline');
  document.getElementById('pipelineTree').classList.toggle('hidden', list !== 'pipeline');
  const search = document.getElementById('treeFilterInput');
  const ph = t(list === 'pipeline' ? 'search.pipelinesPlaceholder' : 'search.placeholder');
  search.placeholder = ph;
  search.setAttribute('aria-label', ph);
  search.dataset.i18nPlaceholder = search.dataset.i18nAriaLabel = list === 'pipeline' ? 'search.pipelinesPlaceholder' : 'search.placeholder';
  renderSidebarList();
}

/* The search box earns its row only on a long list; Ctrl+K opens it anyway, and a typed
   filter keeps it open so the list is never filtered by a box nobody can see. */
let sidebarSearchForced = false;

function sidebarListCount() {
  if (state.sidebarList === 'pipeline') {
    const p = window.kitPipeline?.state;
    if (!p) return 0;
    const draft = p.initialized && !p.starting && !p.currentKey && !p.emptyState ? 1 : 0;
    return (p.pipelines?.length || 0) + draft;
  }
  const count = nodes => (nodes || []).reduce((n, node) => n + (node.kind === 'folder' ? count(node.children) : 1), 0);
  return count(state.tree);
}

function updateSidebarSearchVisibility() {
  const label = document.getElementById('sidebarSearch');
  const input = document.getElementById('treeFilterInput');
  if (!label || !input) return;
  label.classList.toggle('hidden', !(sidebarSearchForced || input.value.trim() !== '' || sidebarListCount() > 10));
}
window.updateSidebarSearchVisibility = updateSidebarSearchVisibility;

function onSidebarSearchInput(ev) {
  if (ev?.isComposing) return; // compositionend calls this again: nothing is redrawn while a word is being converted.
  renderSidebarList();
  updateSidebarSearchVisibility();
}

function onSidebarSearchBlur() {
  // Closing at once would move the list under the click that took the focus away.
  setTimeout(() => {
    if (document.activeElement === document.getElementById('treeFilterInput')) return;
    sidebarSearchForced = false;
    updateSidebarSearchVisibility();
  }, 200);
}

function renderSidebarList() {
  if (state.sidebarList === 'pipeline') window.renderPipelineTree?.();
  else renderTree();
}

/**
 * side: 'use' or 'edit' opens that side of the pipeline; left out, the side it was last used on.
 * opts.keepProfileDraft: leave unsaved profile edits in place without asking, for a visit that comes back to them.
 */
async function navigateTo(view, key = '', side = '', opts = {}) {
  const seq = ++state.navSeq;
  if (window.matchMedia('(max-width: 960px)').matches) document.getElementById('appShell').classList.remove('sidebar-open');
  if (!(await confirmLeaveView(view, opts)) || seq !== state.navSeq) return false;
  if (view === 'profile') {
    if (!key) state.pipelineOrigin = null; // The Profiles tab: leave the pipeline and show every profile.
    if (key && key !== state.selectedKey) {
      if (!(await selectProfile(key, { keepView: true })) || seq !== state.navSeq) return false;
    }
    showView('profile');
  } else if (view === 'pipeline') {
    if (!(await openPipelineScreen(key, side, true)) || seq !== state.navSeq) return false;
  } else if (view === 'home') {
    showView('home');
    window.openHomeView?.();
  } else if (view === 'history') {
    showView('history');
    mountHistory('global');
  } else if (view === 'reviews') {
    showView('reviews');
    window.openReviewsView?.();
  } else if (view === 'connectors') {
    showView('connectors');
    window.openConnectorsView?.();
  } else if (WORK_VIEWS[view]) {
    showView(view);
    await WORK_VIEWS[view].open(key);
    if (seq !== state.navSeq) return false;
  }
  syncHash();
  return true;
}

async function applyRoute(route) {
  if (!route) return;
  const seq = ++state.navSeq;
  if (!(await confirmLeaveView(route.view))) {
    if (seq === state.navSeq) syncHash(true);
    return;
  }
  if (seq !== state.navSeq) return;
  if (route.view === 'profile') {
    if (route.key && route.key !== state.selectedKey) {
      if (!(await selectProfile(route.key, { keepView: true }))) {
        if (seq === state.navSeq) syncHash(true);
        return;
      }
      if (seq !== state.navSeq) return;
    }
    showView('profile');
  } else if (route.view === 'pipeline') {
    await openPipelineScreen(route.key, route.side, false);
    if (seq !== state.navSeq) return;
  } else if (route.view === 'home') {
    showView('home');
    window.openHomeView?.();
  } else if (route.view === 'reviews') {
    showView('reviews');
    window.openReviewsView?.();
  } else if (route.view === 'connectors') {
    showView('connectors');
    window.openConnectorsView?.();
  } else if (WORK_VIEWS[route.view]) {
    showView(route.view);
    await WORK_VIEWS[route.view].open(route.key);
    if (seq !== state.navSeq) return;
  } else {
    showView('history');
    mountHistory('global');
  }
  syncHash(true);
}

window.addEventListener('popstate', () => applyRoute(parseHash()));
window.onPipelineSelectionChanged = () => {
  if (state.view === 'pipeline') syncHash(true);
  renderProfilePipelines();
  window.renderChatContext?.();
};

async function openProfileFromPipeline(profileKey, pipelineKey) {
  const opening = { profileKey, pipelineKey, entered: false };
  state.openingFromPipeline = opening;
  let opened = false;
  try {
    opened = await navigateTo('profile', profileKey);
  } finally {
    if (state.openingFromPipeline === opening) state.openingFromPipeline = null;
    else opened = false; // Another profile was chosen in the meantime.
  }
  // Already done by selectProfile, unless this profile was the open one.
  if (opened && !opening.entered) enterFromPipeline(opening);
}

/** The way back, the marked row and the Edit tab. Belongs to the profile's first paint: later it makes the page jump. */
function enterFromPipeline(opening) {
  opening.entered = true;
  state.pipelineOrigin = { key: opening.pipelineKey, profileKey: state.selectedKey };
  renderProfilePipelines();
  renderSidebarList(); // Marks the profile under its pipeline.
  switchMode('editor');
  window.renderChatContext?.();
}

function renderProfilePipelines() {
  const el = document.getElementById('profilePipelinesList');
  if (!el) return;
  const docs = state.selectedKey ? (window.pipelinesUsingProfile?.(state.selectedKey) || []) : [];
  const back = document.getElementById('pipelineOrigin');
  const origin = state.pipelineOrigin;
  const source = origin?.profileKey === state.selectedKey && docs.find(d => d.pipelineKey === origin?.key);
  if (!source) state.pipelineOrigin = null;
  back.classList.toggle('hidden', !source);
  back.textContent = source ? '← ' + (source.pipeline.name || source.pipelineKey) : '';
  back.title = source ? source.pipelineKey : '';
  el.innerHTML = !window.pipelineUsageKnown?.() ? esc(t('usage.unknown')) : docs.length
    ? docs.map(doc => `<button class="link-btn" type="button" onclick="navigateTo('pipeline', '${jsAttr(esc(doc.pipelineKey))}')">${esc(doc.pipeline?.name || doc.pipelineKey)} ↗</button>`).join('')
    : `<span class="muted small">${esc(t('meta.pipelinesNone'))}</span>`;
  renderProfileUsedBy(docs);
}

/* The line under the profile name. The full list stays in Details. */
const USED_BY_SHOWN = 3;
function renderProfileUsedBy(docs) {
  const el = document.getElementById('profileUsedBy');
  const known = !!state.selectedKey && !!window.pipelineUsageKnown?.();
  el.classList.toggle('hidden', !known);
  if (!known) { el.innerHTML = ''; return; }
  if (!docs.length) {
    el.innerHTML = `<span>${esc(t('usedBy.none'))}</span><button class="link-btn" type="button" onclick="newPipelineForProfile(state.selectedKey)">${esc(t('usedBy.create'))}</button>`;
    return;
  }
  const links = docs.slice(0, USED_BY_SHOWN).map(doc => {
    const name = doc.pipeline?.name || doc.pipelineKey;
    return `<button class="link-btn" type="button" title="${esc(name)}&#10;${esc(doc.pipelineKey)}" onclick="navigateTo('pipeline', '${jsAttr(esc(doc.pipelineKey))}')">${esc(name)}</button>`;
  }).join('');
  const rest = docs.length - USED_BY_SHOWN;
  el.innerHTML = `<span>${esc(t('usedBy.label'))}</span>${links}` + (rest > 0
    ? `<button class="link-btn used-by-more" type="button" onclick="event.stopPropagation(); document.querySelector('.profile-meta').open = true">${esc(t('usedBy.more', { count: rest }))}</button>` : '');
}

const svgIcon = (body, size = 15) => `<svg viewBox="0 0 20 20" width="${size}" height="${size}" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${body}</svg>`;
const TREE_ICONS = {
  // Same drawings as the Pipelines / Profiles tabs in index.html, which act as the legend. Folders have no icon.
  pipeline: svgIcon('<circle cx="4.5" cy="15.5" r="1.8"></circle><circle cx="15.5" cy="4.5" r="1.8"></circle><path d="M9 15.5h4.5a2.75 2.75 0 000-5.5h-7a2.75 2.75 0 010-5.5H11"></path>', 13),
  profile: svgIcon('<path d="M2 5.5L4.2 7.7 8 3.2"></path><path d="M2 14L4.2 16.2 8 11.7"></path><path d="M11.5 5.8H18M11.5 14.3H18"></path>'),
  link: svgIcon('<path d="M8.5 11.5l3-3"></path><path d="M7.2 13.6l-1.3 1.3a2.2 2.2 0 01-3.1-3.1l2.1-2.1a2.2 2.2 0 013.1 0"></path><path d="M12.8 6.4l1.3-1.3a2.2 2.2 0 013.1 3.1l-2.1 2.1a2.2 2.2 0 01-3.1 0"></path>', 12),
  chevron: svgIcon('<path d="M7.5 5.5L12 10l-4.5 4.5"></path>', 12),
  plus: svgIcon('<path d="M10 4.5v11M4.5 10h11"></path>', 14),
  folderPlus: svgIcon('<path d="M2.5 6.5a2 2 0 012-2h3.2l1.8 2h6a2 2 0 012 2v6a2 2 0 01-2 2h-11a2 2 0 01-2-2z"></path><path d="M10 9.5v4M8 11.5h4"></path>', 14),
  pencil: svgIcon('<path d="M13.5 3.8l2.7 2.7L7 15.7l-3.4.7.7-3.4z"></path>', 14),
  copy: svgIcon('<rect x="6.5" y="6.5" width="10" height="10" rx="2"></rect><path d="M13.5 6.5V5a1.5 1.5 0 00-1.5-1.5H5A1.5 1.5 0 003.5 5v7A1.5 1.5 0 005 13.5h1.5"></path>', 14),
  move: svgIcon('<path d="M3.5 10h11M11 6.5l3.5 3.5-3.5 3.5"></path>', 14),
  trash: svgIcon('<path d="M4 6h12M8 6V4.5h4V6M5.5 6l.7 9.5a1.5 1.5 0 001.5 1.4h4.6a1.5 1.5 0 001.5-1.4L14.5 6"></path>', 14)
};

function renderTreeTestBadge(node) {
  const count = Number(node.testCaseCount) || 0;
  const status = state.suiteStatusByKey?.[node.path];
  let cls = '';
  let statusText = '';
  if (status) {
    cls = status.failed > 0 ? 'is-fail' : status.warned > 0 ? 'is-warn' : 'is-pass';
    statusText = t('tree.lastResult', { passed: status.passed, warned: status.warned, failed: status.failed });
  }
  return `<span class="tree-meta tree-test-badge ${cls}" title="${esc(t('tree.testBadgeTitle', { count, status: statusText }))}"><span class="tree-test-dot"></span>${count}</span>`;
}

function recordSuiteStatus(key, res) {
  if (!key || !res) return;
  state.suiteStatusByKey = state.suiteStatusByKey || {};
  state.suiteStatusByKey[key] = {
    passed: res.passed || 0,
    warned: res.warned || 0,
    failed: (res.failed || 0) + (res.errors || 0)
  };
}

function renderTree() {
  const filter = (document.getElementById('treeFilterInput').value || '').trim().toLowerCase();
  const container = document.getElementById('folderTree');
  const usage = document.getElementById('profileUsage');
  usage.disabled = !window.pipelineUsageKnown?.();
  const mode = usage.disabled ? 'all' : usage.value;
  function filterUsage(nodes) {
    return nodes.flatMap(node => {
      if (node.kind !== 'folder') return Boolean(pipelinesUsingProfile(node.path).length) === (mode === 'used') ? [node] : [];
      const children = filterUsage(node.children || []);
      return children.length ? [{ ...node, children }] : [];
    });
  }
  const nodes = mode === 'all' ? state.tree : filterUsage(state.tree);
  container.innerHTML = renderTreeNodes(nodes, 0, filter) ||
    `<div class="muted small" style="padding:14px;">${esc(t('tree.noMatch'))}</div>`;
  updateSidebarSearchVisibility();
}

function nodeMatchesFilter(node, filter) {
  if (!filter) return true;
  if (node.name.toLowerCase().includes(filter) || node.path.toLowerCase().includes(filter)) return true;
  if (node.kind === 'folder') {
    return (node.children || []).some(c => nodeMatchesFilter(c, filter));
  }
  return false;
}

function usageBadge(key) {
  if (!window.pipelineUsageKnown?.()) return '';
  const docs = pipelinesUsingProfile(key);
  const used = docs.length > 0;
  const label = used ? t('usage.count', { count: docs.length }) : t('usage.unused');
  const detail = docs.map(d => d.pipelineKey).join('\n');
  return `<span class="tree-meta tree-usage ${used ? 'is-used' : 'is-unused'}" role="img" title="${esc(detail ? `${label}\n${detail}` : label)}" aria-label="${esc(label)}">${TREE_ICONS.link}</span>`;
}

function renderTreeNodes(nodes, depth, filter) {
  let html = '';
  for (const node of nodes) {
    if (!nodeMatchesFilter(node, filter)) continue;
    const indent = depth * 14 + 8;

    if (node.kind === 'folder') {
      const expanded = filter ? true : (state.expandedFolders ? state.expandedFolders.has(node.path) : true);
      const safePath = esc(node.path);
      html += `
        <div class="tree-item tree-folder" style="padding-left:${indent}px;" role="treeitem" tabindex="0" aria-expanded="${expanded}"
             data-tree-kind="folder" data-tree-path="${safePath}"
             onclick="toggleFolder('${jsAttr(safePath)}')">
          <span class="tree-caret ${expanded ? 'is-open' : ''}" aria-hidden="true">${TREE_ICONS.chevron}</span>
          <span class="tree-label" title="${esc(node.name)}">${esc(node.name)}</span>
          <span class="tree-row-actions" onclick="event.stopPropagation()">
            <button class="tree-mini-btn" title="${esc(t('tree.newProfileInFolder'))}" aria-label="${esc(t('tree.newProfileInFolder'))}" onclick="openNewProfileModal('${jsAttr(safePath)}')">${TREE_ICONS.plus}</button>
            <button class="tree-mini-btn" title="${esc(t('tree.newSubfolder'))}" aria-label="${esc(t('tree.newSubfolder'))}" onclick="openCreateFolderModal('${jsAttr(safePath)}')">${TREE_ICONS.folderPlus}</button>
            <button class="tree-mini-btn" title="${esc(t('tree.renameFolder'))}" aria-label="${esc(t('tree.renameFolder'))}" onclick="openRenameFolderModal('${jsAttr(safePath)}')">${TREE_ICONS.pencil}</button>
            <button class="tree-mini-btn" title="${esc(t('tree.deleteFolder'))}" aria-label="${esc(t('tree.deleteFolder'))}" onclick="confirmDeleteFolder('${jsAttr(safePath)}')">${TREE_ICONS.trash}</button>
          </span>
        </div>
      `;
      if (expanded && node.children?.length) {
        html += renderTreeNodes(node.children, depth + 1, filter);
      }
    } else {
      const selected = state.selectedKey === node.path;
      const safePath = esc(node.path);
      html += `
        <div class="tree-item ${selected ? 'selected' : ''}" style="padding-left:${indent}px;" role="treeitem" tabindex="0" aria-selected="${selected}"
             data-tree-kind="profile" data-tree-path="${safePath}"
             onclick="selectProfile('${jsAttr(safePath)}')">
          <span class="tree-icon tree-icon-profile" aria-hidden="true">${TREE_ICONS.profile}</span>
          <span class="tree-label" title="${esc(node.name)}&#10;${esc(node.path)}">${esc(node.name)}</span>
          ${usageBadge(node.path)}
          ${renderTreeTestBadge(node)}
          <span class="tree-row-actions" onclick="event.stopPropagation()">
            <button class="tree-mini-btn" title="${esc(t('common.duplicate'))}" aria-label="${esc(t('common.duplicate'))}" onclick="openDuplicateProfileModal('${jsAttr(safePath)}')">${TREE_ICONS.copy}</button>
            <button class="tree-mini-btn" title="${esc(t('tree.move'))}" aria-label="${esc(t('tree.move'))}" onclick="openMoveProfileModal('${jsAttr(safePath)}')">${TREE_ICONS.move}</button>
            <button class="tree-mini-btn" title="${esc(t('common.delete'))}" aria-label="${esc(t('common.delete'))}" onclick="confirmDeleteProfile('${jsAttr(safePath)}')">${TREE_ICONS.trash}</button>
          </span>
        </div>
      `;
    }
  }
  return html;
}

function toggleFolder(path) {
  if (!state.expandedFolders) {
    state.expandedFolders = new Set(collectFolderPaths(state.tree));
  }
  if (state.expandedFolders.has(path)) {
    state.expandedFolders.delete(path);
  } else {
    state.expandedFolders.add(path);
  }
  saveExpandedProfileFolders();
  renderTree();
}

/* Modal-based Folder & Profile Management (No browser prompt/confirm) */
function openCreateFolderModal(parentPath, scope = 'profile') {
  state.folderModalMode = 'create';
  state.folderModalScope = scope;
  state.folderModalSource = parentPath || '';
  setI18nText(document.getElementById('folderModalTitle'), 'folder.createTitle');
  setI18nText(document.getElementById('folderModalLabel'), 'folder.createLabel');
  setI18nText(document.getElementById('folderModalSubmit'), 'common.create');
  const input = document.getElementById('folderModalInput');
  input.value = parentPath ? `${parentPath}/new-folder` : (scope === 'pipeline' ? 'new-folder' : 'daily-ops/new-case');
  document.getElementById('folderModal').classList.remove('hidden');
  setTimeout(() => { input.focus(); input.select(); }, 20);
}

function openRenameFolderModal(sourcePath, scope = 'profile') {
  state.folderModalMode = 'rename';
  state.folderModalScope = scope;
  state.folderModalSource = sourcePath;
  setI18nText(document.getElementById('folderModalTitle'), 'folder.renameTitle');
  setI18nText(document.getElementById('folderModalLabel'), 'folder.renameLabel');
  setI18nText(document.getElementById('folderModalSubmit'), 'folder.rename');
  const input = document.getElementById('folderModalInput');
  input.value = sourcePath;
  document.getElementById('folderModal').classList.remove('hidden');
  setTimeout(() => { input.focus(); input.select(); }, 20);
}

async function submitFolderModal(e) {
  e.preventDefault();
  const val = document.getElementById('folderModalInput').value.trim();
  if (!val) return;
  try {
    if (state.folderModalScope === 'pipeline') {
      if (state.folderModalMode === 'rename' && val === state.folderModalSource) {
        closeModal('folderModal');
        return;
      }
      const path = await submitPipelineFolderChange(state.folderModalMode, state.folderModalSource, val);
      closeModal('folderModal');
      showToast(t(state.folderModalMode === 'create' ? 'toast.folderCreated' : 'toast.folderRenamed', { path }));
      return;
    }
    if (state.folderModalMode === 'create') {
      const res = await api('/api/folders', { method: 'POST', body: JSON.stringify({ path: val }) });
      state.tree = res.tree;
      // Open every parent too, or "team/inbox" stays hidden under a collapsed "team".
      if (!state.expandedFolders) state.expandedFolders = new Set(collectFolderPaths(state.tree));
      const parts = res.path.split('/');
      for (let i = 1; i <= parts.length; i++) state.expandedFolders.add(parts.slice(0, i).join('/'));
      saveExpandedProfileFolders();
      renderTree();
      closeModal('folderModal');
      showToast(t('toast.folderCreated', { path: res.path }));
    } else {
      if (val === state.folderModalSource) {
        closeModal('folderModal');
        return;
      }
      const res = await api('/api/folders/rename', {
        method: 'POST',
        body: JSON.stringify({ sourcePath: state.folderModalSource, targetPath: val })
      });
      state.tree = res.tree;
      if (!state.expandedFolders) state.expandedFolders = new Set(collectFolderPaths(state.tree));
      state.expandedFolders.delete(state.folderModalSource);
      state.expandedFolders.add(res.path);
      saveExpandedProfileFolders();
      if (state.selectedKey && state.selectedKey.startsWith(state.folderModalSource + '/')) {
        state.selectedKey = res.path + state.selectedKey.slice(state.folderModalSource.length);
        // The open profile moved with its folder: later saves must go to the new file, not recreate the old one.
        if (state.doc) {
          state.doc.profileKey = state.selectedKey;
          document.getElementById('headerBreadcrumb').textContent = state.selectedKey;
          renderProfileHeader();
          if (state.view === 'profile') syncHash(true);
        }
      }
      renderTree();
      closeModal('folderModal');
      showToast(t('toast.folderRenamed', { path: res.path }));
    }
  } catch (err) {
    showToast(err.message, true);
  }
}

function confirmDeleteFolder(path, scope = 'profile') {
  openConfirmModal(
    t('folder.deleteTitle', { path }),
    t(scope === 'pipeline' ? 'pipe.folderDeleteMessage' : 'folder.deleteMessage', { path }),
    async () => {
      if (scope === 'pipeline') {
        await deletePipelineFolder(path);
        showToast(t('toast.folderDeleted', { path }));
        return;
      }
      await api(`/api/folders?path=${encodeURIComponent(path)}&recursive=true`, { method: 'DELETE' });
      await loadTree(true);
      showToast(t('toast.folderDeleted', { path }));
    },
    { okLabel: t('folder.deleteOk'), destructive: true }
  );
}

function openNewProfileModal(defaultFolder = '') {
  state.selectedTemplateId = 'safety-gate';
  state.newProfIdTouched = false;
  renderTemplatePicker();

  const folders = collectFolderPaths(state.tree);
  const select = document.getElementById('newProfFolderSelect');
  const opts = folders.map(f => `<option value="${esc(f)}">${esc(f)}/</option>`);
  opts.push(`<option value="__new__" data-i18n="newProfile.newFolderOption">${esc(t('newProfile.newFolderOption'))}</option>`);
  if (!folders.length) {
    opts.unshift(`<option value="general">general/</option>`);
  }
  select.innerHTML = opts.join('');
  if (defaultFolder && folders.includes(defaultFolder)) {
    select.value = defaultFolder;
  } else if (folders.length) {
    select.value = folders[0];
  } else {
    select.value = 'general';
  }
  document.getElementById('newProfCustomFolderWrap').classList.add('hidden');
  document.getElementById('newProfCustomFolder').value = defaultFolder ? `${defaultFolder}/sub` : '';
  document.getElementById('newProfName').value = '';
  document.getElementById('newProfId').value = '';
  document.getElementById('newProfDesc').value = '';
  document.getElementById('newProfileModal').classList.remove('hidden');
  setTimeout(() => document.getElementById('newProfName').focus(), 20);
}

function renderTemplatePicker() {
  const el = document.getElementById('templatePicker');
  el.innerHTML = PROFILE_TEMPLATES.map(tp => `
    <button type="button" class="template-card ${state.selectedTemplateId === tp.id ? 'selected' : ''}"
            onclick="selectProfileTemplate('${tp.id}')">
      <div class="template-card-title">
        <span>${esc(tp.title)}</span>
        <span class="chip">${esc(tp.badge)}</span>
      </div>
      <div class="template-card-desc">${esc(tp.desc)}</div>
    </button>
  `).join('');
}

function selectProfileTemplate(templateId) {
  state.selectedTemplateId = templateId;
  renderTemplatePicker();
}

function onNewProfFolderSelectChange() {
  const isNew = document.getElementById('newProfFolderSelect').value === '__new__';
  document.getElementById('newProfCustomFolderWrap').classList.toggle('hidden', !isNew);
  if (isNew) {
    setTimeout(() => document.getElementById('newProfCustomFolder').focus(), 20);
  }
}

function slugifyId(name) {
  const ascii = String(name || '')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '');
  if (ascii.length >= 2) return ascii;
  const tpl = state.selectedTemplateId || 'decision';
  return `${tpl}-${Date.now().toString(36).slice(-4)}`;
}

function onNewProfNameInput() {
  if (state.newProfIdTouched) return;
  const name = document.getElementById('newProfName').value.trim();
  if (!name) {
    document.getElementById('newProfId').value = '';
    return;
  }
  document.getElementById('newProfId').value = slugifyId(name);
}

async function submitNewProfileModal(e) {
  e.preventDefault();
  const folderSelectVal = document.getElementById('newProfFolderSelect').value;
  const folder = (folderSelectVal === '__new__'
    ? document.getElementById('newProfCustomFolder').value
    : folderSelectVal).trim().replace(/\\/g, '/').replace(/^\/+|\/+$/g, '');
  const name = document.getElementById('newProfName').value.trim();
  const id = document.getElementById('newProfId').value.trim().replace(/[^a-zA-Z0-9_-]+/g, '-').replace(/^-+|-+$/g, '');
  const desc = document.getElementById('newProfDesc').value.trim();

  if (!id) {
    showToast(t('toast.fileIdRequired'), true);
    return;
  }

  const cleanKey = folder ? `${folder}/${id}` : id;
  const tpl = PROFILE_TEMPLATES.find(tp => tp.id === state.selectedTemplateId) || PROFILE_TEMPLATES[0];
  const { profile, testSuite } = tpl.build(id, name, desc);

  try {
    await api(`/api/profiles/${encodeKeyPath(cleanKey)}`, {
      method: 'PUT',
      body: JSON.stringify({ profile, testSuite })
    });
    closeModal('newProfileModal');
    await loadTree(false);
    await selectProfile(cleanKey);
    switchTab('editor');
    showToast(t('toast.createdFromTemplate', { key: cleanKey }));
  } catch (err) {
    showToast(err.message, true);
  }
}

function openTransferProfileModal(mode, sourceKey, scope = 'profile') {
  state.transferMode = mode;
  state.transferScope = scope;
  state.transferSourceKey = sourceKey;
  const parts = sourceKey.split('/');
  const curId = parts.pop();
  const curFolder = parts.join('/');

  const isPipe = scope === 'pipeline';
  setI18nText(document.getElementById('transferModalTitle'), mode === 'duplicate'
    ? (isPipe ? 'pipe.transferTitleDuplicate' : 'transfer.titleDuplicate')
    : (isPipe ? 'pipe.transferTitleMove' : 'transfer.titleMove'));
  setI18nText(document.getElementById('transferModalSubmit'), mode === 'duplicate' ? 'transfer.duplicate' : 'transfer.move');
  const newIdLabel = document.querySelector('#transferProfileModal [data-i18n="transfer.newId"], #transferProfileModal [data-i18n="pipe.transferNewId"]');
  if (newIdLabel) setI18nText(newIdLabel, isPipe ? 'pipe.transferNewId' : 'transfer.newId');
  document.getElementById('transferSourceHint').textContent = t(isPipe ? 'pipe.transferSource' : 'transfer.source', { key: sourceKey });

  const folders = scope === 'pipeline' ? collectPipelineFolderPaths() : collectFolderPaths(state.tree);
  const select = document.getElementById('transferFolderSelect');
  const opts = [`<option value="" data-i18n="transfer.root">${esc(t('transfer.root'))}</option>`, ...folders.map(f => `<option value="${esc(f)}">${esc(f)}/</option>`)];
  select.innerHTML = opts.join('');
  select.value = folders.includes(curFolder) ? curFolder : '';

  const idInput = document.getElementById('transferNewId');
  idInput.value = mode === 'duplicate' ? `${curId}-copy` : curId;
  document.getElementById('transferProfileModal').classList.remove('hidden');
  setTimeout(() => { idInput.focus(); idInput.select(); }, 20);
}

function openDuplicateProfileModal(sourceKey) { openTransferProfileModal('duplicate', sourceKey); }
function openMoveProfileModal(sourceKey) { openTransferProfileModal('move', sourceKey); }

async function submitTransferProfileModal(e) {
  e.preventDefault();
  const folder = document.getElementById('transferFolderSelect').value.trim();
  const newId = document.getElementById('transferNewId').value.trim().replace(/^\/+|\/+$/g, '');
  if (!newId) return;
  const targetKey = folder ? `${folder}/${newId}` : newId;
  if (targetKey === state.transferSourceKey) {
    closeModal('transferProfileModal');
    return;
  }

  try {
    if (state.transferScope === 'pipeline') {
      const key = await submitPipelineTransfer(state.transferMode, state.transferSourceKey, targetKey);
      closeModal('transferProfileModal');
      if (key) showToast(t(state.transferMode === 'duplicate' ? 'toast.duplicated' : 'toast.moved', { key }));
      return;
    }
    const endpoint = state.transferMode === 'duplicate' ? '/api/profiles/duplicate' : '/api/profiles/move';
    // Moving the open profile while it has unsaved edits: the draft moves with it. Without this, the
    // "save and leave" prompt would write the draft back to the old key and bring the old file back.
    const movingOpenDraft = state.transferMode === 'move' && state.dirty && state.doc?.profileKey === state.transferSourceKey;
    const res = await api(endpoint, {
      method: 'POST',
      body: JSON.stringify({ sourceKey: state.transferSourceKey, targetKey })
    });
    state.tree = res.tree;
    if (movingOpenDraft) {
      state.selectedKey = state.doc.profileKey = res.document.profileKey;
      document.getElementById('headerBreadcrumb').textContent = state.selectedKey;
      renderTree();
      renderProfileHeader();
      if (state.view === 'profile') syncHash(true);
      closeModal('transferProfileModal');
      showToast(t('toast.moved', { key: res.document.profileKey }));
      return;
    }
    renderTree();
    closeModal('transferProfileModal');
    await selectProfile(res.document.profileKey);
    showToast(t(state.transferMode === 'duplicate' ? 'toast.duplicated' : 'toast.moved', { key: res.document.profileKey }));
  } catch (err) {
    showToast(err.message, true);
  }
}

function confirmDeleteProfile(key) {
  openConfirmModal(
    t('profile.deleteTitle', { key }),
    t('profile.deleteMessage'),
    async () => {
      await api(`/api/profiles/${encodeKeyPath(key)}`, { method: 'DELETE' });
      if (state.selectedKey === key) state.selectedKey = null;
      await loadTree(true);
      showToast(t('toast.deleted', { key }));
    },
    { destructive: true }
  );
}

function openConfirmModal(title, message, callback, opts = {}) {
  if (state.confirmOnCancel) {
    const prevCancel = state.confirmOnCancel;
    state.confirmOnCancel = null;
    prevCancel();
  }
  state.confirmCallback = callback;
  state.confirmAltCallback = opts.altCallback || null;
  state.confirmOnCancel = opts.onCancel || null;
  document.getElementById('confirmModalTitle').removeAttribute('data-i18n');
  document.getElementById('confirmModalTitle').textContent = title;
  const msgEl = document.getElementById('confirmModalMessage');
  if (opts.html) msgEl.innerHTML = opts.html;
  else msgEl.textContent = message;
  document.getElementById('confirmModal').querySelector('.modal-dialog')
    .classList.toggle('modal-lg', Boolean(opts.wide));
  const okBtn = document.getElementById('confirmModalOkBtn');
  okBtn.removeAttribute('data-i18n');
  okBtn.textContent = opts.okLabel || t('confirm.delete');
  okBtn.className = `btn btn-${opts.okVariant || 'danger'}`;
  okBtn.disabled = false; // A dialog that turned it off may have been closed that way.
  const altBtn = document.getElementById('confirmModalAltBtn');
  if (altBtn) {
    altBtn.textContent = opts.altLabel || '';
    altBtn.classList.toggle('hidden', !opts.altLabel);
  }
  document.getElementById('confirmModal').classList.remove('hidden');
  // A deletion opens with Cancel chosen, so Enter (or a held Enter) cannot confirm it.
  // Sending and saving keep the old behaviour: the button that goes on is chosen.
  const first = opts.destructive ? document.getElementById('confirmModalCancelBtn') : okBtn;
  setTimeout(() => first.focus(), 20);
}

function cancelConfirmModal() {
  const onCancel = state.confirmOnCancel;
  state.confirmCallback = null;
  state.confirmAltCallback = null;
  state.confirmOnCancel = null;
  closeModal('confirmModal');
  if (onCancel) onCancel();
}

async function executeConfirmModal(useAlt = false) {
  const cb = useAlt ? state.confirmAltCallback : state.confirmCallback;
  state.confirmCallback = null;
  state.confirmAltCallback = null;
  state.confirmOnCancel = null;
  closeModal('confirmModal');
  if (!cb) return;
  try {
    await cb();
  } catch (err) {
    showToast(err.message, true);
  }
}

// Holding Enter down must not press through the dialog into whatever is behind it.
document.getElementById('confirmModal').addEventListener('keydown', e => {
  if (e.repeat && e.key === 'Enter') e.preventDefault();
});

new MutationObserver(() => {
  const modal = document.getElementById('confirmModal');
  if (modal?.classList.contains('hidden') && state.confirmOnCancel) cancelConfirmModal();
}).observe(document.getElementById('confirmModal'), { attributes: true, attributeFilter: ['class'] });

async function selectProfile(key, opts = {}) {
  const seq = ++state.profileSeq;
  if (!opts.force && state.dirty && state.doc) {
    if (key === state.selectedKey) {
      if (!opts.keepView) navigateTo('profile');
      return true;
    }
    if (!(await confirmLeaveDirty()) || seq !== state.profileSeq) return false;
  }
  try {
    const doc = await api(`/api/profiles/${encodeKeyPath(key)}`);
    if (seq !== state.profileSeq) return false;
    state.flowSelection = null;
    state.previewSeq++;
    if (state.selectedKey !== doc.profileKey) showProfileStep(1);
    state.selectedKey = doc.profileKey;
    state.doc = doc;
    state.selectedCaseIndex = 0;
    state.lastExecution = null;
    state.lastSuiteResult = null;
    state.suiteInputs = [];
    document.getElementById('gateImpact').open = false;
    markDirty(false);
    showEmptyState(false);

    document.getElementById('headerBreadcrumb').textContent = doc.profileKey;
    renderTree();
    renderProfileHeader();
    populateEditorForm();
    renderTestCasesTable();

    const firstCase = doc.testSuite?.cases?.[0];
    if (firstCase) {
      document.getElementById('playContextKind').value = firstCase.contextKind || 'text';
      document.getElementById('playContextText').value = firstCase.contextText || '';
    } else {
      document.getElementById('playContextText').value = '';
    }

    renderQuickTestButtons();
    renderSuiteBadges();
    renderFlowDiagram();
    renderExecutionSummary();
    window.onPipelineProfileContextChanged?.();
    if (state.openingFromPipeline?.profileKey === key) enterFromPipeline(state.openingFromPipeline);
    if (state.view === 'profile' && state.profileMode === 'history') mountHistory('profile');
    if (!opts.keepView) showView('profile');
    if (state.view === 'profile') syncHash(Boolean(opts.keepView));
    await autoRunTests();
    return true;
  } catch (e) {
    if (seq !== state.profileSeq) return false;
    showToast(t('toast.profileLoadError', { msg: e.message }), true);
    return false;
  }
}

function renderProfileHeader() {
  renderProfilePipelines();
  if (!state.doc) return;
  const p = state.doc.profile;
  document.getElementById('profileTitle').textContent = p.name || p.id;
  document.title = `${p.name || p.id} — Decision Studio`;
  syncDesktopWindowState();
  document.getElementById('profileKeyChip').textContent = `${state.doc.profileKey}.decision.json`;
  document.getElementById('mcpChip').textContent = `MCP: run_decision_profile("${state.doc.profileKey}")`;
  document.getElementById('profileDesc').textContent = p.description || '';
  document.getElementById('testsProfileKey').textContent = `${state.doc.profileKey}.tests.json`;
  document.getElementById('tabTestCount').textContent = String(state.doc.testSuite?.cases?.length || 0);

  const th = Number(p.threshold ?? 0.75);
  const wb = Number(p.warnBand ?? 0.15);
  document.getElementById('thresholdSlider').value = th.toFixed(2);
  document.getElementById('thresholdValue').textContent = th.toFixed(2);
  document.getElementById('warnBandHint').textContent = `warn ≥ ${Math.max(0, th - wb).toFixed(2)}`;
  renderThresholdDraftHint();
  refreshProfileRawJson();
}

// An unapplied draft typed in the JSON tab belongs to one profile; it must survive other re-renders.
function profileJsonDraftActive() {
  const d = state.profileJsonDraft;
  if (!d) return false;
  if (d.key !== state.doc?.profileKey) { state.profileJsonDraft = null; return false; }
  return true;
}

// Keep the JSON tab text in step with the profile, unless the user is holding an unapplied draft there.
function refreshProfileRawJson() {
  if (!state.doc || profileJsonDraftActive()) return;
  const rawEl = document.getElementById('profileRawJson');
  if (!rawEl) return;
  const text = JSON.stringify(state.doc.profile, null, 2);
  if (rawEl.tagName === 'TEXTAREA') {
    if (rawEl.value !== text) rawEl.value = text;
  } else {
    rawEl.textContent = text;
  }
  // The text now matches the profile: drop the verdict about the previous text.
  clearTimeout(profileJsonValidateTimer);
  const statusEl = document.getElementById('profileJsonStatus');
  if (statusEl) {
    statusEl.textContent = '';
    statusEl.className = 'json-status';
  }
  const applyButton = document.getElementById('applyProfileJsonBtn');
  if (applyButton) applyButton.disabled = false;
}

function onThresholdInput(val) {
  if (!state.doc) return;
  const num = Number(val);
  state.doc.profile.threshold = num;
  document.getElementById('thresholdValue').textContent = num.toFixed(2);
  const wb = Number(state.doc.profile.warnBand ?? 0.15);
  document.getElementById('warnBandHint').textContent = `warn ≥ ${Math.max(0, num - wb).toFixed(2)}`;
  const editTh = document.getElementById('editThreshold');
  const editThRange = document.getElementById('editThresholdRange');
  if (editTh) editTh.value = num.toFixed(2);
  if (editThRange) editThRange.value = num.toFixed(2);
  renderProfileHeader();
  renderRoutesEditor();
  markDirty(true);
  updateWarnPreviewText(num, wb);
  scheduleGatePreview();
}

function gateChanged() {
  const p = state.doc?.profile, saved = state.savedProfile;
  return !!p && !!saved && (p.threshold !== saved.threshold || p.warnBand !== saved.warnBand);
}

function caseInput(tc) {
  return JSON.stringify([tc.id, tc.contextKind, tc.contextText, tc.mockAnswers]);
}

function scheduleGatePreview() {
  const seq = ++state.previewSeq;
  clearTimeout(state.previewTimer);
  state.previewTimer = setTimeout(() => previewGate(seq), 90);
}

async function previewGate(seq) {
  if (!state.doc || seq !== state.previewSeq) return;
  const suite = state.lastSuiteResult;
  const rows = [];
  const targets = [];
  const current = state.lastExecution;
  const cases = state.doc.testSuite?.cases || [];
  // Send only fixed answers and expectations, never the input text.
  function add(exec, test, result) {
    if (!exec || exec.errorKind) return;
    rows.push({ answers: exec.answers, test, inputValues: exec.inputValues || null });
    targets.push({ exec, result });
  }
  cases.forEach((tc, i) => {
    const result = suite?.cases[i];
    if (!result || state.suiteInputs[i] !== caseInput(tc)) return;
    const { id, expectedRoute, minProbability, maxProbability } = tc;
    add(result.execution, { id, expectedRoute, minProbability, maxProbability }, result);
  });
  if (!targets.some(r => r.exec === current)) add(current);
  try {
    const data = rows.length ? await api('/api/gate-preview', {
      method: 'POST',
      body: JSON.stringify({ profile: state.doc.profile, savedThreshold: state.savedProfile.threshold,
        savedWarnBand: state.savedProfile.warnBand, rows })
    }) : [];
    if (seq !== state.previewSeq || suite !== state.lastSuiteResult) return;
    data.forEach(({ savedRoute, outcome, status, message }, i) => {
      const { result, exec } = targets[i];
      const { routeId, ...fields } = outcome;
      Object.assign(exec, fields, { route: routeId });
      if (result) Object.assign(result, { savedRoute, actualRoute: routeId, status, message });
    });
    if (suite) {
      const count = status => suite.cases.filter(r => r?.status === status).length;
      Object.assign(suite, { threshold: state.doc.profile.threshold,
        passed: count('pass'), warned: count('warn'), failed: count('fail'), errors: count('error') });
      renderSuiteBadges();
      renderTestCasesTable();
    }
    renderQuickTestButtons();
    renderFlowDiagram();
    if (!state.playAbort) renderExecutionSummary();
  } catch (e) {
    if (seq === state.previewSeq) showToast(t('toast.testsFailed', { msg: e.message }), true);
  }
}

function renderGateImpact() {
  const box = document.getElementById('gateImpact');
  box.classList.toggle('hidden', !gateChanged());
  if (!gateChanged()) return;
  const cases = state.doc.testSuite?.cases || [];
  const routes = state.doc.profile.routes || [];
  const results = state.lastSuiteResult?.cases || [];
  let changed = 0, total = 0;
  const rows = cases.map((tc, i) => {
    const result = results[i];
    if (!result?.savedRoute || state.suiteInputs[i] !== caseInput(tc)) return '';
    const diff = result.savedRoute !== result.actualRoute;
    total++;
    if (diff) changed++;
    return `<button class="impact-row${diff ? ' changed' : ''}" type="button" onclick="selectQuickCase(${i})">
      <span class="mono">${esc(tc.id)}</span><span>${esc(tc.name)}</span>
      <span>${esc(routeLabel(result.savedRoute, routes))} → ${esc(routeLabel(result.actualRoute, routes))}</span></button>`;
  });
  const first = rows.findIndex((row, i) => row && results[i].savedRoute !== results[i].actualRoute);
  const summary = total ? t('impact.count', { changed, total }) : t('impact.noData');
  document.getElementById('gateImpactSummary').textContent = summary
    + (first >= 0 ? ` · ${cases[first].id}　${routeLabel(results[first].savedRoute, routes)} → ${routeLabel(results[first].actualRoute, routes)}` : '')
    + (total && total < cases.length ? ' · ' + t('impact.skipped', { n: cases.length - total }) : '');
  document.getElementById('gateImpactRows').innerHTML = rows.join('');
}

/* Follow-up run after opening or changing a profile. Live costs quota, so there it waits for "Run tests". */
async function autoRunTests() {
  if (state.mode !== 'live') return runCurrentTests(true);
  // A run still in flight belongs to the previous definition, and old results would sit next to the wrong cases.
  state.suiteSeq++;
  if (!state.lastSuiteResult && !state.lastExecution) return;
  state.lastSuiteResult = null;
  state.lastExecution = null;
  state.suiteInputs = [];
  renderSuiteBadges();
  renderQuickTestButtons();
  renderTestCasesTable();
  renderFlowDiagram();
  renderExecutionSummary();
}

async function runCurrentTests(silent = false) {
  if (!state.doc) return;
  const seq = ++state.suiteSeq;
  const playSeqAtStart = state.playRunSeq;
  const inputs = (state.doc.testSuite?.cases || []).map(caseInput);
  const gate = [state.doc.profile.threshold, state.doc.profile.warnBand];
  try {
    const res = await api('/api/test-run-draft', {
      method: 'POST',
      // Automatic re-runs (silent) must not raise a desktop notification.
      headers: { 'Content-Type': 'application/json', ...(silent ? { 'X-Silent-Activity': '1' } : {}) },
      body: JSON.stringify({
        profileKey: state.doc.profileKey,
        profile: state.doc.profile,
        testSuite: state.doc.testSuite,
        mode: state.mode,
        thresholdOverride: Number(state.doc.profile.threshold ?? 0.75)
      })
    });
    if (seq !== state.suiteSeq || !state.doc) return;
    state.suiteInputs = inputs;
    state.lastSuiteResult = res;
    state.previewSeq++;
    recordSuiteStatus(state.doc.profileKey, res);
    renderTree();
    // Keep a Run Decision result that finished while this (slower) suite run was in flight.
    const playgroundRanMeanwhile = state.playRunSeq !== playSeqAtStart;
    if (res.cases?.length && !playgroundRanMeanwhile && state.selectedCaseIndex >= 0) {
      const idx = Math.min(state.selectedCaseIndex, res.cases.length - 1);
      state.selectedCaseIndex = Math.max(0, idx);
      const tc = state.doc.testSuite.cases[idx];
      state.lastExecution = tc && inputs[idx] === caseInput(tc) ? res.cases[idx].execution : null;
    }
    renderSuiteBadges();
    renderQuickTestButtons();
    renderTestCasesTable();
    renderFlowDiagram();
    renderExecutionSummary();
    if (gateChanged() || gate[0] !== state.doc.profile.threshold || gate[1] !== state.doc.profile.warnBand) scheduleGatePreview();
    if (!silent) {
      showToast(t('toast.testsDone', { passed: res.passed, warned: res.warned, failed: res.failed }));
    }
  } catch (e) {
    showToast(t('toast.testsFailed', { msg: e.message }), true);
  }
}

async function runAllTests() {
  const btn = document.getElementById('runAllTestsBtn');
  if (btn?.disabled) return;
  setBusy(btn, true);
  try {
    const suites = await api('/api/test-run-all', {
      method: 'POST',
      body: JSON.stringify({ mode: state.mode })
    });
    suites.forEach(s => recordSuiteStatus(s.profileKey, s));
    renderTree();
    const totalP = suites.reduce((a, s) => a + s.passed, 0);
    const totalW = suites.reduce((a, s) => a + s.warned, 0);
    const totalF = suites.reduce((a, s) => a + s.failed + s.errors, 0);

    let html = `
      <div style="display:flex;gap:8px;margin-bottom:12px;flex-wrap:wrap;">
        <span class="badge badge-info">Mode: ${esc(state.mode.toUpperCase())}</span>
        <span class="badge badge-pass">PASS ${totalP}</span>
        ${totalW > 0 ? `<span class="badge badge-warn">WARN ${totalW}</span>` : ''}
        ${totalF > 0 ? `<span class="badge badge-fail">FAIL ${totalF}</span>` : ''}
      </div>
      <table class="gh-table">
        <thead><tr><th>Profile Path</th><th>Threshold</th><th>PASS</th><th>WARN</th><th>FAIL</th></tr></thead>
        <tbody>
          ${suites.map(s => `
            <tr>
              <td class="mono"><a href="#" style="color:var(--accent-fg);" onclick="closeModal('allSuitesModal');selectProfile('${jsAttr(esc(s.profileKey))}');return false;">${esc(s.profileKey)}</a></td>
              <td class="mono">${Number(s.threshold).toFixed(2)}</td>
              <td><span class="badge badge-pass">${s.passed}</span></td>
              <td><span class="badge ${s.warned > 0 ? 'badge-warn' : ''}">${s.warned}</span></td>
              <td><span class="badge ${(s.failed + s.errors) > 0 ? 'badge-fail' : ''}">${s.failed + s.errors}</span></td>
            </tr>
          `).join('')}
        </tbody>
      </table>
    `;
    document.getElementById('allSuitesBody').innerHTML = html;
    document.getElementById('allSuitesModal').classList.remove('hidden');
  } catch (e) {
    showToast(t('toast.runAllFailed', { msg: e.message }), true);
  } finally {
    setBusy(btn, false);
  }
}

async function runPlayground() {
  if (!state.doc) return;
  const doc = state.doc;
  const logic = state.logicKey;
  const contextKind = document.getElementById('playContextKind').value;
  const contextText = document.getElementById('playContextText').value;
  const runBtn = document.getElementById('playRunBtn');
  const cancelBtn = document.getElementById('playCancelBtn');
  const startedAt = new Date();
  if (state.playAbort) return;
  const controller = new AbortController();
  state.playAbort = controller;
  const label = runBtn?.querySelector('.btn-label');
  const tick = () => {
    if (label) label.textContent = t('run.running', { s: ((Date.now() - startedAt.getTime()) / 1000).toFixed(1) });
  };
  tick();
  const timer = setInterval(tick, 100);
  if (runBtn) {
    runBtn.disabled = true;
    runBtn.classList.add('is-busy');
  }
  cancelBtn?.classList.remove('hidden');
  document.getElementById('resultSummary').classList.add('hidden');
  renderPendingAnswers();
  try {
    const exec = await api('/api/execute-draft', {
      method: 'POST',
      signal: controller.signal,
      body: JSON.stringify({
        profileKey: state.doc.profileKey,
        profile: state.doc.profile,
        contextKind,
        contextText,
        mode: state.mode,
        thresholdOverride: Number(state.doc.profile.threshold ?? 0.75)
      })
    });
    if (doc !== state.doc || logic !== state.logicKey || contextText !== document.getElementById('playContextText').value
      || contextKind !== document.getElementById('playContextKind').value) {
      renderExecutionSummary();
      return;
    }
    const historyKey = state.doc.profileKey || state.doc.profile?.id || '';
    const runHistory = state.playRunHistory[historyKey] || [];
    const prev = runHistory[0] || null;
    const entry = {
      seq: (prev?.seq || 0) + 1,
      startedAt,
      finishedAt: new Date(),
      route: exec.route,
      routeLabel: exec.routeLabel || exec.route,
      primaryProbability: exec.primaryProbability,
      contextText,
      mode: exec.mode
    };
    state.playRunHistory[historyKey] = [entry, ...runHistory].slice(0, 20);
    state.playRunStamps.set(exec, { entry, prev });
    state.playRunSeq++;
    state.lastExecution = exec;
    state.selectedCaseIndex = -1;
    renderQuickTestButtons();
    renderFlowDiagram();
    if (exec.threshold !== state.doc.profile.threshold || gateChanged()) scheduleGatePreview();
    renderExecutionSummary();
    flashElement(document.getElementById('resultSummary'));
    showToast(t('toast.runDone', { seq: entry.seq, time: formatClock(entry.finishedAt), route: exec.routeLabel, ms: exec.latencyMs }));
  } catch (e) {
    if (e.name === 'AbortError') {
      showToast(t('toast.runCancelled'));
    } else {
      showToast(t('toast.runError', { msg: e.message }), true);
    }
    renderExecutionSummary();
  } finally {
    clearInterval(timer);
    state.playAbort = null;
    cancelBtn?.classList.add('hidden');
    if (runBtn) {
      runBtn.disabled = false;
      runBtn.classList.remove('is-busy');
      if (label) label.textContent = t(state.mode === 'live' ? 'run.live' : 'run.button');
    }
  }
}

function cancelPlayground() {
  state.playAbort?.abort();
}

document.addEventListener('keydown', e => {
  if (e.key === 'Escape' && state.playAbort && !document.querySelector('.modal-backdrop:not(.hidden)')) {
    cancelPlayground();
  }
});

function renderPendingAnswers() {
  const list = document.getElementById('playAnswersList');
  const qs = state.doc?.profile?.questions || [];
  if (!list) return;
  list.innerHTML = qs.map(q => `<div class="ans-item is-pending">
      <div class="ans-top">
        <span><span class="badge">${esc(q.kind)}</span> <strong class="mono">${esc(q.name)}</strong></span>
        <span class="pending-label"><span class="run-spinner is-inline" aria-hidden="true"></span>${esc(t('run.pending'))}</span>
      </div>
      <div class="meter-bg"><div class="meter-bar pending-bar"></div></div>
    </div>`).join('') || `<div class="muted small">${esc(t('run.pendingEllipsis'))}</div>`;
}

function formatClock(date) {
  const pad = n => String(n).padStart(2, '0');
  return `${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}`;
}

function formatPercent(p) {
  return p === null || p === undefined ? '-' : `${(Number(p) * 100).toFixed(1)}%`;
}

function flashElement(el) {
  if (!el) return;
  el.classList.remove('flash-update');
  void el.offsetWidth;
  el.classList.add('flash-update');
}

function playInputChanged(ev) {
  if (ev?.isComposing) return; // compositionend calls this again: nothing is redrawn while a word is being converted.
  state.selectedCaseIndex = -1;
  state.lastExecution = null;
  renderQuickTestButtons();
  renderFlowDiagram();
  renderExecutionSummary();
}

// The input rests at three rows and grows while the caret is in it. Nothing moves while a button is held down:
// a click on the run button, the threshold or a flow node lands where it was aimed, and the input folds after it.
function setupTryInput() {
  const card = document.querySelector('.try-card');
  const input = document.getElementById('playContextText');
  let pressed = false;
  // The window losing focus is not leaving the input: activeElement stays, and so does the size.
  const sync = () => { if (!pressed) card.classList.toggle('is-open', document.activeElement === input); };
  const later = () => setTimeout(sync);
  input.addEventListener('focus', later);
  input.addEventListener('blur', later);
  document.addEventListener('pointerdown', () => { pressed = true; }, true);
  for (const type of ['pointerup', 'pointercancel']) {
    document.addEventListener(type, () => { pressed = false; later(); }, true);
  }
}

// Test cases pick the input, so they sit with it in Try. The other modes and full screen show them on the flow.
function placeCaseToolbar() {
  const bar = document.getElementById('caseToolbar');
  const beside = state.profileMode === 'try' && !state.flowFocused;
  const home = document.getElementById(beside ? 'tryHead' : 'flowCanvasStage');
  if (bar.parentElement === home) return;
  if (beside) home.querySelector('.try-title').after(bar);
  else home.prepend(bar);
  if (state.doc) renderQuickTestButtons(); // Moving it resets the scroll: bring the selected case back into view.
}

function shortPercent(value) {
  return Number((value * 100).toFixed(4)) + '%';
}

function conditionTarget(c, threshold, warn) {
  return c.useProfileThreshold ? threshold : c.useProfileWarnThreshold ? warn : (c.value ?? threshold);
}

// AND/OR groups: { all: [...] } / { any: [...] }, nestable. A question on the same node is an extra AND term.
function isCompoundCondition(c) {
  return !!c && ((Array.isArray(c.all) && c.all.length > 0) || (Array.isArray(c.any) && c.any.length > 0));
}

function forEachLeafCondition(c, fn, depth = 0) {
  if (!c || depth > 16) return;
  if (c.question || c.input) fn(c);
  for (const child of [...(c.all || []), ...(c.any || [])]) forEachLeafCondition(child, fn, depth + 1);
}

function conditionQuestions(c) {
  const names = [];
  forEachLeafCondition(c, leaf => { if (!leaf.input && !names.includes(leaf.question)) names.push(leaf.question); });
  return names;
}

function describeCondition(c, threshold, warn, depth = 0) {
  if (!c || c.isDefault) return t('flow.default');
  if (isCompoundCondition(c)) {
    const group = (items, joiner) => {
      const parts = items.map(child => {
        const text = describeCondition(child, threshold, warn, depth + 1);
        return isCompoundCondition(child) ? `(${text})` : text;
      });
      return parts.join(` ${joiner} `);
    };
    const terms = [];
    if (c.all?.length) terms.push(group(c.all, 'AND'));
    if (c.any?.length) terms.push(c.all?.length ? `(${group(c.any, 'OR')})` : group(c.any, 'OR'));
    if (c.question || c.input) terms.push(describeCondition({ ...c, all: undefined, any: undefined }, threshold, warn, depth + 1));
    return terms.join(' AND ');
  }
  if (c.input) return `input.${c.input} ${formatOperatorSymbol(c.operator || (c.stringValue != null ? 'eq' : 'gte'))} ${c.stringValue ?? c.value ?? 0}`;
  const value = c.stringValue || (c.useProfileThreshold || c.useProfileWarnThreshold
    ? conditionTarget(c, threshold, warn).toFixed(2) : conditionTarget(c, threshold, warn));
  return `${c.question}${metricSuffix(c.field)} ${formatOperatorSymbol(c.operator)} ${value}`;
}

// Mirror of Decision.Core AnswerMetrics: the number a condition reads from one answer.
function answerMetric(a, metric) {
  if (!a || a.kind === 'refused') return null;
  const probs = a.probabilities ? Object.values(a.probabilities).map(Number).sort((x, y) => y - x) : [];
  if (metric === 'confidence') {
    if (a.kind === 'boolean') return a.probability == null ? null : Math.max(a.probability, 1 - a.probability);
    return a.confidence ?? (probs.length ? probs[0] : null);
  }
  if (metric === 'margin') {
    if (a.kind === 'boolean') return a.probability == null ? null : Math.abs(2 * a.probability - 1);
    if (probs.length) return probs.length === 1 ? probs[0] : probs[0] - probs[1];
    return a.tied ? 0 : null;
  }
  if (metric === 'tied') return a.kind === 'boolean' ? (a.probability == null ? null : 0) : (a.tied ? 1 : 0);
  return a.kind === 'boolean' ? a.probability : a.kind === 'score' ? a.score ?? a.confidence : a.confidence;
}

// Which number of an answer a condition reads: value (default) / confidence / margin / tied.
const CONDITION_METRICS = ['confidence', 'margin', 'tied'];
function conditionMetric(c) {
  const f = String(c?.field || '').toLowerCase();
  return CONDITION_METRICS.includes(f) ? f : null;
}
function metricSuffix(field) {
  const f = conditionMetric({ field });
  return f ? `.${f}` : '';
}

// Explain the route selected by the server, including conditions on non-primary answers.
function explainRoute(exec, profile = state.doc.profile) {
  if (!exec || exec.errorKind) return null;
  const routes = profile.routes || [];
  const index = routes.findIndex(r => r.id === exec.route);
  const c = routes[index]?.condition;
  if (!c) return null;
  const prefix = t('result.rule', { n: index + 1 });
  if (c.isDefault) {
    // For a series of lower bounds on the same probability, explain the closest missed cutoff.
    const rules = routes.map(r => r.condition).filter(rule => rule && !rule.isDefault);
    const question = rules[0]?.question;
    const answer = exec.answers?.find(a => a.name.toLowerCase() === question?.toLowerCase());
    if (answer?.kind === 'boolean' && answer.probability != null && rules.every(rule =>
      rule.question === question && !rule.stringValue && (rule.operator || 'gte').toLowerCase() === 'gte')) {
      const target = Math.min(...rules.map(rule => conditionTarget(rule, exec.threshold, exec.warnThreshold)));
      const value = answer.probability;
      if (value < target && target <= 1) {
        const comparison = `${shortPercent(value)} < ${shortPercent(target)}`;
        const gap = Number(((target - value) * 100).toFixed(4));
        return { name: question, comparison, gauge: { value, target },
          text: prefix + ' · ' + question + '　' + comparison + '　' + t('result.below', { gap }) };
      }
    }
    return { name: t('flow.default'), comparison: t('result.otherwise'), text: prefix + ' · ' + t('result.noMatch') };
  }
  if (isCompoundCondition(c)) {
    const comparison = describeCondition(c, exec.threshold, exec.warnThreshold);
    const key = c.all?.length ? 'all' : 'any';
    const summary = t('flow.compoundSummary', { op: key === 'all' ? 'AND' : 'OR', n: c[key].length });
    return { name: conditionQuestions(c)[0] || '', names: conditionQuestions(c), comparison,
      gateTitle: t('flow.compoundGate'), gateValue: summary, text: `${prefix} · ${comparison}`, gauge: null };
  }
  if (c.input) {
    const v = exec.inputValues?.[c.input];
    const comparison = `${v === undefined ? '?' : JSON.stringify(v)} ${formatOperatorSymbol(c.operator || (c.stringValue != null ? 'eq' : 'gte'))} ${c.stringValue ?? c.value ?? 0}`;
    return { name: `input.${c.input}`, comparison, text: `${prefix} · input.${c.input}　${comparison}`, gauge: null };
  }
  const ans = exec.answers?.find(a => a.name.toLowerCase() === c.question?.toLowerCase());
  if (!ans || ans.kind === 'refused') return null;
  const metric = conditionMetric(c);
  const number = answerMetric(ans, metric);
  const actual = c.stringValue ? ans.value ?? ans.level : number;
  if (actual == null) return null;
  const target = c.stringValue || conditionTarget(c, exec.threshold, exec.warnThreshold);
  const ratio = !c.stringValue && metric !== 'tied' && (ans.kind === 'boolean' || metric) && target >= 0 && target <= 1;
  const fmt = n => ratio ? shortPercent(n) : String(Number.isFinite(Number(n)) ? Number(Number(n).toFixed(4)) : n);
  const comparison = `${fmt(actual)} ${formatOperatorSymbol(c.operator)} ${fmt(target)}`;
  const label = metric ? `${ans.name} (${t(`metric.${metric}`)})` : ans.name;
  return { name: ans.name, comparison, text: `${prefix} · ${label}　${comparison}`,
    gauge: ratio ? { value: actual, target } : null };
}

function renderVerdict(exec) {
  const hasResult = !!exec;
  for (const id of ['resultSummary', 'executionMeta', 'executionJson']) {
    document.getElementById(id).classList.toggle('hidden', !hasResult);
  }
  const tc = state.doc?.testSuite?.cases?.[state.selectedCaseIndex];
  const mode = exec?.mode === 'live' ? 'Live' : 'Mock';
  document.getElementById('runSource').textContent = exec
    ? [tc?.id, mode, gateChanged() ? t('impact.preview') : exec.latencyMs + ' ms'].filter(Boolean).join(' · ') : '';
  document.getElementById('inspectorJson').textContent = exec ? JSON.stringify(exec, null, 2) : '';
  const reason = explainRoute(exec);
  document.getElementById('resultReason').textContent = reason?.text || exec?.errorMessage || '';
  const gauge = reason?.gauge;
  document.getElementById('resultGauge').innerHTML = gauge
    ? `<div class="result-meter"><div style="width:${Math.max(0, Math.min(100, 100 * gauge.value))}%"></div>
         <i style="left:${100 * gauge.target}%"></i></div>
       <div class="result-scale"><span>0%</span><span>${esc(t('tile.threshold'))} ${formatPercent(gauge.target)}</span><span>100%</span></div>` : '';
  renderRunStamp(exec);
  renderResultPeek(exec, reason);
}

/* One-line verdict under the mode tabs; CSS shows it only when the result column is stacked below. */
function renderResultPeek(exec, reason) {
  const peek = document.getElementById('resultPeek');
  if (!peek) return;
  // The summary belongs to the Try tab only; other tabs show test or history results instead.
  peek.classList.toggle('hidden', !exec || state.profileMode !== 'try');
  if (!exec) return;
  const route = document.getElementById('resultPeekRoute');
  route.className = `badge badge-${exec.errorKind ? 'danger' : (exec.routeColor || 'info')}`;
  route.textContent = exec.errorKind ? `Error (${exec.errorKind})` : (exec.routeLabel || exec.route || '-');
  document.getElementById('resultPeekReason').textContent = reason?.text || exec.errorMessage || '';
  document.getElementById('resultPeekSource').textContent = document.getElementById('runSource').textContent;
}

function scrollToResult() {
  // In the stacked layout the result column is only shown on "Try".
  if (state.profileMode !== 'try') switchMode('try');
  const target = document.getElementById('inspector');
  target?.scrollIntoView({ block: 'start', behavior: 'smooth' });
  flashElement(target);
}

function renderRunStamp(exec) {
  const el = document.getElementById('playRunStamp');
  if (!el) return;
  const stamp = exec && !gateChanged() ? state.playRunStamps.get(exec) : null;
  if (!stamp) {
    el.classList.add('hidden');
    el.innerHTML = '';
    return;
  }

  const { entry, prev } = stamp;
  let compare;
  if (!prev) {
    compare = `<span class="muted">${esc(t('stamp.first'))}</span>`;
  } else {
    const sameInput = prev.contextText === entry.contextText;
    const sameRoute = prev.route === entry.route;
    const diff = (entry.primaryProbability ?? 0) - (prev.primaryProbability ?? 0);
    const diffText = prev.primaryProbability === null || prev.primaryProbability === undefined || entry.primaryProbability === null || entry.primaryProbability === undefined
      ? ''
      : ` (${diff >= 0 ? '+' : ''}${(diff * 100).toFixed(1)}pt)`;
    const label = sameRoute
      ? `<span class="run-same">${esc(t('stamp.same', { seq: prev.seq }))}</span>: ${esc(entry.routeLabel)} ${formatPercent(prev.primaryProbability)} → ${formatPercent(entry.primaryProbability)}${diffText}`
      : `<span class="run-changed">${esc(t('stamp.changed', { seq: prev.seq }))}</span>: ${esc(prev.routeLabel)} ${formatPercent(prev.primaryProbability)} → ${esc(entry.routeLabel)} ${formatPercent(entry.primaryProbability)}`;
    compare = `${label} <span class="muted">${esc(t('stamp.prev', { time: formatClock(prev.finishedAt), input: t(sameInput ? 'stamp.inputSame' : 'stamp.inputChanged') }))}</span>`;
  }

  el.innerHTML = `<div>${t('stamp.line', { seq: entry.seq, start: formatClock(entry.startedAt), end: formatClock(entry.finishedAt), ms: exec.latencyMs, mode: esc(entry.mode || '') })}</div><div>${compare}</div>`;
  el.classList.remove('hidden');
}

/* Local Single File & Folder / Multi-File Batch Execution */
async function loadSingleLocalFile(inputEl) {
  const file = inputEl?.files?.[0];
  if (inputEl) inputEl.value = '';
  if (!file) return;
  await loadSingleFileObject(file);
}

async function loadSingleFileObject(file) {
  try {
    let text = '';
    const isJson = file.name.toLowerCase().endsWith('.json');
    if (window.imageUi?.isExtractable(file.name)) {
      const defaultReadMode = (typeof IS_MAC !== 'undefined' && IS_MAC) ? 'ai' : 'local';
      const extracted = await window.imageUi.extractFile(file, { imageReadMode: defaultReadMode });
      if (extracted?.problem) {
        throw new Error(extracted.problem);
      }
      text = extracted?.text || '';
      if (extracted?.warningCode === 'ocr_no_japanese_pack') {
        const msg = (typeof IS_MAC !== 'undefined' && IS_MAC)
          ? (getLang() === 'ja'
            ? 'macOS ではローカル OCR を利用できません。AI 読み取り (Claude / Copilot) を利用してください'
            : 'Local Windows OCR is not available on macOS. Switch to AI reading (Claude / Copilot).')
          : (getLang() === 'ja'
            ? 'Windows 日本語 OCR パックが未導入です (設定 > 時刻と言語 > 言語と地域 > 日本語 > OCR から導入、または AI 読み取りを利用できます)'
            : 'Windows Japanese OCR language pack is not installed.');
        showToast(msg, true);
      }
    } else {
      text = await file.text();
    }
    document.getElementById('playContextKind').value = isJson ? 'json' : 'text';
    document.getElementById('playContextText').value = text;
    playInputChanged();
    focusPlayground();
    showToast(t('toast.fileLoaded', { name: file.name, n: text.length.toLocaleString() }));
  } catch (err) {
    showToast(t('toast.fileLoadError', { msg: err.message }), true);
  }
}

document.addEventListener('DOMContentLoaded', () => {
  const area = document.getElementById('playContextText');
  if (!area) return;
  area.addEventListener('dragover', e => {
    if (Array.from(e.dataTransfer?.types || []).includes('Files')) { e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; }
  });
  area.addEventListener('drop', e => {
    const file = e.dataTransfer?.files?.[0];
    if (!file) return;
    e.preventDefault();
    loadSingleFileObject(file);
  });
});

function getBatchFilterSettings() {
  const minKbVal = document.getElementById('batchMinSizeKb').value;
  const maxKbVal = document.getElementById('batchMaxSizeKb').value;
  const modHoursVal = document.getElementById('batchModifiedHours').value;
  return {
    folderPath: document.getElementById('batchFolderPath').value.trim(),
    searchPattern: document.getElementById('batchPattern').value.trim() || '*',
    excludePattern: document.getElementById('batchExclude').value.trim(),
    includeSubdirectories: document.getElementById('batchRecursive').checked,
    minSizeBytes: minKbVal !== '' && Number(minKbVal) > 0 ? Math.round(Number(minKbVal) * 1024) : null,
    maxSizeBytes: maxKbVal !== '' && Number(maxKbVal) > 0 ? Math.round(Number(maxKbVal) * 1024) : 5 * 1024 * 1024,
    modifiedWithinHours: modHoursVal !== '' && Number(modHoursVal) > 0 ? Number(modHoursVal) : null,
    contentContains: document.getElementById('batchContains').value.trim() || null,
    maxFiles: Math.min(200, Math.max(1, Number(document.getElementById('batchMaxFiles').value || 50))),
    maxCharsPerFile: Math.min(200000, Math.max(500, Number(document.getElementById('batchMaxChars').value || 32000)))
  };
}

function wildcardToRegex(pattern) {
  const escaped = pattern.replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*').replace(/\?/g, '.');
  return new RegExp(`^${escaped}$`, 'i');
}

function matchesWildcardList(relPath, fileName, patternStr) {
  const tokens = (patternStr || '').split(/[;,]/).map(s => s.trim()).filter(Boolean);
  if (!tokens.length) return false;
  const segments = relPath.split('/').filter(Boolean);
  return tokens.some(tok => {
    const rx = wildcardToRegex(tok);
    return rx.test(fileName) || rx.test(relPath) || segments.some(seg => rx.test(seg));
  });
}

async function runServerFolderBatch(dryRun = false) {
  if (!state.doc) return;
  const cfg = getBatchFilterSettings();
  if (!cfg.folderPath) {
    showToast(t('toast.folderPathRequired'), true);
    document.getElementById('batchFolderPath').focus();
    return;
  }

  const runBtn = document.getElementById('runFolderBatchBtn');
  const prevBtn = document.getElementById('previewFolderBatchBtn');
  runBtn.disabled = true;
  prevBtn.disabled = true;
  setBusy(dryRun ? prevBtn : runBtn, true);
  try {
    const res = await api('/api/execute-folder-draft', {
      method: 'POST',
      body: JSON.stringify({
        profileKey: state.doc.profileKey,
        profile: state.doc.profile,
        ...cfg,
        dryRun,
        mode: state.mode,
        thresholdOverride: Number(state.doc.profile.threshold ?? 0.75)
      })
    });
    state.batchItems = res.items || [];
    state.batchSelectedIndex = -1;
    renderBatchSummary(res);
    renderBatchTable();
    if (!dryRun && state.batchItems.length) {
      const firstOk = state.batchItems.findIndex(it => it.execution);
      if (firstOk >= 0) selectBatchItem(firstOk);
    }
    showToast(dryRun
      ? t('toast.previewDone', { n: res.processedCount, f: res.filteredOutCount, s: res.skippedCount })
      : t('toast.folderBatchDone', { n: res.processedCount, s: res.skippedCount, e: res.errorCount }));
  } catch (err) {
    showToast(t('toast.folderBatchError', { msg: err.message }), true);
  } finally {
    setBusy(runBtn, false);
    setBusy(prevBtn, false);
  }
}

async function runBrowserBatchFiles(fileList, inputEl) {
  if (!state.doc || !fileList?.length) return;
  const files = Array.from(fileList).sort((a, b) => (a.webkitRelativePath || a.name).localeCompare(b.webkitRelativePath || b.name));
  if (inputEl) inputEl.value = '';

  const cfg = getBatchFilterSettings();
  const binaryExts = new Set(['.exe', '.dll', '.pdb', '.bin', '.zip', '.7z', '.gz', '.tar', '.ico', '.pptx', '.mp3', '.mp4', '.wav']);
  const cutoffMs = cfg.modifiedWithinHours ? Date.now() - cfg.modifiedWithinHours * 3600 * 1000 : null;
  const keywordLower = cfg.contentContains ? cfg.contentContains.toLowerCase() : null;

  state.batchItems = [];
  state.batchSelectedIndex = -1;
  state.batchRunning = true;
  state.batchCancelRequested = false;
  document.getElementById('batchCancelBtn').classList.remove('hidden');
  const batchBusyBtns = ['batchPickFilesBtn', 'batchPickDirBtn', 'runFolderBatchBtn', 'previewFolderBatchBtn']
    .map(id => document.getElementById(id));
  batchBusyBtns.forEach(b => { if (b) b.disabled = true; });
  setBusy(document.getElementById(inputEl?.id === 'batchDirInput' ? 'batchPickDirBtn' : 'batchPickFilesBtn'), true);

  const routeCounts = {};
  let processedCount = 0;
  let skippedCount = 0;
  let filteredOutCount = 0;
  let errorCount = 0;

  for (const file of files) {
    if (state.batchCancelRequested || processedCount >= cfg.maxFiles) break;
    const relPath = (file.webkitRelativePath || file.name).replace(/\\/g, '/');
    const fileName = file.name;
    const ext = fileName.includes('.') ? '.' + fileName.split('.').pop().toLowerCase() : '';

    if (cfg.searchPattern && cfg.searchPattern !== '*' && !matchesWildcardList(relPath, fileName, cfg.searchPattern)) {
      filteredOutCount++;
      continue;
    }
    if (cfg.excludePattern && matchesWildcardList(relPath, fileName, cfg.excludePattern)) {
      filteredOutCount++;
      continue;
    }
    if (cfg.minSizeBytes && file.size < cfg.minSizeBytes) {
      filteredOutCount++;
      continue;
    }
    if (cutoffMs && file.lastModified && file.lastModified < cutoffMs) {
      filteredOutCount++;
      continue;
    }
    if (binaryExts.has(ext)) {
      skippedCount++;
      state.batchItems.push({ relativePath: relPath, sizeBytes: file.size, status: 'skipped', skipReasonKey: 'batch.skipBinary', skipReasonParams: { ext } });
      continue;
    }
    if (file.size > cfg.maxSizeBytes) {
      skippedCount++;
      state.batchItems.push({ relativePath: relPath, sizeBytes: file.size, status: 'skipped', skipReasonKey: 'batch.skipSize', skipReasonParams: { size: file.size.toLocaleString() } });
      continue;
    }

    try {
      let text = '';
      if (window.imageUi?.isExtractable(fileName)) {
        const defaultReadMode = (typeof IS_MAC !== 'undefined' && IS_MAC) ? 'ai' : 'local';
        const extracted = await window.imageUi.extractFile(file, { imageReadMode: defaultReadMode });
        if (extracted?.problem || !extracted?.text?.trim()) {
          skippedCount++;
          state.batchItems.push({ relativePath: relPath, sizeBytes: file.size, status: 'skipped', skipReasonKey: 'batch.skipBinary', skipReasonParams: { ext } });
          continue;
        }
        text = extracted.text;
      } else {
        text = await file.text();
        if (text.includes('\u0000')) {
          skippedCount++;
          state.batchItems.push({ relativePath: relPath, sizeBytes: file.size, status: 'skipped', skipReasonKey: 'batch.skipNul' });
          continue;
        }
      }
      if (keywordLower && !text.toLowerCase().includes(keywordLower)) {
        filteredOutCount++;
        continue;
      }
      const truncated = text.length > cfg.maxCharsPerFile;
      if (truncated) text = text.slice(0, cfg.maxCharsPerFile);
      const contextKind = ext === '.json' ? 'json' : 'text';

      const exec = await api('/api/execute-draft', {
        method: 'POST',
        body: JSON.stringify({
          profileKey: state.doc.profileKey,
          profile: state.doc.profile,
          contextKind,
          contextText: text,
          mode: state.mode,
          thresholdOverride: Number(state.doc.profile.threshold ?? 0.75),
          source: 'file-batch',
          sourceName: relPath
        })
      });

      if (exec.errorKind) {
        errorCount++;
        state.batchItems.push({ relativePath: relPath, sizeBytes: file.size, contextKind, contextPreview: text.slice(0, 400), fullText: text, status: 'error', truncated, skipReason: `${exec.errorKind}: ${exec.errorMessage}`, execution: exec });
      } else {
        processedCount++;
        routeCounts[exec.route] = (routeCounts[exec.route] || 0) + 1;
        state.batchItems.push({ relativePath: relPath, sizeBytes: file.size, contextKind, contextPreview: text.slice(0, 400), fullText: text, status: 'ok', truncated, execution: exec });
      }
    } catch (err) {
      errorCount++;
      state.batchItems.push({ relativePath: relPath, sizeBytes: file.size, status: 'error', skipReason: err.message });
    }

    renderBatchSummary({
      totalMatchedFiles: files.length,
      filteredOutCount,
      processedCount,
      skippedCount,
      errorCount,
      routeCounts,
      running: true
    });
    renderBatchTable();
  }

  state.batchRunning = false;
  batchBusyBtns.forEach(b => setBusy(b, false));
  document.getElementById('batchCancelBtn').classList.add('hidden');
  renderBatchSummary({
    totalMatchedFiles: files.length,
    filteredOutCount,
    processedCount,
    skippedCount,
    errorCount,
    routeCounts,
    running: false
  });
  renderBatchTable();
  const firstOk = state.batchItems.findIndex(it => it.execution);
  if (firstOk >= 0) selectBatchItem(firstOk);
  showToast(state.batchCancelRequested
    ? t('toast.batchStopped', { n: processedCount })
    : t('toast.fileBatchDone', { n: processedCount, f: filteredOutCount, s: skippedCount }));
}

function cancelBrowserBatch() {
  state.batchCancelRequested = true;
}

function renderBatchSummary(summary) {
  const bar = document.getElementById('batchSummaryBar');
  const csvBtn = document.getElementById('batchExportCsvBtn');
  state.lastBatchSummary = summary;
  bar.classList.remove('hidden');
  csvBtn.classList.toggle('hidden', !state.batchItems.length);

  const routeColors = new Map((state.doc?.profile?.routes || []).map(r => [r.id, r.color || 'info']));
  const routeBadges = Object.entries(summary.routeCounts || {}).map(([routeId, cnt]) => {
    const col = routeColors.get(routeId) || 'info';
    return `<span class="badge badge-${esc(col)}">${esc(routeId)}: ${cnt}</span>`;
  }).join('');

  bar.innerHTML = `
    ${summary.running ? `<span class="badge badge-info">${esc(t('batch.running'))}</span>` : ''}
    ${summary.dryRun ? `<span class="badge badge-info">${esc(t('batch.previewBadge'))}</span>` : ''}
    <span class="badge">${esc(t(summary.dryRun ? 'batch.planned' : 'batch.processed'))}: ${summary.processedCount ?? 0}</span>
    ${summary.filteredOutCount > 0 ? `<span class="badge">${esc(t('batch.filteredOut'))}: ${summary.filteredOutCount}</span>` : ''}
    ${summary.skippedCount > 0 ? `<span class="badge badge-warn">${esc(t('batch.skipped'))}: ${summary.skippedCount}</span>` : ''}
    ${summary.errorCount > 0 ? `<span class="badge badge-fail">${esc(t('batch.errors'))}: ${summary.errorCount}</span>` : ''}
    ${routeBadges}
    <span class="muted small mono" style="margin-left:auto;">${esc(t('batch.totalCandidates', { n: summary.totalMatchedFiles ?? state.batchItems.length }))}</span>
  `;
}

function renderBatchTable() {
  const wrap = document.getElementById('batchResultsWrap');
  const tbody = document.getElementById('batchResultsTbody');
  wrap.classList.toggle('hidden', !state.batchItems.length);
  if (!state.batchItems.length) {
    tbody.innerHTML = '';
    return;
  }

  tbody.innerHTML = state.batchItems.map((it, idx) => {
    const exec = it.execution;
    const selected = idx === state.batchSelectedIndex ? 'batch-row-selected' : '';
    const routeHtml = exec
      ? `<span class="badge badge-${esc(exec.routeColor || 'info')}">${esc(exec.routeLabel || exec.route)}</span>`
      : `<span class="muted small">${esc(it.status === 'ready' ? t('batch.previewTarget') : '-')}</span>`;
    const prob = exec?.primaryProbability != null ? Number(exec.primaryProbability).toFixed(2) : '-';
    const lat = exec ? `${exec.latencyMs} ms` : '-';
    const statusBadge = it.status === 'ok' ? 'badge-pass' : it.status === 'ready' ? 'badge-info' : it.status === 'skipped' ? 'badge-warn' : 'badge-fail';
    const skipText = batchSkipReason(it);
    const note = skipText ? `<div class="muted small">${esc(skipText)}</div>` : (it.truncated ? `<div class="muted small">${esc(t('batch.truncated'))}</div>` : '');
    const sizeKb = it.sizeBytes != null ? `${(it.sizeBytes / 1024).toFixed(1)} KB` : '';

    return `
      <tr class="batch-row-clickable ${selected}" tabindex="0" onclick="selectBatchItem(${idx})">
        <td>
          <div class="mono" style="font-weight:600;">${esc(it.relativePath)}</div>
          <div class="muted small mono">${esc(sizeKb)} ${it.contextKind ? `· ${esc(it.contextKind)}` : ''}</div>
          ${note}
        </td>
        <td>${routeHtml}</td>
        <td class="mono">${prob}</td>
        <td class="mono">${lat}</td>
        <td><span class="badge ${statusBadge}">${esc(it.status.toUpperCase())}</span></td>
        <td onclick="event.stopPropagation()">
          ${exec ? `<button class="btn btn-default btn-sm" type="button" onclick="selectBatchItem(${idx})">${esc(t('batch.showFlow'))}</button>
                    <button class="btn btn-default btn-sm" type="button" onclick="addBatchItemAsTestCase(${idx})">${esc(t('batch.addTest'))}</button>` : '-'}
        </td>
      </tr>
    `;
  }).join('');
}

function selectBatchItem(idx) {
  const it = state.batchItems[idx];
  if (!it) return;
  state.batchSelectedIndex = idx;
  if (it.fullText || it.contextPreview) {
    document.getElementById('playContextKind').value = it.contextKind || 'text';
    document.getElementById('playContextText').value = it.fullText || it.contextPreview;
  }
  if (it.execution) {
    state.selectedCaseIndex = -1;
    state.lastExecution = it.execution;
    renderQuickTestButtons();
    renderFlowDiagram();
    renderExecutionSummary();
  }
  renderBatchTable();
}

function addBatchItemAsTestCase(idx) {
  const it = state.batchItems[idx];
  if (!state.doc || !it) return;
  const cases = state.doc.testSuite.cases;
  const nextNo = String(cases.length + 1).padStart(2, '0');
  const expected = it.execution?.route || state.doc.profile.routes?.[0]?.id || 'allow';
  cases.push({
    id: `TC-${nextNo}`,
    name: `File: ${it.relativePath.split('/').pop()}`,
    caller: 'Batch Capture',
    contextKind: it.contextKind || 'text',
    contextText: it.fullText || it.contextPreview || '',
    expectedRoute: expected,
    mockAnswers: it.execution?.answers?.length ? it.execution.answers : null
  });
  markDirty(true);
  document.getElementById('tabTestCount').textContent = String(cases.length);
  renderQuickTestButtons();
  renderTestCasesTable();
  showToast(t('toast.batchAddedTest', { path: it.relativePath, id: `TC-${nextNo}` }));
}

function exportBatchCsv() {
  if (!state.batchItems.length) return;
  // "=HYPERLINK(...)" etc. would run as a formula in Excel: prefix ' (plain numbers like -5 stay as they are).
  const csvEsc = v => { let s = String(v ?? ''); if (/^[=+\-@\t\r]/.test(s) && !/^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$/.test(s)) s = "'" + s; return `"${s.replace(/"/g, '""')}"`; };
  const rows = [
    ['relativePath', 'sizeBytes', 'status', 'route', 'routeLabel', 'primaryProbability', 'latencyMs', 'note'].join(',')
  ];
  for (const it of state.batchItems) {
    rows.push([
      csvEsc(it.relativePath),
      it.sizeBytes ?? '',
      csvEsc(it.status),
      csvEsc(it.execution?.route ?? ''),
      csvEsc(it.execution?.routeLabel ?? ''),
      it.execution?.primaryProbability != null ? Number(it.execution.primaryProbability).toFixed(4) : '',
      it.execution?.latencyMs ?? '',
      csvEsc(batchSkipReason(it) ?? (it.truncated ? 'truncated' : ''))
    ].join(','));
  }
  const blob = new Blob(['\uFEFF' + rows.join('\r\n')], { type: 'text/csv;charset=utf-8;' });
  downloadBlob(blob, `decision-batch-${state.doc?.profile?.id || 'results'}.csv`);
}

function selectQuickCase(index) {
  state.selectedCaseIndex = index;
  const tc = state.doc?.testSuite?.cases?.[index];
  if (tc) {
    document.getElementById('playContextKind').value = tc.contextKind || 'text';
    document.getElementById('playContextText').value = tc.contextText || '';
  }
  const caseRes = state.lastSuiteResult?.cases?.[index];
  state.lastExecution = tc && state.suiteInputs[index] === caseInput(tc) ? caseRes?.execution || null : null;
  renderQuickTestButtons();
  renderFlowDiagram();
  renderExecutionSummary();
}

function renderSuiteBadges() {
  const el = document.getElementById('suiteSummaryBadges');
  const s = state.lastSuiteResult;
  if (!s) {
    el.innerHTML = `<span class="badge">${esc(t('impact.notRun'))}</span>`;
    return;
  }
  const parts = [`<span class="badge badge-pass">PASS ${s.passed}</span>`];
  if (s.warned > 0) parts.push(`<span class="badge badge-warn">${esc(t('suite.nearBoundary', { n: s.warned }))}</span>`);
  if (s.failed > 0) parts.push(`<span class="badge badge-fail">FAIL ${s.failed}</span>`);
  if (s.errors > 0) parts.push(`<span class="badge badge-error">ERROR ${s.errors}</span>`);
  if (isOtherMode(s.mode)) {
    const name = mode => mode.toLowerCase() === 'live' ? 'Live' : 'Mock';
    const tip = t('suite.otherMode', { result: name(s.mode), current: name(state.mode) });
    parts.unshift(`<span class="badge badge-info" title="${esc(tip)}">${name(s.mode)}</span>`);
  }
  el.innerHTML = parts.join('');
}

function renderQuickTestButtons() {
  renderGateImpact();
  const el = document.getElementById('tcQuickButtons');
  const cases = state.doc?.testSuite?.cases || [];
  const name = document.getElementById('quickCaseName');
  name.textContent = name.title = cases[state.selectedCaseIndex]?.name || '';
  if (!cases.length) {
    el.innerHTML = `<span class="muted small">${esc(t('quick.none'))}</span>`;
    return;
  }
  el.innerHTML = cases.map((tc, i) => {
    const res = state.lastSuiteResult?.cases?.[i];
    const dotClass = res ? `dot-${res.status}` : 'dot-idle';
    const active = i === state.selectedCaseIndex ? 'active' : '';
    return `<button class="tc-pill-btn ${active}" type="button" title="${esc(tc.id)}: ${esc(tc.name)}" aria-pressed="${i === state.selectedCaseIndex}" onclick="selectQuickCase(${i})">
      <span class="dot ${dotClass}"></span><span class="truncate">${esc(tc.id)}</span>
    </button>`;
  }).join('');
  const current = el.querySelector('.active');
  if (current) {
    const left = current.offsetLeft;
    if (left < el.scrollLeft) el.scrollLeft = left;
    else if (left + current.offsetWidth > el.scrollLeft + el.clientWidth) el.scrollLeft = left + current.offsetWidth - el.clientWidth;
  }
}

function renderExecutionSummary() {
  const exec = state.lastExecution;
  const badge = document.getElementById('playRouteBadge');
  const list = document.getElementById('playAnswersList');
  const lat = document.getElementById('playLatencyHint');
  const rawOut = document.getElementById('lastResultJson');

  renderVerdict(exec);
  if (!exec) {
    badge.className = 'badge';
    badge.textContent = '-';
    list.innerHTML = `<div class="muted small">${esc(t('exec.none'))}</div>`;
    rawOut.textContent = '{}';
    lat.textContent = '';
    return;
  }

  badge.className = `badge badge-${exec.routeColor || 'info'}`;
  badge.textContent = `${exec.routeLabel || exec.route}`;
  const stamp = state.playRunStamps.get(exec);
  const clock = stamp ? t('exec.finished', { time: formatClock(stamp.entry.finishedAt), seq: stamp.entry.seq }) : '';
  lat.textContent = `mode=${exec.mode} | model=${exec.model || 'default'} | ${exec.latencyMs} ms${clock}`;
  rawOut.textContent = JSON.stringify(exec, null, 2);

  if (exec.errorKind) {
    list.innerHTML = `<div class="ans-item" style="border-color:var(--danger-fg);">
      <strong style="color:var(--danger-fg);">Error (${esc(exec.errorKind)})</strong>
      <div class="muted small" style="margin-top:4px;">${esc(exec.errorMessage)}</div>
      ${exec.agentAction ? `<div class="small" style="margin-top:4px;">${esc(t('exec.agentAction', { action: t(`agentAction.${exec.agentAction}`) }))}</div>` : ''}
    </div>`;
    return;
  }

  const notes = [];
  if (exec.decisionConfidence != null) notes.push(t('exec.decisionConfidence', { v: formatPercent(exec.decisionConfidence) }));
  const e = exec.escalation;
  if (e?.escalated) notes.push(t('exec.escalated', { from: e.initialModel || 'default', to: exec.model || 'default', route: routeLabel(e.initialRoute, state.doc?.profile?.routes || []), c: formatPercent(e.initialDecisionConfidence) }));
  else if (e?.errorMessage) notes.push(t('exec.escalationFailed', { msg: e.errorMessage }));
  if (exec.agentAction) notes.unshift(t('exec.agentAction', { action: t(`agentAction.${exec.agentAction}`) }));
  const notesHtml = notes.length ? `<div class="ans-item exec-escalation${e?.escalated ? ' is-escalated' : ''}">${notes.map(n => `<div class="small">${esc(n)}</div>`).join('')}</div>` : '';
  const inputWarningsHtml = exec.inputWarnings?.length
    ? `<div class="ans-item exec-input-warnings"><div class="small" style="color:var(--warn-fg);"><strong>⚠ ${esc(t('exec.inputWarnings'))}</strong></div>${exec.inputWarnings.map(w => `<div class="small mono">${esc(w)}</div>`).join('')}</div>`
    : '';
  list.innerHTML = inputWarningsHtml + notesHtml + (exec.answers || []).map(a => appendAnswerCriteria(renderAnswerItem(a), a)).join('');
}

function appendAnswerCriteria(html, a) {
  const q = (state.doc?.profile?.questions || []).find(item => item.name === a.name);
  if (!q) return html;
  const probs = a.probabilities || {};
  const pct = v => v == null ? '' : `<span class="mono">${(Number(v) * 100).toFixed(0)}%</span>`;
  let body = q.instructions ? `<p class="criteria-q">${esc(q.instructions)}</p>` : '';
  if (q.kind === 'boolean') {
    const p = Number(a.probability ?? NaN);
    const yes = Number.isFinite(p) && p >= 0.5;
    body += `<ul class="criteria-list">
      ${q.whenTrue ? `<li class="${yes ? 'is-hit' : ''}"><span class="criteria-key">YES</span>${esc(q.whenTrue)}</li>` : ''}
      ${q.whenFalse ? `<li class="${Number.isFinite(p) && !yes ? 'is-hit' : ''}"><span class="criteria-key">NO</span>${esc(q.whenFalse)}</li>` : ''}
    </ul>`;
  } else if (q.kind === 'choice') {
    body += `<ul class="criteria-list">${(q.options || []).map(o => `<li class="${o.value === a.value ? 'is-hit' : ''}"><span class="criteria-key mono">${esc(o.value)}</span>${esc(o.description || '')} ${pct(probs[o.value])}</li>`).join('')}</ul>`;
  } else if (q.kind === 'score') {
    body += `<ul class="criteria-list">${(q.levels || []).map(l => `<li class="${l.label === a.level ? 'is-hit' : ''}"><span class="criteria-key mono">${esc(l.label)}</span>${esc(l.description || '')} ${pct(probs[l.label])}</li>`).join('')}</ul>`;
  }
  if (!body) return html;
  const details = `<details class="ans-criteria"><summary>${esc(t('criteria.summary'))}</summary>${body}</details>`;
  return html.replace(/<\/div>\s*$/, `${details}</div>`);
}

function renderAnswerItem(a) {
  {
    if (a.kind === 'boolean') {
      const p = Number(a.probability ?? 0);
      return `<div class="ans-item">
        <div class="ans-top">
          <span><span class="badge badge-info">boolean</span> <strong class="mono">${esc(a.name)}</strong></span>
          <strong class="mono" style="color:var(--accent-fg);">${(p * 100).toFixed(1)}%</strong>
        </div>
        <div class="meter-bg"><div class="meter-bar blue" style="transform:scaleX(${Math.min(1, Math.max(0, p))})"></div></div>
      </div>`;
    }
    if (a.kind === 'choice') {
      const c = Number(a.confidence ?? 0);
      return `<div class="ans-item">
        <div class="ans-top">
          <span><span class="badge chip-purple">choice</span> <strong class="mono">${esc(a.name)}</strong></span>
          <strong class="mono" style="color:var(--purple-fg);">${esc(a.value)} (${(c * 100).toFixed(0)}%)</strong>
        </div>
        <div class="meter-bg"><div class="meter-bar purple" style="transform:scaleX(${Math.min(1, Math.max(0, c))})"></div></div>
      </div>`;
    }
    if (a.kind === 'score') {
      const score = Number(a.score ?? 1);
      const ratio = Math.min(1, Math.max(0, score / 3));
      return `<div class="ans-item">
        <div class="ans-top">
          <span><span class="badge badge-pass">score</span> <strong class="mono">${esc(a.name)}</strong></span>
          <strong class="mono" style="color:var(--success-fg);">${esc(a.level)} (${score.toFixed(2)})</strong>
        </div>
        <div class="meter-bg"><div class="meter-bar green" style="transform:scaleX(${ratio})"></div></div>
      </div>`;
    }
    return `<div class="ans-item">
      <strong class="mono">${esc(a.name)}</strong> — <span style="color:var(--warn-fg);">refused</span> (${esc(a.reason)})
    </div>`;
  }
}

function flowPalette() {
  const cs = getComputedStyle(document.documentElement);
  const v = (name, fallback) => cs.getPropertyValue(name).trim() || fallback;
  const tone = (key, stroke, fill, text) => ({
    stroke: v(`--flow-${key}-stroke`, stroke),
    fill: v(`--flow-${key}-fill`, fill),
    text: v(`--flow-${key}-text`, text)
  });
  return {
    node: v('--flow-node', '#1c1d22'),
    line: v('--flow-line', '#2c2d34'),
    arrowMuted: v('--flow-arrow-muted', '#3a3b43'),
    track: v('--flow-track', '#25262d'),
    text: v('--flow-text', '#ececef'),
    soft: v('--flow-text-soft', '#d4d5db'),
    muted: v('--flow-text-muted', '#a0a1aa'),
    tones: {
      danger: tone('danger', '#ff6b3d', '#2a1712', '#ff9670'),
      warn: tone('warn', '#e6ad45', '#2a2213', '#f0c46e'),
      success: tone('success', '#4cc98a', '#132419', '#6fdaa2'),
      info: tone('info', '#7c83ff', '#181a33', '#a9adff'),
      purple: tone('purple', '#b394ff', '#1f1830', '#cbb5ff')
    }
  };
}

/* The flow is the workspace on "Try" and "Edit"; on Tests / History / JSON it starts folded so the tab's own content is in view.
   Whatever the user chooses is remembered per tab. */
const FLOW_COLLAPSED_DEFAULT = { try: false, editor: false, tests: true, history: true, json: true };
const FLOW_COLLAPSED_KEY = 'decision.flowCollapsedByMode';

function loadFlowCollapsedPrefs() {
  try { return JSON.parse(localStorage.getItem(FLOW_COLLAPSED_KEY) || '{}') || {}; } catch { return {}; }
}

function isFlowCollapsedFor(mode) {
  const prefs = loadFlowCollapsedPrefs();
  if (typeof prefs[mode] === 'boolean') return prefs[mode];
  // Earlier versions kept a single flag; honor it for the tabs that used to show the flow open.
  if (localStorage.getItem('decision.flowCollapsed') === '1') return true;
  return FLOW_COLLAPSED_DEFAULT[mode] ?? false;
}

function applyFlowCollapsedForMode(mode) {
  toggleFlowCollapsed(isFlowCollapsedFor(mode), { persist: false });
}

function toggleFlowCollapsed(force, { persist = true } = {}) {
  const card = document.querySelector('.canvas-card');
  if (!card) return;
  const collapsed = typeof force === 'boolean' ? force : !card.classList.contains('is-collapsed');
  card.classList.toggle('is-collapsed', collapsed);
  if (collapsed) {
    state.flowSelection = null;
    if (state.flowFocused) toggleFlowFocus(false);
  }
  updateFlowCollapseButton();
  if (persist) {
    const prefs = loadFlowCollapsedPrefs();
    prefs[state.profileMode] = collapsed;
    localStorage.setItem(FLOW_COLLAPSED_KEY, JSON.stringify(prefs));
  }
  if (!collapsed) renderFlowDiagram();
}

/* SVG Node-Based Flow Diagram Renderer (theme-aware via --flow-* CSS variables) */
function renderFlowDiagram() {
  const svg = document.getElementById('flowSvg');
  if (!state.doc) {
    svg.innerHTML = '';
    return;
  }

  const p = state.doc.profile;
  const exec = state.lastExecution;
  const questions = p.questions || [];
  const routes = p.routes || [];
  const selected = state.flowSelection;
  const selectedKey = selected === 'input' || selected === 'gate' ? selected
    : questions.includes(selected) ? 'q' + questions.indexOf(selected)
    : routes.includes(selected) ? 'r' + routes.indexOf(selected) : '';
  if (!selectedKey) state.flowSelection = null;
  const th = Number(p.threshold ?? 0.75);
  const warnTh = Math.max(0, th - Number(p.warnBand ?? 0.15));
  const fc = flowPalette();
  const colorMap = fc.tones;

  const ansMap = new Map((exec?.answers || []).map(a => [a.name.toLowerCase(), a]));
  const activeRouteId = exec?.route || '';
  const activeCase = state.doc.testSuite?.cases?.[state.selectedCaseIndex];
  const ctxPreview = (document.getElementById('playContextText').value || t('flow.noInput')).trim();

  const qCount = Math.max(1, questions.length);
  const rCount = Math.max(1, routes.length);
  // Lay out at 1 SVG unit = 1 CSS px so text renders at its real size.
  const host = svg.parentElement;
  const W = Math.min(1400, Math.max(644, host.clientWidth - 24));
  const rowH = state.flowDetailed ? 94 : 68, gapY = 16, step = rowH + gapY;
  const height = Math.max(230, Math.max(qCount, rCount) * step + 48);
  svg.setAttribute('viewBox', `0 0 ${W} ${height}`);
  svg.style.setProperty('--diagram-height', height + 'px');
  svg.style.width = `${W}px`;

  const compact = W < 860;
  const pad = 6, gap = Math.round(W * (compact ? 0.039 : 0.048));
  const avail = W - pad * 2 - gap * 3;
  const inW = Math.round(avail * 0.19), gW = Math.max(132, Math.round(avail * 0.18));
  const qW = Math.round((avail - inW - gW) * 0.48);
  const rW = avail - inW - qW - gW;
  const inX = pad, qX = inX + inW + gap, gX = qX + qW + gap, rX = gX + gW + gap;
  const midY = height / 2 + 14;
  const center = (idx, count) => midY + (idx - (count - 1) / 2) * step;
  const primary = p.primaryQuestion || questions.find(q => q.kind === 'boolean')?.name || questions[0]?.name;
  const activeRoute = routes.find(r => r.id === activeRouteId);
  const questionIndex = name => questions.findIndex(q => q.name?.toLowerCase() === name?.toLowerCase());
  const reason = explainRoute(exec);
  const activeQuestion = reason ? questionIndex(reason.name) : -1;
  // A compound (AND/OR) route is decided by several questions at once.
  const activeQuestions = reason ? (reason.names || [reason.name]).map(questionIndex).filter(i => i >= 0) : [];
  const info = colorMap.info;
  const details = new Map();

  const column = (x, width, key) =>
    `<text x="${x + width / 2}" y="23" text-anchor="middle" font-size="12" font-weight="500" fill="${fc.muted}">${esc(t(key))}</text>`;
  let out = column(inX, inW, 'flow.colInput') + column(qX, qW, 'flow.colQuestions')
    + column(gX, gW, 'flow.colGate') + column(rX, rW, 'flow.colRoutes');

  const edge = (key, x, from, to, active, color) => {
    const d = `M ${x} ${from} C ${x + gap * .55} ${from}, ${x + gap * .45} ${to}, ${x + gap} ${to}`;
    return `<path class="flow-edge${active ? ' is-active' : ''}" data-path="${key}" d="${d}" fill="none" stroke="${active ? color : fc.arrowMuted}"/>`;
  };
  questions.forEach((q, i) => {
    const y = center(i, qCount);
    const active = activeQuestions.includes(i);
    out += edge(`q${i}`, inX + inW, midY, y, active, info.stroke);
    out += edge(`q${i}`, qX + qW, y, midY, active, info.stroke);
  });
  routes.forEach((r, i) => {
    const tone = colorMap[r.color] || info;
    out += edge(`r${i}`, gX + gW, midY, center(i, rCount), r === activeRoute, tone.stroke);
  });

  const glyphs = {
    input: 'M4 2h8l4 4v12H4z M12 2v5h4 M7 10h6 M7 14h4',
    boolean: 'M3 10l5 5 9-10',
    choice: 'M3 5h2m3 0h9M3 10h2m3 0h9M3 15h2m3 0h9',
    score: 'M4 16v-4m6 4V4m6 12V8'
  };
  const icon = (key, tone) => `<g transform="${compact ? 'translate(9 22) scale(.75)' : 'translate(12 18)'}">
    <rect width="32" height="32" rx="8" fill="${tone.stroke}" fill-opacity=".12"/>
    <path transform="translate(6 6)" d="${glyphs[key]}" stroke="${tone.text}" stroke-width="1.65" fill="none" stroke-linecap="round" stroke-linejoin="round"/>
  </g>`;
  const textX = compact ? 40 : 54;
  const label = (x, y, width, value, color = fc.text, size = 13, weight = 550) =>
    `<text x="${x}" y="${y}" font-size="${size}" font-weight="${weight}" fill="${color}" data-fit="${width}">${esc(value)}</text>`;
  function memoMark(width, note) {
    if (!String(note || '').trim()) return '';
    return `<text class="flow-memo-mark" x="${width - 10}" y="16" font-size="12" text-anchor="end" fill="${(colorMap.warn || info).text}">✎<title>${esc(note)}</title></text>`;
  }

  function node(key, x, y, width, height, heading, detail, content, tone) {
    details.set(key, { heading, detail });
    return `<g class="svg-node" data-node="${key}" transform="translate(${x} ${y})" role="button" tabindex="0"
               aria-label="${esc(heading + ' · ' + detail)}" aria-pressed="${selectedKey === key}"
               aria-controls="flowDetail">
      <rect class="node-ring" x="-4" y="-4" width="${width + 8}" height="${height + 8}" rx="14" fill="none" pointer-events="none"/>
      <rect class="node-rect" width="${width}" height="${height}" rx="10" fill="${tone?.fill || fc.node}" stroke="${tone?.stroke || fc.line}"/>
      ${content}
    </g>`;
  }

  const inputTitle = activeCase ? activeCase.id : t('flow.inputText');
  const contextKind = document.getElementById('playContextKind').value;
  out += node('input', inX, midY - 54, inW, 108, inputTitle, ctxPreview,
    icon('input', info)
    + label(textX, 29, inW - textX - 8, inputTitle)
    + label(textX, 47, inW - textX - 8, contextKind, fc.muted, 12, 400)
    + `<foreignObject x="12" y="60" width="${inW - 24}" height="36">
         <div xmlns="http://www.w3.org/1999/xhtml" class="flow-input-preview">${esc(ctxPreview)}</div>
       </foreignObject>`);

  questions.forEach((q, idx) => {
    const y = center(idx, qCount) - rowH / 2;
    const ans = ansMap.get(q.name?.toLowerCase());
    const kind = (q.kind || 'boolean').toLowerCase();
    const kindStyle = kind === 'boolean' ? colorMap.info : kind === 'choice' ? colorMap.purple : colorMap.success;
    const isPrimary = q.name === primary;

    let valueText = '';
    let ratio = 0;
    let showThreshold = false;
    if (ans) {
      if (ans.kind === 'boolean') {
        ratio = Number(ans.probability ?? 0);
        valueText = shortPercent(ratio);
        showThreshold = isPrimary || (idx === activeQuestion && !!reason?.gauge);
      } else if (ans.kind === 'choice') {
        ratio = Number(ans.confidence ?? 0);
        valueText = `${ans.value} ${(ratio * 100).toFixed(0)}%`;
      } else if (ans.kind === 'score') {
        const sc = Number(ans.score ?? 1);
        ratio = Math.min(1, Math.max(0, sc / Math.max(1, (q.levels?.length || 3))));
        valueText = `${ans.level} ${sc.toFixed(2)}`;
      } else {
        valueText = 'refused';
      }
    }

    const barW = qW - textX - 10;
    const fillW = Math.round(barW * Math.min(1, Math.max(0, ratio)));
    const thX = textX + barW * (idx === activeQuestion && reason?.gauge ? reason.gauge.target : th);
    const heading = `${q.name} (${kind})${valueText ? ' · ' + valueText : ''}`;
    const role = activeQuestions.includes(idx) ? t('flow.deciding') : routes.some(r => !r.condition?.isDefault && conditionQuestions(r.condition).some(n => questionIndex(n) === idx)) ? '' : t('flow.reference');
    const detail = [role, isPrimary ? t('flow.primaryQuestion') : '', q.instructions, q.note ? `✎ ${q.note}` : ''].filter(Boolean).join(' · ');
    out += node(`q${idx}`, qX, y, qW, rowH, heading, detail,
      icon(kind, kindStyle)
      + memoMark(qW, q.note)
      + label(textX, 23, barW, q.name)
      + label(textX, 43, barW, [valueText || kind, role].filter(Boolean).join(' · '), kindStyle.text, 12, 550)
      + `<rect x="${textX}" y="52" width="${barW}" height="3" rx="1.5" fill="${fc.track}"/>
         <rect x="${textX}" y="52" width="${fillW}" height="3" rx="1.5" fill="${kindStyle.stroke}"/>`
      + (state.flowDetailed ? label(12, 79, qW - 24, q.instructions || kind, fc.soft, 12, 400) : '')
      + (showThreshold ? `<path d="M ${thX} 49v9" stroke="${fc.text}" stroke-width="1.5"/>` : ''), activeQuestions.includes(idx) ? info : null);
  });

  const gateDetail = [reason?.text, t('flow.gateTooltip', { th: th.toFixed(2), warn: warnTh.toFixed(2), question: primary || '-', value: '' })].filter(Boolean).join(' · ');
  out += node('gate', gX, midY - 54, gW, 108,
    t('flow.gateTitle'), gateDetail,
    label(12, 25, gW - 24, reason?.gateTitle || reason?.name || t('tile.threshold'), info.text, 12, 500)
    + label(12, 51, gW - 24, reason?.gateValue || reason?.comparison || th.toFixed(2), info.text, 15, 650)
    + `<path d="M12 66h${gW - 24}" stroke="${info.stroke}" stroke-opacity=".3"/>`
    + label(12, 90, gW - 24, `warn ≥ ${warnTh.toFixed(2)}`, fc.muted, 12, 450), info);

  routes.forEach((r, idx) => {
    const y = center(idx, rCount) - rowH / 2;
    const active = r === activeRoute;
    const c = colorMap[r.color] || info;
    const condDesc = describeCondition(r.condition, th, warnTh);

    const heading = r.label || r.id;
    const condition = compact && primary && !r.condition?.isDefault && r.condition?.question === primary
      ? condDesc.slice(primary.length).trim()
      : condDesc;
    out += node(`r${idx}`, rX, y, rW, rowH,
      heading, `${condDesc} · ${r.description || r.id}${r.note ? ` · ✎ ${r.note}` : ''}`,
      memoMark(rW, r.note)
      + `<text x="${textX / 2}" y="39" font-size="14" font-weight="650" text-anchor="middle" fill="${active ? c.text : fc.muted}">${idx + 1}</text>`
      + (state.flowDetailed ? label(12, 79, rW - 24, r.description || r.id, fc.soft, 12, 400) : '')
      + label(textX, 29, rW - textX - 10, heading, active ? c.text : fc.soft)
      + label(textX, 48, rW - textX - 10, condition, fc.muted, 12, 400), active ? c : null);
  });

  svg.innerHTML = out;
  fitFlowTexts(svg);

  // Preview paths without changing the execution or its checked route.
  const edges = svg.querySelectorAll('.flow-edge');
  const nodes = svg.querySelectorAll('.svg-node');
  const activeKey = activeRoute ? `r${routes.indexOf(activeRoute)}` : '';
  function preview(target) {
    const key = selectedKey || target?.dataset.node || '';
    const route = key.startsWith('r') ? routes[Number(key.slice(1))] : null;
    const qKeys = key.startsWith('q') ? [key]
      : route && !route.condition?.isDefault ? conditionQuestions(route.condition).map(n => `q${questionIndex(n)}`)
      : activeQuestions.map(i => `q${i}`);
    const rKey = route ? key : qKeys.length && qKeys.every(k => activeQuestions.includes(Number(k.slice(1)))) ? activeKey : '';
    svg.classList.toggle('is-tracing', !!key && !selectedKey);
    edges.forEach(edge => edge.classList.toggle('is-traced', !!key && !selectedKey && [...qKeys, rKey].includes(edge.dataset.path)));
    const detail = details.get(key);
    document.getElementById('flowDetailTitle').textContent = detail?.heading || '';
    document.getElementById('flowDetailText').textContent = detail?.detail || t('flow.sub');
  }
  const columns = [
    [svg.querySelector('[data-node="input"]')],
    [...svg.querySelectorAll('[data-node^="q"]')],
    [svg.querySelector('[data-node="gate"]')],
    [...svg.querySelectorAll('[data-node^="r"]')]
  ].filter(column => column.length);
  for (const item of nodes) {
    item.onclick = () => {
      const key = item.dataset.node;
      state.flowSelection = selectedKey === key ? null : key === 'input' || key === 'gate' ? key
        : (key.startsWith('q') ? questions : routes)[Number(key.slice(1))];
      renderFlowDiagram();
      svg.querySelector(`[data-node="${key}"]`)?.focus({ preventScroll: true });
      // In Edit mode the flow is compact and has no detail strip: a node click opens its edit card directly.
      if (state.profileMode === 'editor' && state.flowSelection) editFlowSelection();
    };
    item.onpointerenter = item.onfocus = () => preview(item);
    item.onpointerleave = () => preview(svg.querySelector('.svg-node:focus'));
    item.onblur = () => preview(svg.querySelector('.svg-node:hover'));
    item.onkeydown = e => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        item.dispatchEvent(new MouseEvent('click', { bubbles: true }));
        return;
      }
      if (!['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown'].includes(e.key)) return;
      e.preventDefault();
      const col = columns.findIndex(column => column.includes(item));
      const row = columns[col].indexOf(item);
      const delta = e.key === 'ArrowUp' || e.key === 'ArrowLeft' ? -1 : 1;
      if (e.key === 'ArrowUp' || e.key === 'ArrowDown') {
        columns[col][row + delta]?.focus();
      } else {
        const next = columns[col + delta];
        const active = next?.find(el => el.dataset.node === activeKey || el.dataset.node === `q${activeQuestion}`);
        (active || next?.[0])?.focus();
      }
    };
  }
  const edit = document.getElementById('flowEdit');
  edit.classList.toggle('hidden', !selectedKey);
  document.getElementById('flowClear').classList.toggle('hidden', !selectedKey);
  if (selectedKey) edit.textContent = t(selectedKey === 'input' ? 'flow.editInput' : selectedKey === 'gate'
    ? 'flow.editGate' : selectedKey.startsWith('q') ? 'flow.editQuestion' : 'flow.editRoute');
  preview(null);
}

// Truncate SVG text to its real rendered width.
function fitFlowTexts(svg) {
  svg.querySelectorAll('text[data-fit]').forEach(el => {
    const max = Number(el.dataset.fit);
    const full = el.textContent;
    if (max <= 12) { el.textContent = ''; return; }
    if (el.getComputedTextLength() <= max) return;
    const chars = [...full];
    let lo = 0, hi = chars.length;
    while (lo < hi) {
      const mid = Math.ceil((lo + hi) / 2);
      el.textContent = chars.slice(0, mid).join('') + '…';
      if (el.getComputedTextLength() <= max) lo = mid; else hi = mid - 1;
    }
    el.textContent = lo ? chars.slice(0, lo).join('') + '…' : '';
  });
}

document.fonts?.ready.then(() => renderFlowDiagram());

new MutationObserver(() => renderFlowDiagram())
  .observe(document.documentElement, { attributes: true, attributeFilter: ['data-color-mode'] });

function clearFlowSelection(restoreFocus = false) {
  const key = document.querySelector('#flowSvg [aria-pressed="true"]')?.dataset.node;
  state.flowSelection = null;
  renderFlowDiagram();
  if (restoreFocus && key) document.querySelector(`#flowSvg [data-node="${key}"]`)?.focus({ preventScroll: true });
}

function editFlowSelection() {
  const key = document.querySelector('#flowSvg [aria-pressed="true"]')?.dataset.node;
  if (!key) return;
  if (state.flowFocused) toggleFlowFocus(false);
  if (key === 'input') return focusPlayground();
  if (key === 'gate') return focusThresholdSlider();
  focusProfileCard(key);
}

function showProfileStep(step) {
  const grid = document.querySelector('#tab-editor .editor-grid');
  const buttons = document.querySelectorAll('#tab-editor .profile-steps button');
  buttons.forEach((btn, i) => {
    const active = i + 1 === step;
    btn.classList.toggle('active', active);
    btn.setAttribute('aria-pressed', String(active));
    grid.children[i].classList.toggle('step-inactive', !active);
  });
  grid.scrollTop = 0;
}

function focusProfileCard(key, selector = '[data-edit-focus]') {
  switchTab('editor');
  showProfileStep(key.startsWith('q') ? 2 : 3);
  const card = document.getElementById(`${key[0]}-card-${key.slice(1)}`);
  const field = card?.querySelector(selector);
  const grid = card?.closest('.editor-grid');
  if (grid && grid.scrollHeight > grid.clientHeight) {
    const head = grid.querySelector('.panel-card:not(.step-inactive) > .panel-head');
    grid.scrollTop += card.getBoundingClientRect().top - grid.getBoundingClientRect().top - (head?.offsetHeight || 0);
    field?.scrollIntoView({ block: 'nearest' });
  } else {
    (field || card)?.scrollIntoView({ block: 'nearest' });
  }
  field?.focus({ preventScroll: true });
  flashElement(card);
}

function toggleFlowDensity() {
  state.flowDetailed = !state.flowDetailed;
  document.getElementById('flowDensity').setAttribute('aria-pressed', String(state.flowDetailed));
  toggleFlowCollapsed(false);
}

function toggleFlowFocus(on = !state.flowFocused) {
  state.flowFocused = on;
  const btn = document.getElementById('flowFocus');
  btn.setAttribute('aria-pressed', String(on));
  btn.dataset.i18nTitle = btn.dataset.i18nAriaLabel = on ? 'flow.exitFocus' : 'flow.focus';
  btn.title = t(btn.dataset.i18nTitle);
  btn.setAttribute('aria-label', btn.title);
  document.querySelector('.canvas-card').classList.toggle('flow-focused', on);
  for (const item of document.querySelectorAll('.sidebar, .page-head, .editor-area, #inspector, #tab-try')) item.inert = on;
  placeCaseToolbar();
  if (on) toggleFlowCollapsed(false);
  else renderFlowDiagram();
}

function formatOperatorSymbol(op) {
  switch ((op || '').toLowerCase()) {
    case 'gte': return '≥';
    case 'gt': return '>';
    case 'lte': return '≤';
    case 'lt': return '<';
    case 'eq': return '=';
    case 'neq': return '≠';
    default: return op || '≥';
  }
}

/* Unit Tests Table */
function routeLabel(routeId, routes) {
  if (!routeId) return '—';
  const route = routes.find(item => item.id === routeId);
  if (!route) return t('route.undefined', { id: routeId });
  const name = route.label || route.id;
  return routes.some(r => r !== route && (r.label || r.id) === name) ? `${name} (${route.id})` : name;
}

function setTestFilter(filter) {
  state.testFilter = ['all', 'fail', 'warn'].includes(filter) ? filter : 'all';
  renderTestCasesTable();
}

function toggleTestRow(index) {
  if (state.expandedTestRows.has(index)) state.expandedTestRows.delete(index);
  else state.expandedTestRows.add(index);
  renderTestCasesTable();
}

async function rerunFailedTests() {
  if (!state.doc) return;
  const cases = state.doc.testSuite?.cases || [];
  const indexes = cases
    .map((_, i) => i)
    .filter(i => ['fail', 'error'].includes(state.lastSuiteResult?.cases?.[i]?.status));
  const button = document.getElementById('rerunFailedTestsBtn');
  // Never merge Live results into Mock ones, or the other way round.
  if (!indexes.length || !button || isOtherMode(state.lastSuiteResult.mode)) return;
  button.disabled = true;
  button.classList.add('is-busy');
  try {
    const suite = state.lastSuiteResult;
    const subset = { ...state.doc.testSuite, cases: indexes.map(i => cases[i]) };
    const res = await api('/api/test-run-draft', {
      method: 'POST',
      body: JSON.stringify({
        profileKey: state.doc.profileKey,
        profile: state.doc.profile,
        testSuite: subset,
        mode: state.mode,
        thresholdOverride: Number(state.doc.profile.threshold ?? 0.75)
      })
    });
    if (suite !== state.lastSuiteResult || isOtherMode(res.mode, suite.mode)) return;
    state.previewSeq++;
    indexes.forEach(i => { state.suiteInputs[i] = caseInput(cases[i]); });
    const merged = state.lastSuiteResult?.cases ? [...state.lastSuiteResult.cases] : [];
    indexes.forEach((originalIndex, resultIndex) => {
      merged[originalIndex] = res.cases?.[resultIndex] || merged[originalIndex];
    });
    state.lastSuiteResult = {
      ...(state.lastSuiteResult || {}),
      cases: merged,
      passed: merged.filter(item => item?.status === 'pass').length,
      warned: merged.filter(item => item?.status === 'warn').length,
      failed: merged.filter(item => item?.status === 'fail').length,
      errors: merged.filter(item => item?.status === 'error').length
    };
    renderTestCasesTable();
    renderSuiteBadges();
    renderQuickTestButtons();
    if (indexes.includes(state.selectedCaseIndex)) selectQuickCase(state.selectedCaseIndex);
    if (gateChanged()) scheduleGatePreview();
    showToast(t('toast.rerunDone', { passed: state.lastSuiteResult.passed, warned: state.lastSuiteResult.warned, failed: state.lastSuiteResult.failed }));
  } catch (err) {
    showToast(t('toast.rerunFailed', { msg: err.message }), true);
  } finally {
    button.classList.remove('is-busy');
    button.disabled = isOtherMode(state.lastSuiteResult?.mode) || !['fail', 'error'].some(status =>
      state.lastSuiteResult?.cases?.some(item => item?.status === status)
    );
  }
}

function testDiagnosis(tc, res) {
  const exec = res.execution;
  const { routes, questions } = state.doc.profile;
  const expected = routes.findIndex(r => r.id === tc.expectedRoute);
  const actual = routes.findIndex(r => r.id === res.actualRoute);
  if (!exec || res.status === 'error') return esc(res.message || exec?.errorKind || 'Error');
  if (expected < 0) return esc(t('route.undefined', { id: tc.expectedRoute }));
  if (actual === expected && tc.minProbability == null && tc.maxProbability == null) return esc(res.message || '');
  if (actual === expected) {
    const bounds = [tc.minProbability ?? '−∞', tc.maxProbability ?? '∞'];
    return esc(t('tests.bounds', { value: exec.primaryProbability ?? '—', range: bounds.join(' … ') }));
  }
  const diff = t('tests.diff', { expected: routeLabel(tc.expectedRoute, routes), actual: routeLabel(res.actualRoute, routes) });
  const priority = actual >= 0 && !routes[actual].condition.isDefault &&
    (routes[expected].condition.isDefault || actual < expected);
  const index = priority ? actual : expected;
  const c = routes[index].condition;
  const names = conditionQuestions(c).map(n => n.toLowerCase());
  const answers = exec.answers || [];
  const used = answers.filter(a => names.includes(a.name.toLowerCase()));
  const choice = answers.find(a => a.kind === 'choice' && a.value && !names.includes(a.name.toLowerCase()));
  const other = answers.filter(a => !names.includes(a.name.toLowerCase()) && a.kind !== 'refused');
  const summary = a => a.name + ' = ' + (a.kind === 'boolean' && a.probability != null
    ? shortPercent(a.probability) : a.value ?? a.level ?? a.score ?? '—');
  let rule = describeCondition(c, exec.threshold, exec.warnThreshold);
  const readings = used.map(summary);
  forEachLeafCondition(c, leaf => {
    if (leaf.input) readings.push('input.' + leaf.input + ' = ' + (JSON.stringify(exec.inputValues?.[leaf.input]) ?? '—'));
  });
  let measured = readings.join(' · ');
  let hint = t(priority ? 'tests.priority' : 'tests.checkRule');
  if (!isCompoundCondition(c) && !c.input && used.length) {
    const a = used[0];
    const metric = conditionMetric(c);
    const value = answerMetric(a, metric);
    const target = conditionTarget(c, exec.threshold, exec.warnThreshold);
    if (c.stringValue == null && value != null && target != null) {
      const yesProbability = a.kind === 'boolean' && !metric;
      const fmt = yesProbability ? shortPercent : String;
      rule = a.name + metricSuffix(c.field) + ' ' + formatOperatorSymbol(c.operator || 'gte') + ' ' + fmt(target);
      measured = fmt(value);
      if (!priority && yesProbability && (c.operator || 'gte') === 'gte' && value < target) {
        measured += ' (' + t('tests.shortfall', { gap: Number(((target - value) * 100).toFixed(4)) }) + ')';
        if (choice) hint = t('tests.considerOr', { condition: summary(choice), route: routes[index].label });
      }
    }
  }
  return `<div class="test-diagnosis">
    <strong>${esc(diff)}</strong>
    <div>${esc(t(priority ? 'tests.firstRule' : 'tests.expectedRule'))} <b class="mono">${esc(rule)}</b>
      ${measured ? ' · ' + esc(t('tests.observed')) + ' <b class="mono">' + esc(measured) + '</b>' : ''}</div>
    ${other.length ? '<div class="muted">' + esc(t('tests.unused')) + ' ' + esc(other.map(summary).join(' · ')) + '</div>' : ''}
    <div>${esc(hint)}</div>
    <div><button type="button" class="btn btn-sm" onclick="focusProfileCard('r${index}', '[data-condition-mode]')">${esc(t('tests.editRule', { route: routes[index].label }))}</button>
    ${questions.map((q, i) => names.includes(q.name.toLowerCase()) ? `<button type="button" class="btn btn-sm" onclick="focusProfileCard('q${i}')">${esc(t('tests.editQuestion', { name: q.name }))}</button>` : '').join(' ')}</div>
  </div>`;
}

function renderTestCasesTable() {
  const tbody = document.getElementById('testCasesTbody');
  const profile = state.doc?.profile;
  const questions = profile?.questions || [];
  const primary = profile?.primaryQuestion || questions.find(q => q.kind === 'boolean')?.name || questions[0]?.name;
  const kind = questions.find(q => q.name.toLowerCase() === primary?.toLowerCase())?.kind;
  const header = document.querySelector('#tab-tests .col-prob');
  header.innerHTML = esc(t('tests.primary')) + '<br>' + esc(t('tests.' + (kind || 'colProb'))) +
    '<small title="' + esc(primary || '') + '">' + esc(primary || '') + '</small>';
  const cases = state.doc?.testSuite?.cases || [];
  const routes = state.doc?.profile?.routes || [];
  const failCount = state.lastSuiteResult?.cases?.filter(item => item?.status === 'fail' || item?.status === 'error').length || 0;
  const warnCount = state.lastSuiteResult?.cases?.filter(item => item?.status === 'warn').length || 0;
  document.querySelectorAll('.test-filter-btn').forEach(button => button.classList.toggle('active', button.dataset.filter === state.testFilter));
  const allCountEl = document.getElementById('testFilterAllCount');
  const failCountEl = document.getElementById('testFilterFailCount');
  const warnCountEl = document.getElementById('testFilterWarnCount');
  const rerunButton = document.getElementById('rerunFailedTestsBtn');
  if (allCountEl) allCountEl.textContent = cases.length;
  if (failCountEl) failCountEl.textContent = failCount;
  if (warnCountEl) warnCountEl.textContent = warnCount;
  if (rerunButton && !rerunButton.classList.contains('is-busy')) rerunButton.disabled = failCount === 0 || isOtherMode(state.lastSuiteResult?.mode);
  const rerunCount = document.getElementById('rerunFailedCount');
  if (rerunCount) rerunCount.textContent = failCount;
  if (!cases.length) {
    tbody.innerHTML = `<tr><td colspan="7" class="muted">${esc(t('tests.empty'))}</td></tr>`;
    return;
  }

  const visibleRows = cases.map((tc, i) => {
    const res = state.lastSuiteResult?.cases?.[i];
    const status = res?.status || 'idle';
    const matchesFilter = state.testFilter === 'all'
      || (state.testFilter === 'fail' && (status === 'fail' || status === 'error'))
      || (state.testFilter === 'warn' && status === 'warn');
    if (!matchesFilter) return '';
    const value = res?.execution?.primaryProbability;
    const score = kind === 'score' && res?.execution?.answers?.find(a => a.name.toLowerCase() === primary.toLowerCase());
    const prob = value == null ? '—' : score && score.score == null
      ? esc(t('tests.choice')) + ' ' + shortPercent(value)
      : kind === 'score' ? Number(value) : shortPercent(value);
    const badgeClass = status === 'pass' ? 'badge-pass' : status === 'warn' ? 'badge-warn' : status === 'idle' ? '' : 'badge-fail';
    const actual = routes.find(r => r.id === res?.actualRoute);
    const actualLabel = esc(routeLabel(res?.actualRoute, routes));
    const hasCurrent = routes.some(r => r.id === tc.expectedRoute);
    const expanded = state.expandedTestRows.has(i);
    const failed = status === 'fail' || status === 'error';
    const optionsHtml = [
      ...routes.map(r => `<option title="${esc(r.id)}" value="${esc(r.id)}" ${tc.expectedRoute === r.id ? 'selected' : ''}>${esc(routeLabel(r.id, routes))}</option>`),
      ...(!hasCurrent && tc.expectedRoute ? [`<option value="${esc(tc.expectedRoute)}" selected>${esc(t('route.undefined', { id: tc.expectedRoute }))}</option>`] : [])
    ].join('');

    return `
      <tr data-chat-case="${i}" class="test-case-row ${expanded ? 'is-expanded' : ''} ${failed ? 'is-failed' : ''}">
        <td class="mono"><div class="truncate" title="${esc(tc.id)}">${esc(tc.id)}</div></td>
        <td class="test-context-cell">
          <input class="input-sm test-name" aria-label="${esc(t('tests.colName'))}" title="${esc(tc.name)}" value="${esc(tc.name)}" onchange="this.title = this.value; updateTestCase(${i}, 'name', this.value)" />
          ${expanded
            ? `<textarea class="tc-textarea mono" aria-label="${esc(t('tests.colInput'))}" rows="4" onchange="updateTestCase(${i}, 'contextText', this.value)">${esc(tc.contextText)}</textarea>`
            : `<button class="test-context-preview" type="button" title="${esc(t('tests.contextEditTitle'))}" onclick="toggleTestRow(${i})"><span aria-hidden="true">▸</span><span>${esc(tc.contextText || t('tests.emptyContext'))}</span></button>`}
          ${expanded ? `<button class="test-context-collapse" type="button" onclick="toggleTestRow(${i})">${esc(t('tests.collapse'))}</button>` : ''}
        </td>
        <td>
          <select class="input-sm test-route-editor" aria-label="${esc(t('tests.colExpected'))}" title="${esc(routeLabel(tc.expectedRoute, routes))}" onchange="updateTestCase(${i}, 'expectedRoute', this.value)">
            ${optionsHtml || `<option value="${esc(tc.expectedRoute || '')}">${esc(tc.expectedRoute || '')}</option>`}
          </select>
        </td>
        <td><span class="test-actual-route truncate badge-${esc(actual?.color || 'idle')}" title="${actualLabel}">${actualLabel}</span></td>
        <td class="mono test-prob">${prob}</td>
        <td>
          <span class="badge ${badgeClass}">${esc(status.toUpperCase())}</span>
        </td>
        <td>
          <div class="test-actions">
            <button class="btn btn-ghost btn-sm" type="button" onclick="selectQuickCase(${i});focusPlayground()">${esc(t('tests.show'))}</button>
            <button class="icon-btn test-delete" type="button" title="${esc(t('common.delete'))}" aria-label="${esc(t('common.delete'))}" onclick="deleteTestCase(${i})">${TREE_ICONS.trash}</button>
          </div>
        </td>
      </tr>
      ${failed ? `<tr class="test-route-diff" id="test-diagnosis-${i}" tabindex="-1"><td colspan="7">${testDiagnosis(tc, res)}</td></tr>` : ''}
    `;
  }).join('');
  tbody.innerHTML = visibleRows || `<tr><td colspan="7" class="muted">${esc(t('tests.noFilterMatch'))}</td></tr>`;
}

function updateTestCase(idx, field, val) {
  if (!state.doc?.testSuite?.cases?.[idx]) return;
  state.doc.testSuite.cases[idx][field] = val;
  if (field === 'contextText') {
    state.doc.testSuite.cases[idx].mockAnswers = null;
    if (state.lastSuiteResult) state.lastSuiteResult.cases[idx] = null;
    if (state.selectedCaseIndex === idx) playInputChanged();
  }
  markDirty(true);
  renderQuickTestButtons();
  if (field === 'expectedRoute' || field === 'contextText') {
    renderTestCasesTable();
    scheduleGatePreview();
  }
}

function addBlankTestCase() {
  if (!state.doc) return;
  const cases = state.doc.testSuite.cases;
  const nextNo = String(cases.length + 1).padStart(2, '0');
  const defaultRoute = state.doc.profile.routes?.[0]?.id || 'allow';
  cases.push({
    id: `TC-${nextNo}`,
    name: t('tests.newCaseName', { n: nextNo }),
    caller: 'GUI Unit Test',
    contextKind: state.doc.profile.contextKind || 'text',
    contextText: '',
    expectedRoute: defaultRoute,
    mockAnswers: null
  });
  markDirty(true);
  document.getElementById('tabTestCount').textContent = String(cases.length);
  renderQuickTestButtons();
  renderTestCasesTable();
}

function addPlaygroundAsTestCase() {
  if (!state.doc) return;
  const text = document.getElementById('playContextText').value.trim();
  if (!text) {
    showToast(t('toast.inputEmpty'), true);
    return;
  }
  const cases = state.doc.testSuite.cases;
  const nextNo = String(cases.length + 1).padStart(2, '0');
  const expected = state.lastExecution?.route || state.doc.profile.routes?.[0]?.id || 'allow';
  cases.push({
    id: `TC-${nextNo}`,
    name: t('tests.regressionName', { n: nextNo }),
    caller: 'Playground Capture',
    contextKind: document.getElementById('playContextKind').value || 'text',
    contextText: text,
    expectedRoute: expected,
    mockAnswers: state.lastExecution?.answers?.length ? state.lastExecution.answers : null
  });
  markDirty(true);
  document.getElementById('tabTestCount').textContent = String(cases.length);
  renderQuickTestButtons();
  renderTestCasesTable();
  switchTab('tests');
  showToast(t('toast.addedToTests', { n: nextNo }));
}

function deleteTestCase(idx) {
  if (!state.doc?.testSuite?.cases) return;
  state.doc.testSuite.cases.splice(idx, 1);
  state.suiteInputs.splice(idx, 1);
  state.lastSuiteResult?.cases.splice(idx, 1);
  if (state.selectedCaseIndex === idx) playInputChanged();
  else if (state.selectedCaseIndex > idx) state.selectedCaseIndex--;
  scheduleGatePreview();
  state.expandedTestRows.delete(idx);
  state.expandedTestRows = new Set([...state.expandedTestRows].map(row => row > idx ? row - 1 : row));
  markDirty(true);
  document.getElementById('tabTestCount').textContent = String(state.doc.testSuite.cases.length);
  renderQuickTestButtons();
  renderTestCasesTable();
}

/* Questions & Routes 3-Step Visual Builder */
function populateEditorForm() {
  if (!state.doc) return;
  const p = state.doc.profile;
  document.getElementById('editName').value = p.name || '';
  document.getElementById('editId').value = p.id || '';
  document.getElementById('editDescription').value = p.description || '';
  document.getElementById('editModel').value = p.model || '';
  const th = Number(p.threshold ?? 0.75);
  const wb = Number(p.warnBand ?? 0.15);
  document.getElementById('editThreshold').value = th.toFixed(2);
  document.getElementById('editThresholdRange').value = th.toFixed(2);
  document.getElementById('editWarnBand').value = wb.toFixed(2);
  document.getElementById('editWarnBandRange').value = wb.toFixed(2);
  updateWarnPreviewText(th, wb);
  renderPrimaryQuestionSelect();
  renderQuestionsEditor();
  renderRoutesEditor();
}

function updateWarnPreviewText(th, wb) {
  const el = document.getElementById('editWarnPreview');
  if (el) {
    el.textContent = t('editor.warnPreview', { value: Math.max(0, th - wb).toFixed(2) });
  }
}

function renderPrimaryQuestionSelect() {
  const sel = document.getElementById('editPrimaryQuestion');
  if (!sel || !state.doc) return;
  const qs = state.doc.profile.questions || [];
  const cur = state.doc.profile.primaryQuestion || '';
  const names = qs.map(q => q.name);
  const opts = qs.map(q => `<option value="${esc(q.name)}" ${q.name === cur ? 'selected' : ''}>${esc(q.name)} (${esc(q.kind)})</option>`);
  if (cur && !names.includes(cur)) {
    opts.push(`<option value="${esc(cur)}" selected>${esc(t('route.undefined', { id: cur }))}</option>`);
  }
  sel.innerHTML = opts.length ? opts.join('') : `<option value="">${esc(t('editor.addQuestionOption'))}</option>`;
}

function syncProfileMetaFromEditor() {
  if (!state.doc) return;
  const p = state.doc.profile;
  const prevThreshold = p.threshold, prevBand = p.warnBand;
  p.name = document.getElementById('editName').value;
  p.id = document.getElementById('editId').value;
  p.description = document.getElementById('editDescription').value;
  p.primaryQuestion = document.getElementById('editPrimaryQuestion').value || null;
  p.model = document.getElementById('editModel').value.trim() || null;
  const th = Math.min(0.99, Math.max(0.05, Number(document.getElementById('editThreshold').value || 0.75)));
  const wb = Math.min(0.45, Math.max(0, Number(document.getElementById('editWarnBand').value || 0.15)));
  p.threshold = th;
  p.warnBand = wb;
  document.getElementById('editThresholdRange').value = th.toFixed(2);
  document.getElementById('editWarnBandRange').value = wb.toFixed(2);
  updateWarnPreviewText(th, wb);
  markDirty(true);
  renderProfileHeader();
  renderRoutesEditor();
  if (th !== prevThreshold || wb !== prevBand) scheduleGatePreview();
  else renderFlowDiagram();
}

function syncThresholdPair(val) {
  const num = Math.min(0.99, Math.max(0.05, Number(val)));
  document.getElementById('editThreshold').value = num.toFixed(2);
  document.getElementById('editThresholdRange').value = num.toFixed(2);
  syncProfileMetaFromEditor();
}

function syncWarnBandPair(val) {
  const num = Math.min(0.45, Math.max(0, Number(val)));
  document.getElementById('editWarnBand').value = num.toFixed(2);
  document.getElementById('editWarnBandRange').value = num.toFixed(2);
  syncProfileMetaFromEditor();
}

function applyThresholdPreset(th, wb) {
  document.getElementById('editThreshold').value = Number(th).toFixed(2);
  document.getElementById('editThresholdRange').value = Number(th).toFixed(2);
  document.getElementById('editWarnBand').value = Number(wb).toFixed(2);
  document.getElementById('editWarnBandRange').value = Number(wb).toFixed(2);
  syncProfileMetaFromEditor();
}

function setPrimaryQuestion(name) {
  if (!state.doc) return;
  state.doc.profile.primaryQuestion = name;
  for (const r of state.doc.profile.routes || []) {
    if (r.condition?.useProfileThreshold || r.condition?.useProfileWarnThreshold) {
      r.condition.question = name;
    }
  }
  renderPrimaryQuestionSelect();
  renderQuestionsEditor();
  renderRoutesEditor();
  renderProfileHeader();
  renderFlowDiagram();
  markDirty(true);
}

function renderQuestionsEditor() {
  const container = document.getElementById('questionsEditorList');
  const qs = state.doc?.profile?.questions || [];
  const countChip = document.getElementById('questionsCountChip');
  if (countChip) countChip.textContent = t('common.count', { n: qs.length });

  if (!qs.length) {
    container.innerHTML = `<div class="muted small" style="padding:12px;">${esc(t('q.empty'))}</div>`;
    return;
  }

  const primaryName = state.doc.profile.primaryQuestion || qs[0]?.name;

  container.innerHTML = qs.map((q, i) => {
    const isPrimary = q.name === primaryName;
    const kind = (q.kind || 'boolean').toLowerCase();
    const kindBadge = kind === 'boolean' ? 'badge-info' : kind === 'choice' ? 'chip-purple' : 'badge-pass';

    let detailHtml = '';
    if (kind === 'boolean') {
      detailHtml = `
        <div class="form-grid-2" style="margin-top:10px;">
          <label class="field">
            <span>${esc(t('q.whenTrue'))}</span>
            <textarea class="input" rows="2" placeholder="${esc(t('q.whenTruePh'))}" oninput="updateQuestion(${i},'whenTrue',this.value)">${esc(q.whenTrue)}</textarea>
          </label>
          <label class="field">
            <span>${esc(t('q.whenFalse'))}</span>
            <textarea class="input" rows="2" placeholder="${esc(t('q.whenFalsePh'))}" oninput="updateQuestion(${i},'whenFalse',this.value)">${esc(q.whenFalse)}</textarea>
          </label>
        </div>${explainedByHtml(q, i, qs)}`;
    } else if (kind === 'choice') {
      const opts = q.options || [];
      detailHtml = `
        <div class="row-list-wrap">
          <div class="row-list-head">
            <span class="small muted">${esc(t('q.options'))}</span>
            <button class="btn btn-default btn-sm" type="button" onclick="addChoiceOptionRow(${i})">${esc(t('q.addOption'))}</button>
          </div>
          ${opts.map((o, oi) => `
            <div class="row-editor-item">
              <input class="input-sm mono" placeholder="${esc(t('q.optionValuePh'))}" value="${esc(o.value || '')}" oninput="updateChoiceOptionRow(${i},${oi},'value',this.value)" />
              <input class="input-sm" placeholder="${esc(t('q.optionDescPh'))}" value="${esc(o.description || '')}" oninput="updateChoiceOptionRow(${i},${oi},'description',this.value)" />
              <button class="btn btn-ghost btn-sm" type="button" title="${esc(t('q.removeOption'))}" aria-label="${esc(t('q.removeOption'))}" onclick="removeChoiceOptionRow(${i},${oi})">✕</button>
            </div>
          `).join('')}
        </div>`;
    } else {
      const levels = q.levels || [];
      detailHtml = `
        <div class="row-list-wrap">
          <div class="row-list-head">
            <span class="small muted">${esc(t('q.levels'))}</span>
            <button class="btn btn-default btn-sm" type="button" onclick="addScoreLevelRow(${i})">${esc(t('q.addLevel'))}</button>
          </div>
          ${levels.map((lv, li) => `
            <div class="row-editor-item">
              <input class="input-sm mono" placeholder="${esc(t('q.levelLabelPh'))}" value="${esc(lv.label || '')}" oninput="updateScoreLevelRow(${i},${li},'label',this.value)" />
              <input class="input-sm" placeholder="${esc(t('q.levelDescPh'))}" value="${esc(lv.description || '')}" oninput="updateScoreLevelRow(${i},${li},'description',this.value)" />
              <button class="btn btn-ghost btn-sm" type="button" title="${esc(t('q.removeLevel'))}" aria-label="${esc(t('q.removeLevel'))}" onclick="removeScoreLevelRow(${i},${li})">✕</button>
            </div>
          `).join('')}
        </div>`;
    }

    return `
      <div class="sub-card" id="q-card-${i}">
        <div class="sub-card-head">
          <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">
            <span class="badge ${kindBadge}">${esc(kind)}</span>
            <span class="mono small" style="color:var(--fg-default);font-weight:600;">${esc(q.name || t('q.unset'))}</span>
            ${isPrimary
              ? `<span class="badge badge-pass">${esc(t('q.primaryBadge'))}</span>`
              : `<button class="btn btn-ghost btn-sm" type="button" onclick="setPrimaryQuestion(state.doc.profile.questions[${i}].name)">${esc(t('q.makePrimary'))}</button>`}
          </div>
          <div style="display:flex;align-items:center;gap:4px;">
            <button class="btn btn-ghost btn-sm" type="button" title="${esc(t('common.up'))}" ${i === 0 ? 'disabled' : ''} onclick="moveQuestion(${i}, -1)">↑</button>
            <button class="btn btn-ghost btn-sm" type="button" title="${esc(t('common.down'))}" ${i === qs.length - 1 ? 'disabled' : ''} onclick="moveQuestion(${i}, 1)">↓</button>
            <button class="btn btn-ghost btn-sm" type="button" title="${esc(t('common.duplicate'))}" onclick="duplicateQuestion(${i})">${esc(t('common.duplicate'))}</button>
            <button class="btn btn-danger btn-sm" type="button" onclick="removeQuestion(${i})">${esc(t('common.delete'))}</button>
          </div>
        </div>
        <div class="form-grid-2">
          <label class="field">
            <span>${esc(t('q.name'))}</span>
            <input class="input mono" value="${esc(q.name)}" oninput="updateQuestionName(${i}, this.value)" onblur="endQuestionRename()" />
          </label>
          <label class="field">
            <span>${esc(t('q.instructions'))}</span>
            <textarea class="input" rows="3" data-edit-focus oninput="updateQuestion(${i},'instructions',this.value)">${esc(q.instructions)}</textarea>
          </label>
        </div>
        ${detailHtml}
        <label class="field" style="margin-top:10px;">
          <span>${esc(t('q.label'))} <span class="field-key">label</span></span>
          <input class="input" maxlength="40" value="${esc(q.label || '')}" oninput="updateQuestionLabel(${i}, this.value)" />
          <span class="muted small">${esc(t('q.labelHint'))}</span>
        </label>
        <label class="field memo-field" style="margin-top:10px;">
          <span>${esc(t('memo.label'))} <span class="field-key">note</span></span>
          <textarea class="input" rows="2" placeholder="${esc(t('memo.ph'))}" oninput="updateProfileNote('questions', ${i}, this.value)">${esc(q.note || '')}</textarea>
        </label>
      </div>
    `;
  }).join('');
}

/* Which question says what the "yes" is about, for the reasons in the results. Nothing to pick without a choice or score question. */
function explainedByHtml(q, i, qs) {
  const names = qs.filter(x => (x.kind || 'boolean').toLowerCase() !== 'boolean' && x.name).map(x => x.name);
  if (!names.length && !q.explainedBy) return '';
  if (q.explainedBy && !names.includes(q.explainedBy)) names.push(q.explainedBy);
  return `<label class="field" style="margin-top:10px;">
      <span>${esc(t('q.explainedBy'))} <span class="field-key">explainedBy</span></span>
      <select class="input" onchange="updateExplainedBy(${i}, this.value)"><option value="">${esc(t('q.explainedByNone'))}</option>${names.map(n => `<option value="${esc(n)}"${n === q.explainedBy ? ' selected' : ''}>${esc(n)}</option>`).join('')}</select>
      <span class="muted small">${esc(t('q.explainedByHint'))}</span>
    </label>`;
}

function updateQuestionLabel(idx, text) {
  const q = state.doc.profile.questions[idx];
  if (text.trim()) q.label = text.trim();
  else delete q.label;
  markDirty(true);
}

function updateExplainedBy(idx, name) {
  const q = state.doc.profile.questions[idx];
  if (name) q.explainedBy = name;
  else delete q.explainedBy;
  markDirty(true);
  renderProfileHeader();
}

// While one name field is being edited, the references to rename are the ones that pointed at the
// question when the edit began (not whatever happens to match the text after each keystroke).
function beginQuestionRename(idx) {
  const p = state.doc.profile;
  const original = p.questions[idx].name;
  const leaves = [];
  const collect = c => forEachLeafCondition(c, leaf => { if (leaf.question === original) leaves.push(leaf); });
  for (const r of p.routes || []) collect(r.condition);
  collect(p.escalation?.condition);
  state.qRename = { doc: state.doc, idx, primary: p.primaryQuestion === original, leaves, explained: p.questions.filter(q => original && q.explainedBy === original) };
  return state.qRename;
}

function endQuestionRename() {
  state.qRename = null;
  refreshExplainedBy();
}

/* The lists of names, after a question got another one. The cards stay, so that no field loses the cursor. */
function refreshExplainedBy() {
  const qs = state.doc?.profile?.questions || [];
  document.querySelectorAll('#questionsEditorList select[onchange^="updateExplainedBy"]').forEach(el => {
    const i = Number(/\((\d+)/.exec(el.getAttribute('onchange'))[1]);
    if (qs[i]) el.closest('label').outerHTML = explainedByHtml(qs[i], i, qs);
  });
}

function updateQuestionName(idx, newName) {
  const qs = state.doc.profile.questions;
  let s = state.qRename;
  if (!s || s.doc !== state.doc || s.idx !== idx) s = beginQuestionRename(idx);
  qs[idx].name = newName;
  document.querySelector(`#q-card-${idx} .sub-card-head .mono`).textContent = newName || t('q.unset');
  if (s.primary) state.doc.profile.primaryQuestion = newName;
  for (const leaf of s.leaves) leaf.question = newName;
  for (const q of s.explained) q.explainedBy = newName;
  markDirty(true);
  renderEscalationEditor();
  renderPrimaryQuestionSelect();
  renderRoutesEditor();
  renderProfileHeader();
  renderFlowDiagram();
}

/** Memos (note) on questions and routes: display only, never sent to the model. Cleared text removes the key. */
function updateProfileNote(listName, idx, val) {
  const item = state.doc?.profile?.[listName]?.[idx];
  if (!item) return;
  if (String(val).trim()) item.note = val;
  else delete item.note;
  markDirty(true);
  renderFlowDiagram();
}

function updateQuestion(idx, field, val) {
  state.doc.profile.questions[idx][field] = val;
  markDirty(true);
  renderProfileHeader();
  renderFlowDiagram();
}

function addChoiceOptionRow(qIdx) {
  const q = state.doc.profile.questions[qIdx];
  q.options = q.options || [];
  q.options.push({ value: `option-${q.options.length + 1}`, description: '' });
  markDirty(true);
  renderQuestionsEditor();
  renderRoutesEditor();
  renderProfileHeader();
}

function updateChoiceOptionRow(qIdx, oIdx, field, val) {
  const q = state.doc.profile.questions[qIdx];
  if (!q.options?.[oIdx]) return;
  q.options[oIdx][field] = val;
  markDirty(true);
  renderProfileHeader();
}

function removeChoiceOptionRow(qIdx, oIdx) {
  const q = state.doc.profile.questions[qIdx];
  if (!q.options) return;
  q.options.splice(oIdx, 1);
  markDirty(true);
  renderQuestionsEditor();
  renderRoutesEditor();
  renderProfileHeader();
}

function addScoreLevelRow(qIdx) {
  const q = state.doc.profile.questions[qIdx];
  q.levels = q.levels || [];
  q.levels.push({ label: `Level${q.levels.length + 1}`, description: '' });
  markDirty(true);
  renderQuestionsEditor();
  renderRoutesEditor();
  renderProfileHeader();
}

function updateScoreLevelRow(qIdx, lIdx, field, val) {
  const q = state.doc.profile.questions[qIdx];
  if (!q.levels?.[lIdx]) return;
  q.levels[lIdx][field] = val;
  markDirty(true);
  renderProfileHeader();
}

function removeScoreLevelRow(qIdx, lIdx) {
  const q = state.doc.profile.questions[qIdx];
  if (!q.levels) return;
  q.levels.splice(lIdx, 1);
  markDirty(true);
  renderQuestionsEditor();
  renderRoutesEditor();
  renderProfileHeader();
}

function moveQuestion(idx, delta) {
  const qs = state.doc.profile.questions;
  const target = idx + delta;
  if (target < 0 || target >= qs.length) return;
  [qs[idx], qs[target]] = [qs[target], qs[idx]];
  markDirty(true);
  renderPrimaryQuestionSelect();
  renderQuestionsEditor();
  renderProfileHeader();
  renderFlowDiagram();
}

function duplicateQuestion(idx) {
  const qs = state.doc.profile.questions;
  const copy = JSON.parse(JSON.stringify(qs[idx]));
  copy.name = `${copy.name}_copy`;
  qs.splice(idx + 1, 0, copy);
  markDirty(true);
  renderPrimaryQuestionSelect();
  renderQuestionsEditor();
  renderProfileHeader();
  renderFlowDiagram();
}

function addQuestion(kind) {
  if (!state.doc) return;
  const n = state.doc.profile.questions.length + 1;
  const q = { kind, name: `q${n}_${kind}`, instructions: t('q.defaultInstructions') };
  if (kind === 'boolean') { q.whenTrue = ''; q.whenFalse = ''; }
  if (kind === 'choice') { q.options = [{ value: 'option-a', description: '' }, { value: 'option-b', description: '' }]; }
  if (kind === 'score') { q.levels = [{ label: 'Low', description: '' }, { label: 'Medium', description: '' }, { label: 'High', description: '' }]; }
  state.doc.profile.questions.push(q);
  if (!state.doc.profile.primaryQuestion) {
    state.doc.profile.primaryQuestion = q.name;
  }
  markDirty(true);
  renderPrimaryQuestionSelect();
  renderQuestionsEditor();
  renderRoutesEditor();
  renderProfileHeader();
  renderFlowDiagram();
  focusProfileCard('q' + (n - 1));
}

function removeQuestion(idx) {
  const [gone] = state.doc.profile.questions.splice(idx, 1);
  for (const q of state.doc.profile.questions) if (q.explainedBy === gone.name) delete q.explainedBy;
  if (!state.doc.profile.questions.some(q => q.name === state.doc.profile.primaryQuestion)) {
    state.doc.profile.primaryQuestion = state.doc.profile.questions[0]?.name || null;
  }
  markDirty(true);
  renderPrimaryQuestionSelect();
  renderQuestionsEditor();
  renderRoutesEditor();
  renderProfileHeader();
  renderFlowDiagram();
}

function detectRouteMode(cond) {
  if (!cond || cond.isDefault) return 'default';
  if (isCompoundCondition(cond)) return 'compound';
  if (cond.useProfileThreshold) return 'threshold';
  if (cond.useProfileWarnThreshold) return 'warn';
  return 'custom';
}

function describeRouteCondition(r) {
  const th = Number(state.doc?.profile?.threshold ?? 0.75);
  const wb = Number(state.doc?.profile?.warnBand ?? 0.15);
  const warnTh = Math.max(0, th - wb);
  const c = r.condition || {};
  if (c.isDefault) return t('cond.default');
  if (isCompoundCondition(c)) return t(c.all?.length ? 'cond.all' : 'cond.any', { expr: describeCondition(c, th, warnTh) });
  if (c.input) return t('cond.input', { p: c.input, op: formatOperatorSymbol(c.operator || (c.stringValue != null ? 'eq' : 'gte')), v: c.stringValue ?? c.value ?? 0 });
  if (c.useProfileThreshold) return t('cond.threshold', { q: c.question || t('cond.primary'), th: th.toFixed(2) });
  if (c.useProfileWarnThreshold) return t('cond.warn', { q: c.question || t('cond.primary'), th: warnTh.toFixed(2) });
  if (c.stringValue) {
    const neq = (c.operator || 'eq').toLowerCase() === 'neq';
    return t(neq ? 'cond.stringNeq' : 'cond.stringEq', { q: c.question || '', v: c.stringValue });
  }
  const metric = conditionMetric(c);
  if (metric) return t('cond.metric', { q: c.question || '', m: t(`metric.${metric}`), v: c.value ?? 0.5, op: formatOperatorSymbol(c.operator || 'lt') });
  return t('cond.number', { q: c.question || '', v: c.value ?? 0.5, op: formatOperatorSymbol(c.operator || 'gte') });
}

function validateRouteEditor() {
  const routes = state.doc?.profile?.routes || [];
  const questions = state.doc?.profile?.questions || [];
  const cases = state.doc?.testSuite?.cases || [];
  const globalWarnings = [];
  const cardWarnings = routes.map(() => []);
  const defaultIndexes = routes.map((route, i) => route.condition?.isDefault ? i : -1).filter(i => i >= 0);
  const firstDefaultIndex = defaultIndexes[0] ?? -1;

  if (!defaultIndexes.length) globalWarnings.push(t('val.noDefault'));
  if (defaultIndexes.length > 1) globalWarnings.push(t('val.multiDefault', { n: defaultIndexes.length }));
  if (firstDefaultIndex >= 0 && firstDefaultIndex < routes.length - 1) {
    globalWarnings.push(t('val.unreachable', { n: routes.length - firstDefaultIndex - 1 }));
    for (let i = firstDefaultIndex + 1; i < routes.length; i++) cardWarnings[i].push(t('val.unreachableCard'));
  }

  const idCounts = routes.reduce((counts, route) => {
    const id = String(route.id || '');
    counts[id] = (counts[id] || 0) + 1;
    return counts;
  }, {});
  routes.forEach((route, index) => {
    const id = String(route.id || '');
    if (!id.trim()) {
      globalWarnings.push(t('val.emptyId', { n: index + 1 }));
      cardWarnings[index].push(t('val.enterId'));
    } else if (idCounts[id] > 1) {
      cardWarnings[index].push(t('val.dupId', { id }));
    }
    const root = route.condition || {};
    if (!root.isDefault && !root.question && !root.input && !isCompoundCondition(root)) {
      cardWarnings[index].push(t('val.emptyCondition'));
    }
    if (!root.isDefault) forEachLeafCondition(root, condition => {
      if (condition.input != null) {
        if (!String(condition.input).trim()) cardWarnings[index].push(t('val.emptyInput'));
        else if ((state.doc?.profile?.contextKind || 'text') !== 'json') cardWarnings[index].push(t('val.inputNeedsJson'));
        return;
      }
      const question = questions.find(item => item.name === condition.question);
      if (!question) {
        cardWarnings[index].push(t('val.missingQuestion', { q: condition.question }));
      } else if (Object.prototype.hasOwnProperty.call(condition, 'stringValue')) {
        const values = question.kind === 'choice'
          ? (question.options || []).map(option => option.value)
          : question.kind === 'score'
            ? (question.levels || []).map(level => level.label)
            : [];
        if (!values.includes(condition.stringValue)) {
          cardWarnings[index].push(t('val.badValue', { v: condition.stringValue || t('val.empty') }));
        }
      }
    });
  });
  const duplicateIds = Object.keys(idCounts).filter(id => id && idCounts[id] > 1);
  if (duplicateIds.length) globalWarnings.push(t('val.dupIds', { ids: duplicateIds.join(', ') }));

  const definedRouteIds = new Set(routes.map(route => route.id));
  const invalidExpected = cases.filter(testCase => testCase.expectedRoute && !definedRouteIds.has(testCase.expectedRoute));
  if (invalidExpected.length) globalWarnings.push(t('val.invalidExpected', { n: invalidExpected.length }));
  return { globalWarnings, cardWarnings, unreachableFrom: firstDefaultIndex >= 0 && firstDefaultIndex < routes.length - 1 ? firstDefaultIndex + 1 : routes.length };
}

function onRouteDragStart(event, index) {
  state.routeDragIndex = index;
  event.dataTransfer.effectAllowed = 'move';
  event.dataTransfer.setData('text/plain', String(index));
  event.currentTarget.closest('.route-card')?.classList.add('is-dragging');
}

function onRouteDragOver(event, index) {
  event.preventDefault();
  event.dataTransfer.dropEffect = 'move';
  document.querySelectorAll('.route-card.drop-before, .route-card.drop-after').forEach(card => card.classList.remove('drop-before', 'drop-after'));
  const card = event.currentTarget;
  if (state.routeDragIndex === index) return;
  const rect = card.getBoundingClientRect();
  card.classList.add(event.clientY < rect.top + rect.height / 2 ? 'drop-before' : 'drop-after');
}

function onRouteDrop(event, index) {
  event.preventDefault();
  const source = state.routeDragIndex ?? Number(event.dataTransfer.getData('text/plain'));
  const card = event.currentTarget;
  const rect = card.getBoundingClientRect();
  const after = event.clientY >= rect.top + rect.height / 2;
  onRouteDragEnd();
  if (!Number.isInteger(source) || source === index) return;
  const routes = state.doc.profile.routes;
  let insertion = index + (after ? 1 : 0);
  if (source < insertion) insertion--;
  const [route] = routes.splice(source, 1);
  routes.splice(insertion, 0, route);
  markDirty(true);
  renderRoutesEditor();
  renderProfileHeader();
  renderFlowDiagram();
  renderTestCasesTable();
}

function onRouteDragEnd() {
  state.routeDragIndex = null;
  document.querySelectorAll('.route-card.is-dragging, .route-card.drop-before, .route-card.drop-after')
    .forEach(card => card.classList.remove('is-dragging', 'drop-before', 'drop-after'));
}

function renderRouteWarnings() {
  const container = document.getElementById('routesEditorList');
  const validation = validateRouteEditor();
  container.querySelector('.route-validation-warnings')?.remove();
  if (validation.globalWarnings.length) {
    container.insertAdjacentHTML('afterbegin', `<div class="route-validation-warnings" role="status"><strong>${esc(t('routes.warningsTitle'))}</strong><ul>${validation.globalWarnings.map(warning => `<li>${esc(warning)}</li>`).join('')}</ul></div>`);
  }
  validation.cardWarnings.forEach((warnings, i) => {
    const card = document.getElementById(`r-card-${i}`);
    card.classList.toggle('is-unreachable', i >= validation.unreachableFrom);
    card.classList.toggle('has-warning', warnings.length > 0);
    card.querySelector('.route-card-warning')?.remove();
    if (warnings.length) {
      card.querySelector('.route-cond-preview').insertAdjacentHTML('afterend', `<div class="route-card-warning">${warnings.map(warning => `<div>⚠ ${esc(warning)}</div>`).join('')}</div>`);
    }
  });
}

// Editor for one leaf condition (question / compare type / operator / value).
// sub is null for the route's own condition, or the index inside its all/any group.
function routeLeafEditorHtml(i, sub, cond, qs) {
  const subArg = sub == null ? 'null' : sub;
  if (cond.input != null) return routeInputLeafEditorHtml(i, subArg, cond);
  const targetQ = qs.find(q => q.name === cond.question) || qs[0];
  const targetKind = (targetQ?.kind || 'boolean').toLowerCase();
  const metric = conditionMetric(cond);
  const isStringTarget = !metric && (Boolean(cond.stringValue) || (targetKind === 'choice' && cond.value == null));
  const th = Number(state.doc.profile.threshold ?? 0.75);
  const warnTh = Math.max(0, th - Number(state.doc.profile.warnBand ?? 0.15));
  const linked = cond.useProfileThreshold || cond.useProfileWarnThreshold;
  const shownValue = linked ? conditionTarget(cond, th, warnTh).toFixed(2) : (cond.value ?? 0.5);
    const qOptions = qs.map(q => `<option value="${esc(q.name)}" ${cond.question === q.name ? 'selected' : ''}>${esc(q.name)} (${esc(q.kind)})</option>`).join('');
    const valueSuggestions = targetKind === 'choice'
      ? (targetQ?.options || []).map(o => o.value)
      : targetKind === 'score'
        ? (targetQ?.levels || []).map(l => l.label)
        : [];

    const valueInputHtml = isStringTarget
      ? (valueSuggestions.length
          ? `<select class="input-sm mono" onchange="updateRouteCustomCond(${i}, 'stringValue', this.value, ${subArg})">
               ${valueSuggestions.map(v => `<option value="${esc(v)}" ${cond.stringValue === v ? 'selected' : ''}>${esc(v)}</option>`).join('')}
             </select>`
          : `<input class="input-sm mono" placeholder="${esc(t('routes.valuePh'))}" value="${esc(cond.stringValue || '')}" oninput="updateRouteCustomCond(${i}, 'stringValue', this.value, ${subArg})" />`)
      : `<input class="input-sm mono" type="number" step="0.05" value="${esc(shownValue)}" title="${linked ? esc(t('routes.linkedThreshold')) : ''}" oninput="updateRouteCustomCond(${i}, 'value', this.value, ${subArg})" />`;

    return `
        <div class="form-grid-4">
          <label class="field">
            <span>${esc(t('routes.targetQ'))}</span>
            <select class="input-sm mono" onchange="updateRouteCustomQuestion(${i}, this.value, ${subArg})">
              ${qOptions || `<option value="${esc(cond.question || '')}">${esc(cond.question || t('routes.none'))}</option>`}
            </select>
          </label>
          <label class="field">
            <span>${esc(t('routes.compareType'))}</span>
            <select class="input-sm" onchange="updateRouteCustomValueType(${i}, this.value, ${subArg})">
              <option value="number" ${!isStringTarget && !metric ? 'selected' : ''}>${esc(t('routes.byNumber'))}</option>
              <option value="string" ${isStringTarget ? 'selected' : ''}>${esc(t('routes.byString'))}</option>
              ${CONDITION_METRICS.map(m => `<option value="${m}" ${!isStringTarget && metric === m ? 'selected' : ''} title="${esc(t(`metric.${m}Hint`))}">${esc(t(`routes.by.${m}`))}</option>`).join('')}
              <option value="input" title="${esc(t('routes.by.inputHint'))}">${esc(t('routes.by.input'))}</option>
            </select>
          </label>
          <label class="field">
            <span>${esc(t('routes.operator'))}</span>
            <select class="input-sm mono" onchange="updateRouteCustomCond(${i}, 'operator', this.value, ${subArg})">
              ${isStringTarget
                ? `<option value="eq" ${(cond.operator || 'eq') === 'eq' ? 'selected' : ''}>${esc(t('routes.opEq'))}</option>
                   <option value="neq" ${cond.operator === 'neq' ? 'selected' : ''}>${esc(t('routes.opNeq'))}</option>`
                : `<option value="gte" ${(cond.operator || 'gte') === 'gte' ? 'selected' : ''}>gte (≥)</option>
                   <option value="gt" ${cond.operator === 'gt' ? 'selected' : ''}>gt (&gt;)</option>
                   <option value="lte" ${cond.operator === 'lte' ? 'selected' : ''}>lte (≤)</option>
                   <option value="lt" ${cond.operator === 'lt' ? 'selected' : ''}>lt (&lt;)</option>
                   <option value="eq" ${cond.operator === 'eq' ? 'selected' : ''}>eq (=)</option>`}
            </select>
          </label>
          <label class="field">
            <span>${esc(t('routes.value'))}</span>
            ${valueInputHtml}
          </label>
        </div>
    `;
}

// A leaf that reads the JSON input (facts computed by preprocessing) instead of an answer.
function routeInputLeafEditorHtml(i, subArg, cond) {
  const op = cond.operator || (cond.stringValue != null ? 'eq' : 'gte');
  return `
        <div class="form-grid-4">
          <label class="field">
            <span>${esc(t('routes.inputPath'))}</span>
            <input class="input-sm mono" data-pick="route" data-route="${i}" data-sub="${subArg}" ${PICK_ATTRS} value="${esc(cond.input || '')}" title="${esc(cond.input || '')}" placeholder="${esc(t('routes.pathPh'))}" oninput="updateRouteCustomCond(${i}, 'input', this.value, ${subArg})" />
          </label>
          <label class="field">
            <span>${esc(t('routes.compareType'))}</span>
            <select class="input-sm" onchange="updateRouteCustomValueType(${i}, this.value, ${subArg})">
              <option value="number">${esc(t('routes.byNumber'))}</option>
              <option value="string">${esc(t('routes.byString'))}</option>
              <option value="input" selected>${esc(t('routes.by.input'))}</option>
            </select>
          </label>
          <label class="field">
            <span>${esc(t('routes.operator'))}</span>
            <select class="input-sm mono" onchange="updateRouteCustomCond(${i}, 'operator', this.value, ${subArg})">
              ${['eq', 'neq', 'gte', 'gt', 'lte', 'lt'].map(o => `<option value="${o}" ${op === o ? 'selected' : ''}>${o} (${formatOperatorSymbol(o)})</option>`).join('')}
            </select>
          </label>
          <label class="field">
            <span>${esc(t('routes.value'))}</span>
            <span class="pick-value" data-pick-value="${i}:${subArg}">${routeInputValueHtml(i, subArg, cond)}</span>
          </label>
          <div class="pick-note" data-pick-note="${i}:${subArg}">${routeInputNoteHtml(cond.input)}</div>
        </div>`;
}

function routeConditionGroupKey(cond) {
  return cond?.all?.length ? 'all' : 'any';
}

function routeCompoundEditorHtml(i, cond, qs) {
  const key = routeConditionGroupKey(cond);
  const items = cond[key] || [];
  const mixed = cond.all?.length && cond.any?.length;
  const th = Number(state.doc.profile.threshold ?? 0.75);
  const warnTh = Math.max(0, th - Number(state.doc.profile.warnBand ?? 0.15));
  const rows = items.map((child, sub) => {
    const body = isCompoundCondition(child) || child.isDefault
      ? `<div class="compound-nested mono small">${esc(describeCondition(child, th, warnTh))}<div class="muted">${esc(t('routes.nestedJsonOnly'))}</div></div>`
      : routeLeafEditorHtml(i, sub, child, qs);
    return `
      ${sub > 0 ? `<div class="compound-joiner">${key === 'all' ? 'AND' : 'OR'}</div>` : ''}
      <div class="compound-row">
        <div class="compound-row-body">${body}</div>
        <button class="btn btn-ghost btn-sm" type="button" title="${esc(t('routes.removeTerm'))}" aria-label="${esc(t('routes.removeTerm'))}"
                ${items.length <= 1 ? 'disabled' : ''} onclick="removeRouteCompoundTerm(${i}, ${sub})">✕</button>
      </div>`;
  }).join('');
  return `
    <div class="custom-cond-box compound-cond-box">
      <div class="compound-head">
        <label class="field">
          <span>${esc(t('routes.combinator'))}</span>
          <select class="input-sm" onchange="updateRouteCompoundCombinator(${i}, this.value)" ${mixed ? 'disabled' : ''}>
            <option value="all" ${key === 'all' ? 'selected' : ''}>${esc(t('routes.combAll'))}</option>
            <option value="any" ${key === 'any' ? 'selected' : ''}>${esc(t('routes.combAny'))}</option>
          </select>
        </label>
        ${mixed || cond.question ? `<div class="muted small">${esc(t('routes.mixedJsonOnly'))}</div>` : ''}
      </div>
      ${rows}
      <button class="btn btn-ghost btn-sm compound-add" type="button" onclick="addRouteCompoundTerm(${i})">${esc(t('routes.addTerm'))}</button>
    </div>`;
}

function renderRoutesEditor() {
  closePickList();
  const container = document.getElementById('routesEditorList');
  const routes = state.doc?.profile?.routes || [];
  const qs = state.doc?.profile?.questions || [];
  const countChip = document.getElementById('routesCountChip');
  if (countChip) countChip.textContent = t('common.count', { n: routes.length });

  if (!routes.length) {
    container.innerHTML = `<div class="muted small" style="padding:12px;">${esc(t('routes.empty'))}</div>`;
    renderRouteWarnings();
    return;
  }

  const swatches = [
    { key: 'danger', title: t('swatch.danger') },
    { key: 'warn', title: t('swatch.warn') },
    { key: 'success', title: t('swatch.success') },
    { key: 'info', title: t('swatch.info') },
    { key: 'purple', title: t('swatch.purple') }
  ];

  container.innerHTML = routes.map((r, i) => {
    const mode = detectRouteMode(r.condition);
    const cond = r.condition || {};

    let customCondHtml = '';
    if (mode === 'custom') {
      customCondHtml = `<div class="custom-cond-box">${routeLeafEditorHtml(i, null, cond, qs)}</div>`;
    } else if (mode === 'compound') {
      customCondHtml = routeCompoundEditorHtml(i, cond, qs);
    }

    return `
      <div class="sub-card route-card" id="r-card-${i}"
           ondragover="onRouteDragOver(event, ${i})" ondrop="onRouteDrop(event, ${i})">
        <div class="sub-card-head">
          <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">
            <button class="route-drag-handle" type="button" draggable="true" title="${esc(t('routes.dragTitle'))}"
                    aria-label="${esc(t('routes.dragAria', { n: i + 1 }))}" ondragstart="onRouteDragStart(event, ${i})" ondragend="onRouteDragEnd()">⋮⋮</button>
            <span class="priority-pill">#${i + 1}</span>
            <span class="badge badge-${esc(r.color || 'info')}">${esc(r.label || r.id)}</span>
            <span class="mono small muted">${esc(r.id)}</span>
          </div>
          <div style="display:flex;align-items:center;gap:4px;">
            <button class="btn btn-ghost btn-sm" type="button" title="${esc(t('routes.up'))}" ${i === 0 ? 'disabled' : ''} onclick="moveRoute(${i}, -1)">↑</button>
            <button class="btn btn-ghost btn-sm" type="button" title="${esc(t('routes.down'))}" ${i === routes.length - 1 ? 'disabled' : ''} onclick="moveRoute(${i}, 1)">↓</button>
            <button class="btn btn-danger btn-sm" type="button" onclick="removeRoute(${i})">${esc(t('common.delete'))}</button>
          </div>
        </div>
        <div class="route-cond-preview">${esc(describeRouteCondition(r))}</div>
        <div class="form-grid-2">
          <label class="field">
            <span>${esc(t('routes.id'))}</span>
            <input class="input mono" value="${esc(r.id)}" oninput="updateRoute(${i},'id',this.value)" />
          </label>
          <label class="field">
            <span>${esc(t('routes.label'))}</span>
            <input class="input" data-edit-focus value="${esc(r.label)}" oninput="updateRoute(${i},'label',this.value)" />
          </label>
          <div class="field">
            <span>${esc(t('routes.color'))}</span>
            <div class="color-swatches">
              ${swatches.map(sw => `
                <button type="button" class="swatch swatch-${sw.key} ${r.color === sw.key ? 'active' : ''}" title="${esc(sw.title)}" onclick="updateRoute(${i},'color','${sw.key}')"></button>
              `).join('')}
            </div>
          </div>
          <label class="field">
            <span>${esc(t('routes.condType'))}</span>
            <select class="input" data-condition-mode onchange="updateRouteConditionMode(${i}, this.value)">
              <option value="threshold" ${mode === 'threshold' ? 'selected' : ''}>${esc(t('routes.modeThreshold'))}</option>
              <option value="warn" ${mode === 'warn' ? 'selected' : ''}>${esc(t('routes.modeWarn'))}</option>
              <option value="custom" ${mode === 'custom' ? 'selected' : ''}>${esc(t('routes.modeCustom'))}</option>
              <option value="compound" ${mode === 'compound' ? 'selected' : ''}>${esc(t('routes.modeCompound'))}</option>
              <option value="default" ${mode === 'default' ? 'selected' : ''}>${esc(t('routes.modeDefault'))}</option>
            </select>
          </label>
          <label class="field full">
            <span>${esc(t('routes.desc'))}</span>
            <textarea class="input" rows="2" oninput="updateRoute(${i},'description',this.value)">${esc(r.description)}</textarea>
          </label>
          <label class="field">
            <span>${esc(t('routes.agentAction'))} <span class="field-key">agentAction</span></span>
            <select class="input" onchange="updateRouteAgentAction(${i}, this.value)">
              ${agentActionOptions(r.agentAction, t('routes.agentActionNone'))}
            </select>
            <small class="muted">${esc(t('routes.agentActionHelp'))}</small>
          </label>
          <label class="field full memo-field">
            <span>${esc(t('memo.label'))} <span class="field-key">note</span></span>
            <textarea class="input" rows="2" placeholder="${esc(t('memo.ph'))}" oninput="updateProfileNote('routes', ${i}, this.value)">${esc(r.note || '')}</textarea>
          </label>
        </div>
        ${customCondHtml}
      </div>
    `;
  }).join('');
  renderRouteWarnings();
  renderEscalationEditor();
  renderInputContractEditor();
}

/* ---- STEP 4: escalation (cascade). Re-ask with a stronger model when the first answers are unsure. ---- */
function defaultEscalationCondition() {
  const p = state.doc.profile;
  const names = [...new Set((p.routes || []).filter(r => !r.condition?.isDefault).flatMap(r => conditionQuestions(r.condition)))];
  const targets = names.length ? names : [p.primaryQuestion || p.questions?.[0]?.name].filter(Boolean);
  const leaf = name => ({ question: name, field: 'confidence', operator: 'lt', value: 0.8 });
  return targets.length > 1 ? { any: targets.map(leaf) } : leaf(targets[0] || 'hasRisk');
}

function toggleEscalation(on) {
  const p = state.doc.profile;
  if (on) p.escalation = p.escalation || { model: null, condition: defaultEscalationCondition() };
  else delete p.escalation;
  markDirty(true);
  renderEscalationEditor();
  renderProfileHeader();
}

function updateEscalation(field, val) {
  const esc = state.doc.profile.escalation;
  if (!esc) return;
  if (field === 'model') esc.model = String(val).trim() || null;
  else if (field === 'description') esc.description = val || undefined;
  markDirty(true);
  renderProfileHeader();
  // Only the warning depends on the model; re-rendering the inputs would take focus away while typing.
  if (field === 'model') renderEscalationModelWarning();
}

function escalationModelWarningHtml() {
  const p = state.doc.profile;
  const e = p.escalation;
  return e && (!e.model || e.model === p.model) ? `<div class="route-card-warning"><div>⚠ ${esc(t('step4.sameModel'))}</div></div>` : '';
}

function renderEscalationModelWarning() {
  const host = document.getElementById('escalationModelWarning');
  if (host) host.innerHTML = escalationModelWarningHtml();
}

// Edit one leaf of the escalation condition: the condition itself, or term `sub` of its any/all group.
function escalationLeaf(sub) {
  const c = state.doc.profile.escalation.condition;
  return sub == null ? c : c[c.all?.length ? 'all' : 'any'][sub];
}

function updateEscalationLeaf(sub, field, val) {
  const leaf = escalationLeaf(sub);
  if (field === 'value') leaf.value = Number(val);
  else if (field === 'field') {
    leaf.field = val;
    leaf.operator = val === 'tied' ? 'eq' : 'lt';
    leaf.value = val === 'tied' ? 1 : val === 'margin' ? 0.2 : 0.8;
  } else leaf[field] = val;
  markDirty(true);
  renderEscalationEditor();
}

function setEscalationCutoff(cutoff) {
  // Apply a calibration recommendation: escalate whenever any routed answer is below the cutoff.
  const p = state.doc.profile;
  p.escalation = p.escalation || { model: null };
  const base = defaultEscalationCondition();
  const set = leaf => Object.assign(leaf, { value: Number(cutoff) });
  if (base.any) base.any.forEach(set); else set(base);
  p.escalation.condition = base;
  markDirty(true);
  renderEscalationEditor();
  renderProfileHeader();
  showToast(t('step4.applied', { v: Number(cutoff).toFixed(2) }));
}

function escalationLeafHtml(sub, leaf, qs) {
  const metric = conditionMetric(leaf) || 'value';
  const subArg = sub == null ? 'null' : sub;
  const known = qs.some(q => q.name === leaf.question);
  return `<div class="form-grid-4">
    <label class="field"><span>${esc(t('routes.targetQ'))}</span>
      <select class="input-sm mono" onchange="updateEscalationLeaf(${subArg}, 'question', this.value)">
        ${known ? '' : `<option value="${esc(leaf.question || '')}" selected>⚠ ${esc(leaf.question || '—')} (${esc(t('step4.unknownQ'))})</option>`}
        ${qs.map(q => `<option value="${esc(q.name)}" ${leaf.question === q.name ? 'selected' : ''}>${esc(q.name)} (${esc(q.kind)})</option>`).join('')}
      </select>${known ? '' : `<div class="route-card-warning"><div>⚠ ${esc(t('step4.unknownQWarn', { name: leaf.question || '' }))}</div></div>`}</label>
    <label class="field"><span>${esc(t('routes.compareType'))}</span>
      <select class="input-sm" onchange="updateEscalationLeaf(${subArg}, 'field', this.value)">
        ${[...CONDITION_METRICS, 'value'].map(m => `<option value="${m}" ${metric === m ? 'selected' : ''}>${esc(t(m === 'value' ? 'routes.byNumber' : `routes.by.${m}`))}</option>`).join('')}
      </select></label>
    <label class="field"><span>${esc(t('routes.operator'))}</span>
      <select class="input-sm mono" onchange="updateEscalationLeaf(${subArg}, 'operator', this.value)">
        ${['lt', 'lte', 'gte', 'gt', 'eq'].map(op => `<option value="${op}" ${(leaf.operator || 'lt') === op ? 'selected' : ''}>${op} (${formatOperatorSymbol(op)})</option>`).join('')}
      </select></label>
    <label class="field"><span>${esc(t('routes.value'))}</span>
      <input class="input-sm mono" type="number" step="0.05" value="${esc(leaf.value ?? 0.8)}" onchange="updateEscalationLeaf(${subArg}, 'value', this.value)" /></label>
  </div>`;
}

function renderEscalationEditor() {
  const host = document.getElementById('escalationEditor');
  const toggle = document.getElementById('escalationEnabled');
  if (!host || !state.doc) return;
  const p = state.doc.profile;
  const e = p.escalation;
  toggle.checked = !!e;
  if (!e) { host.innerHTML = ''; return; }
  const qs = p.questions || [];
  const c = e.condition || {};
  const key = c.all?.length ? 'all' : 'any';
  const nested = isCompoundCondition(c) && (c.all?.length && c.any?.length || (c[key] || []).some(x => isCompoundCondition(x) || x.stringValue));
  let condHtml;
  if (!isCompoundCondition(c)) condHtml = escalationLeafHtml(null, c, qs);
  else if (nested) condHtml = `<div class="compound-nested mono small">${esc(describeCondition(c, p.threshold, p.threshold - p.warnBand))}<div class="muted">${esc(t('routes.nestedJsonOnly'))}</div></div>`;
  else condHtml = c[key].map((leaf, i) => `${i ? `<div class="compound-joiner">${key === 'all' ? 'AND' : 'OR'}</div>` : ''}${escalationLeafHtml(i, leaf, qs)}`).join('');
  host.innerHTML = `
    <div class="form-grid-2">
      <label class="field">
        <span>${esc(t('step4.model'))} <span class="field-key">escalation.model</span></span>
        <input class="input mono" data-pick="list" data-pick-list="modelSuggestions" ${PICK_ATTRS} value="${esc(e.model || '')}" placeholder="${esc(t('step4.modelPh'))}" oninput="updateEscalation('model', this.value)" />
      </label>
      <label class="field">
        <span>${esc(t('routes.desc'))}</span>
        <input class="input" value="${esc(e.description || '')}" oninput="updateEscalation('description', this.value)" />
      </label>
    </div>
    <div class="custom-cond-box">
      <div class="muted small" style="margin-bottom:6px;">${esc(t('step4.when'))}</div>
      ${condHtml}
    </div>
    <div id="escalationModelWarning">${escalationModelWarningHtml()}</div>`;
}

/* ---- Agent actions: what an agent calling the profile should do after each route (and on failure). ---- */
const AGENT_ACTIONS = ['proceed', 'ask_human', 'stop'];

function agentActionOptions(current, blankLabel) {
  const cur = AGENT_ACTIONS.includes(current) ? current : '';
  return [['', blankLabel], ...AGENT_ACTIONS.map(a => [a, t(`agentAction.${a}`)])]
    .map(([v, label]) => `<option value="${v}"${v === cur ? ' selected' : ''}>${esc(label)}</option>`).join('');
}

function updateRouteAgentAction(idx, val) {
  const r = state.doc.profile.routes[idx];
  if (AGENT_ACTIONS.includes(val)) r.agentAction = val; else delete r.agentAction;
  markDirty(true);
  renderProfileHeader();
  renderInputContractWarnings();
}

function setProfileOnErrorAction(val) {
  const p = state.doc.profile;
  if (AGENT_ACTIONS.includes(val)) p.onErrorAction = val; else delete p.onErrorAction;
  markDirty(true);
  renderProfileHeader();
}

/* ---- STEP 5: input contract. contextKind and the JSON Schema of the input that agents and callers read. ---- */
function conditionInputs(c) {
  const paths = [];
  forEachLeafCondition(c, leaf => {
    const path = leaf.input != null ? String(leaf.input).trim() : '';
    if (path && !paths.includes(path)) paths.push(path);
  });
  return paths;
}

function profileInputPaths(p) {
  const paths = [];
  for (const r of p.routes || []) if (!r.condition?.isDefault) for (const x of conditionInputs(r.condition)) if (!paths.includes(x)) paths.push(x);
  for (const x of conditionInputs(p.escalation?.condition)) if (!paths.includes(x)) paths.push(x);
  return paths;
}

function schemaDeclaresPath(schema, path) {
  let cur = schema;
  for (const seg of path.split('.').map(x => x.trim()).filter(Boolean)) {
    if (cur && cur.items && !cur.properties) {
      cur = cur.items;
      if (/^\d+$/.test(seg)) continue; // "lines.0.amount": an array index selects an item
    }
    const props = cur && typeof cur.properties === 'object' ? cur.properties : null;
    if (!props || !props[seg] || typeof props[seg] !== 'object') return false;
    cur = props[seg];
  }
  return true;
}

// Builds a schema from one sample value: every key present becomes required; null leaves the type open.
function inferSchemaFromSample(v) {
  if (v === null || v === undefined) return {};
  if (Array.isArray(v)) return v.length ? { type: 'array', items: inferSchemaFromSample(v[0]) } : { type: 'array' };
  if (typeof v === 'object') {
    const properties = {};
    for (const [k, x] of Object.entries(v)) properties[k] = inferSchemaFromSample(x);
    return { type: 'object', required: Object.keys(v), properties };
  }
  if (typeof v === 'boolean') return { type: 'boolean' };
  if (typeof v === 'number') return { type: Number.isInteger(v) ? 'integer' : 'number' };
  return { type: 'string' };
}

function inputSampleText() {
  const cases = state.doc?.testSuite?.cases || [];
  const fromCase = cases.find(tc => { try { const v = JSON.parse(tc.contextText || ''); return v && typeof v === 'object'; } catch { return false; } });
  if (fromCase) return fromCase.contextText;
  const play = document.getElementById('playContextText')?.value || '';
  try { const v = JSON.parse(play); if (v && typeof v === 'object') return play; } catch { /* not JSON */ }
  return null;
}

function setProfileContextKind(kind) {
  const p = state.doc.profile;
  p.contextKind = kind === 'json' ? 'json' : 'text';
  markDirty(true);
  renderProfileHeader();
  renderRoutesEditor();
}

function updateInputSchemaText(text) {
  const p = state.doc.profile;
  const status = document.getElementById('inputSchemaStatus');
  const raw = String(text || '').trim();
  if (!raw) {
    delete p.inputSchema;
    state.inputSchemaDraft = null;
    if (status) status.textContent = '';
  } else {
    let parsed;
    try { parsed = JSON.parse(raw); } catch (e) {
      // Keep what the user typed: re-renders restore it, and saving is blocked until it parses.
      state.inputSchemaDraft = { key: state.doc.profileKey, text: String(text), msg: e.message };
      if (status) { status.className = 'route-card-warning'; status.textContent = `⚠ ${t('step5.invalidJson', { msg: e.message })}`; }
      return;
    }
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
      state.inputSchemaDraft = { key: state.doc.profileKey, text: String(text), notObject: true };
      if (status) { status.className = 'route-card-warning'; status.textContent = `⚠ ${t('step5.notObject')}`; }
      return;
    }
    p.inputSchema = parsed;
    if (status) status.textContent = '';
  }
  state.inputSchemaDraft = null;
  markDirty(true);
  renderProfileHeader();
  renderInputContractWarnings();
}

function generateInputSchemaFromSample() {
  const sample = inputSampleText();
  if (!sample) { showToast(t('step5.noSample')); return; }
  const p = state.doc.profile;
  const inferred = inferSchemaFromSample(JSON.parse(sample)), had = !!p.inputSchema;
  // What is written there stays: the descriptions are work the sample cannot give back.
  const added = had ? window.schemaTable.addMissing(p.inputSchema, inferred) : 0;
  if (!had) p.inputSchema = inferred;
  state.inputSchemaDraft = null;
  if (p.contextKind !== 'json') p.contextKind = 'json';
  markDirty(true);
  renderProfileHeader();
  renderRoutesEditor();
  showToast(had ? t(added ? 'step5.addedMissing' : 'step5.nothingMissing', { n: added }) : t('step5.generated'));
}

function renderInputContractWarnings() {
  const host = document.getElementById('inputContractWarnings');
  if (!host || !state.doc) return;
  const p = state.doc.profile;
  const isJson = (p.contextKind || 'text') === 'json';
  const paths = profileInputPaths(p);
  const warnings = [];
  if (p.inputSchema && !isJson) warnings.push(t('step5.schemaNeedsJson'));
  if (isJson && !p.inputSchema && paths.length) warnings.push(t('step5.missingSchema', { paths: paths.slice(0, 3).join(', ') }));
  if (p.inputSchema) for (const path of paths) if (!schemaDeclaresPath(p.inputSchema, path)) warnings.push(t('step5.undeclared', { path }));
  const routes = p.routes || [];
  const missingAction = routes.filter(r => !AGENT_ACTIONS.includes(r.agentAction));
  if (missingAction.length && missingAction.length < routes.length) warnings.push(t('step5.partialActions', { ids: missingAction.map(r => r.id).join(', ') }));
  host.innerHTML = warnings.map(w => `<div class="route-card-warning"><div>⚠ ${esc(w)}</div></div>`).join('');
}

// Text typed into the schema box that does not parse yet; null once it is valid or belongs to another profile.
function inputSchemaDraft() {
  const d = state.inputSchemaDraft;
  if (!d) return null;
  if (d.key !== state.doc?.profileKey) { state.inputSchemaDraft = null; return null; }
  return d;
}

function renderInputContractEditor(force = false) {
  const host = document.getElementById('inputContractEditor');
  if (!host || !state.doc) return;
  const p = state.doc.profile;
  const kind = (p.contextKind || 'text') === 'json' ? 'json' : 'text';
  const draft = inputSchemaDraft();
  const asTable = !draft && window.schemaTable.view(p.inputSchema) === 'table';
  const schemaText = draft ? draft.text : p.inputSchema ? JSON.stringify(p.inputSchema, null, 2) : '';
  const active = document.activeElement?.id === 'inputSchemaText' || window.schemaTable.isEditing();
  if (active && !force) { renderInputContractWarnings(); return; }
  host.innerHTML = `
    <div class="form-grid-2">
      <label class="field">
        <span>${esc(t('step5.kind'))} <span class="field-key">contextKind</span></span>
        <select class="input mono" onchange="setProfileContextKind(this.value)">
          <option value="text"${kind === 'text' ? ' selected' : ''}>${esc(t('step5.kindText'))}</option>
          <option value="json"${kind === 'json' ? ' selected' : ''}>${esc(t('step5.kindJson'))}</option>
        </select>
      </label>
      <label class="field">
        <span>${esc(t('step5.onError'))} <span class="field-key">onErrorAction</span></span>
        <select class="input" onchange="setProfileOnErrorAction(this.value)">
          ${agentActionOptions(p.onErrorAction, t('step5.onErrorDefault'))}
        </select>
      </label>
    </div>
    ${kind === 'json' || p.inputSchema || draft ? `
    <div class="schema-head"><span>${esc(t('step5.schema'))} <span class="field-key">inputSchema</span></span>${window.schemaTable.switchHtml(p.inputSchema, !!draft)}</div>
    <p id="inputSchemaToAi" class="muted small">${esc(t('step5.toAi'))}</p>
    ${asTable ? window.schemaTable.html(p.inputSchema)
      : `<textarea id="inputSchemaText" class="input mono" rows="16" spellcheck="false" aria-label="inputSchema" placeholder="${esc(t('step5.schemaPh'))}" oninput="updateInputSchemaText(this.value)">${esc(schemaText)}</textarea>`}
    <div id="inputSchemaStatus"${draft ? ` class="route-card-warning"` : ''}>${draft ? esc(`⚠ ${draft.notObject ? t('step5.notObject') : t('step5.invalidJson', { msg: draft.msg })}`) : ''}</div>
    <div class="schema-foot">
      ${asTable ? `<button class="btn btn-default btn-sm" type="button" data-schema="add-root">${esc(t('step5.add'))}</button>` : ''}
      <button class="btn btn-default btn-sm" type="button" onclick="generateInputSchemaFromSample()">${esc(t(p.inputSchema ? 'step5.generateMissing' : 'step5.generate'))}</button>
    </div>` : ''}
    <div id="inputContractWarnings"></div>`;
  renderInputContractWarnings();
}

function updateRoute(idx, field, val) {
  state.doc.profile.routes[idx][field] = val;
  markDirty(true);
  if (field === 'color') renderRoutesEditor();
  if (field !== 'description') {
    const head = document.querySelector(`#r-card-${idx} .sub-card-head`);
    const route = state.doc.profile.routes[idx];
    head.querySelector('.mono').textContent = route.id;
    head.querySelector('.badge').textContent = route.label || route.id;
    if (field === 'id') {
      renderRouteWarnings();
    }
    renderTestCasesTable();
  }
  renderProfileHeader();
  renderFlowDiagram();
}

function updateRouteConditionMode(idx, mode) {
  const qs = state.doc.profile.questions || [];
  const qName = state.doc.profile.primaryQuestion || qs[0]?.name || 'isDestructive';
  if (mode === 'default') {
    state.doc.profile.routes[idx].condition = { isDefault: true };
  } else if (mode === 'threshold') {
    state.doc.profile.routes[idx].condition = { question: qName, operator: 'gte', useProfileThreshold: true };
  } else if (mode === 'warn') {
    state.doc.profile.routes[idx].condition = { question: qName, operator: 'gte', useProfileWarnThreshold: true };
  } else if (mode === 'compound') {
    // Keep the current single condition as the first term, then add a second one to combine with.
    const current = state.doc.profile.routes[idx].condition || {};
    const first = !current.isDefault && current.question ? cleanLeafCondition(current) : defaultLeafCondition(qName);
    state.doc.profile.routes[idx].condition = { all: [first, defaultLeafCondition(qs.find(q => q.name !== first.question)?.name || qName)] };
  } else {
    const firstQ = qs[0];
    if (firstQ?.kind === 'choice' && firstQ.options?.length) {
      state.doc.profile.routes[idx].condition = { question: firstQ.name, operator: 'eq', stringValue: firstQ.options[0].value };
    } else {
      state.doc.profile.routes[idx].condition = { question: qName, operator: 'gte', value: 0.7 };
    }
  }
  markDirty(true);
  renderRoutesEditor();
  renderProfileHeader();
  renderFlowDiagram();
}

// Copy only the leaf fields that are set (the server echoes false / null defaults).
function cleanLeafCondition(c) {
  if (c.input != null) {
    const inputLeaf = { input: c.input, operator: c.operator || 'eq' };
    if (c.stringValue != null) inputLeaf.stringValue = c.stringValue; else inputLeaf.value = c.value ?? 0;
    return inputLeaf;
  }
  const leaf = { question: c.question, operator: c.operator || 'gte' };
  if (conditionMetric(c)) leaf.field = conditionMetric(c);
  if (c.stringValue) leaf.stringValue = c.stringValue;
  else if (c.useProfileThreshold) leaf.useProfileThreshold = true;
  else if (c.useProfileWarnThreshold) leaf.useProfileWarnThreshold = true;
  else if (c.value != null) leaf.value = c.value;
  return leaf;
}

function defaultLeafCondition(qName) {
  const q = (state.doc.profile.questions || []).find(item => item.name === qName);
  if (q?.kind === 'choice' && q.options?.length) return { question: q.name, operator: 'eq', stringValue: q.options[0].value };
  if (q?.kind === 'score') return { question: q.name, operator: 'gte', value: 2 };
  return { question: qName, operator: 'gte', value: 0.7 };
}

// The leaf being edited: the route's own condition, or term `sub` of its all/any group.
function routeLeafCondition(idx, sub) {
  const route = state.doc.profile.routes[idx];
  route.condition = route.condition || {};
  if (sub == null) return route.condition;
  return route.condition[routeConditionGroupKey(route.condition)][sub];
}

// Editing a value by hand detaches the leaf from the profile threshold.
function clearThresholdFlags(cond) {
  delete cond.useProfileThreshold;
  delete cond.useProfileWarnThreshold;
}

function refreshRouteConditionViews() {
  markDirty(true);
  renderRoutesEditor();
  renderProfileHeader();
  renderFlowDiagram();
}

function updateRouteCompoundCombinator(idx, key) {
  const cond = state.doc.profile.routes[idx].condition;
  const from = routeConditionGroupKey(cond);
  if (from === key) return;
  cond[key] = cond[from];
  delete cond[from];
  refreshRouteConditionViews();
}

function addRouteCompoundTerm(idx) {
  const cond = state.doc.profile.routes[idx].condition;
  const used = new Set(conditionQuestions(cond));
  const qs = state.doc.profile.questions || [];
  cond[routeConditionGroupKey(cond)].push(defaultLeafCondition((qs.find(q => !used.has(q.name)) || qs[0])?.name || 'isDestructive'));
  refreshRouteConditionViews();
}

function removeRouteCompoundTerm(idx, sub) {
  const cond = state.doc.profile.routes[idx].condition;
  const items = cond[routeConditionGroupKey(cond)];
  if (items.length <= 1) return;
  items.splice(sub, 1);
  refreshRouteConditionViews();
}

function updateRouteCustomQuestion(idx, qName, sub = null) {
  const q = (state.doc.profile.questions || []).find(item => item.name === qName);
  const cond = routeLeafCondition(idx, sub);
  clearThresholdFlags(cond);
  delete cond.field;
  delete cond.input;
  cond.question = qName;
  if (q?.kind === 'choice') {
    cond.operator = 'eq';
    cond.stringValue = q.options?.[0]?.value || '';
    delete cond.value;
  } else if (q?.kind === 'score') {
    cond.operator = 'gte';
    cond.value = 2;
    delete cond.stringValue;
  } else {
    cond.operator = 'gte';
    cond.value = 0.7;
    delete cond.stringValue;
  }
  refreshRouteConditionViews();
}

function updateRouteCustomValueType(idx, valType, sub = null) {
  const cond = routeLeafCondition(idx, sub);
  clearThresholdFlags(cond);
  if (valType === 'input') {
    for (const k of ['question', 'field', 'value']) delete cond[k];
    const item = cond.input ? null : defaultInputItem();
    Object.assign(cond, { input: cond.input || item?.path || 'checks.', operator: 'eq', stringValue: 'true' });
    if (item) fitInputComparison(cond, item);
    refreshRouteConditionViews();
    return;
  }
  if (cond.input != null) {
    delete cond.input;
    cond.question = state.doc.profile.primaryQuestion || state.doc.profile.questions?.[0]?.name || '';
  }
  const q = (state.doc.profile.questions || []).find(item => item.name === cond.question);
  delete cond.field;
  if (CONDITION_METRICS.includes(valType)) {
    // Uncertainty checks: "confidence < 0.7", "margin < 0.2", "tied = 1".
    cond.field = valType;
    cond.operator = valType === 'tied' ? 'eq' : 'lt';
    cond.value = valType === 'tied' ? 1 : valType === 'margin' ? 0.2 : 0.7;
    delete cond.stringValue;
  } else if (valType === 'string') {
    cond.operator = 'eq';
    cond.stringValue = q?.options?.[0]?.value || q?.levels?.[0]?.label || '';
    delete cond.value;
  } else {
    cond.operator = 'gte';
    cond.value = q?.kind === 'score' ? 2 : 0.7;
    delete cond.stringValue;
  }
  refreshRouteConditionViews();
}

function updateRouteCustomCond(idx, field, val, sub = null) {
  const cond = routeLeafCondition(idx, sub);
  if (field === 'inputValue') {
    // Numbers compare numerically (arrays by length); anything else, including true/false, as a string.
    const text = String(val).trim();
    if (text !== '' && Number.isFinite(Number(text))) { cond.value = Number(text); delete cond.stringValue; }
    else { cond.stringValue = text; delete cond.value; }
  } else if (field === 'input') {
    cond.input = String(val).trim();
  } else if (field === 'value') {
    cond.value = Number(val);
    delete cond.stringValue;
    clearThresholdFlags(cond);
  } else if (field === 'stringValue') {
    cond.stringValue = val;
    delete cond.value;
  } else {
    cond[field] = val;
  }
  markDirty(true);
  document.querySelector(`#r-card-${idx} .route-cond-preview`).textContent = describeRouteCondition(state.doc.profile.routes[idx]);
  if (field === 'stringValue' || field === 'input') renderRouteWarnings();
  if (field === 'input') {
    renderInputContractWarnings();
    document.querySelector(`#r-card-${idx} [data-pick-note="${idx}:${sub}"]`).innerHTML = routeInputNoteHtml(cond.input);
    document.querySelector(`#r-card-${idx} [data-pick-value="${idx}:${sub}"]`).innerHTML = routeInputValueHtml(idx, sub, cond);
  }
  renderProfileHeader();
  renderFlowDiagram();
}

function moveRoute(idx, delta) {
  const routes = state.doc.profile.routes;
  const target = idx + delta;
  if (target < 0 || target >= routes.length) return;
  [routes[idx], routes[target]] = [routes[target], routes[idx]];
  markDirty(true);
  renderRoutesEditor();
  renderProfileHeader();
  renderFlowDiagram();
  renderTestCasesTable();
}

function addRoute() {
  const routes = state.doc.profile.routes;
  const newRoute = {
    id: `route-${routes.length + 1}`,
    label: 'NEW ROUTE',
    color: 'info',
    description: t('routes.newDesc'),
    condition: { isDefault: true }
  };
  const defIdx = routes.findIndex(r => r.condition?.isDefault);
  if (defIdx >= 0) {
    newRoute.condition = {
      question: state.doc.profile.primaryQuestion || state.doc.profile.questions?.[0]?.name || 'isDestructive',
      operator: 'gte',
      value: 0.5
    };
    routes.splice(defIdx, 0, newRoute);
  } else {
    routes.push(newRoute);
  }
  markDirty(true);
  renderRoutesEditor();
  renderTestCasesTable();
  renderProfileHeader();
  renderFlowDiagram();
  focusProfileCard('r' + routes.indexOf(newRoute));
}

function removeRoute(idx) {
  state.doc.profile.routes.splice(idx, 1);
  markDirty(true);
  renderRoutesEditor();
  renderTestCasesTable();
  renderProfileHeader();
  renderFlowDiagram();
}

let profileJsonValidateTimer = null;

function profileJsonErrorLocation(message, raw) {
  let position = raw.length;
  const lineColumnMatch = message.match(/line\s+(\d+)\s+column\s+(\d+)/i);
  if (lineColumnMatch) {
    return { line: Number(lineColumnMatch[1]), column: Number(lineColumnMatch[2]) };
  }
  const positionMatch = message.match(/(?:at\s+)?position\s+(\d+)/i);
  if (positionMatch) position = Math.min(Number(positionMatch[1]), raw.length);
  const before = raw.slice(0, position);
  const line = before.split('\n').length;
  const column = position - before.lastIndexOf('\n');
  return { line, column };
}

function validateProfileJsonEditor() {
  const rawEl = document.getElementById('profileRawJson');
  const statusEl = document.getElementById('profileJsonStatus');
  const applyButton = document.getElementById('applyProfileJsonBtn');
  const raw = rawEl?.value ?? rawEl?.textContent ?? '';
  try {
    const parsed = JSON.parse(raw);
    if (!parsed || typeof parsed !== 'object' || !Array.isArray(parsed.questions) || !Array.isArray(parsed.routes)) {
      const error = new Error(t('json.schemaError'));
      error.profileSchema = true;
      throw error;
    }
    if (statusEl) {
      statusEl.textContent = t('json.valid');
      statusEl.className = 'json-status is-valid';
    }
    if (applyButton) applyButton.disabled = false;
    return { valid: true, parsed };
  } catch (err) {
    const location = profileJsonErrorLocation(err.message, raw);
    if (statusEl) {
      statusEl.textContent = t('json.invalid', { line: location.line, column: location.column, msg: err.message });
      statusEl.className = 'json-status is-invalid';
    }
    if (applyButton) applyButton.disabled = true;
    return { valid: false, error: err };
  }
}

function queueProfileJsonValidation() {
  const rawEl = document.getElementById('profileRawJson');
  const same = state.doc && rawEl && rawEl.value === JSON.stringify(state.doc.profile, null, 2);
  state.profileJsonDraft = state.doc && !same ? { key: state.doc.profileKey } : null;
  clearTimeout(profileJsonValidateTimer);
  profileJsonValidateTimer = setTimeout(validateProfileJsonEditor, 250);
}

function buildLineDiff(beforeText, afterText) {
  const before = beforeText.split('\n');
  const after = afterText.split('\n');
  const lcs = Array.from({ length: before.length + 1 }, () => new Uint32Array(after.length + 1));
  for (let i = before.length - 1; i >= 0; i--) {
    for (let j = after.length - 1; j >= 0; j--) {
      lcs[i][j] = before[i] === after[j] ? lcs[i + 1][j + 1] + 1 : Math.max(lcs[i + 1][j], lcs[i][j + 1]);
    }
  }
  const changes = [];
  let i = 0;
  let j = 0;
  while (i < before.length || j < after.length) {
    if (i < before.length && j < after.length && before[i] === after[j]) {
      changes.push({ type: 'context', line: before[i] });
      i++;
      j++;
    } else if (i < before.length && (j >= after.length || lcs[i + 1][j] >= lcs[i][j + 1])) {
      changes.push({ type: 'remove', line: before[i++] });
    } else {
      changes.push({ type: 'add', line: after[j++] });
    }
  }
  const ranges = [];
  changes.forEach((change, index) => {
    if (change.type === 'context') return;
    const start = Math.max(0, index - 2);
    const end = Math.min(changes.length - 1, index + 2);
    if (ranges.length && start <= ranges[ranges.length - 1].end + 1) ranges[ranges.length - 1].end = Math.max(ranges[ranges.length - 1].end, end);
    else ranges.push({ start, end });
  });
  return ranges.map((range, rangeIndex) => {
    const lines = changes.slice(range.start, range.end + 1).map(change => {
      const prefix = change.type === 'add' ? '+' : change.type === 'remove' ? '-' : ' ';
      return `<div class="diff-line diff-${change.type}"><span>${prefix}</span><code>${esc(change.line)}</code></div>`;
    }).join('');
    return `${rangeIndex ? '<div class="diff-separator">…</div>' : ''}${lines}`;
  }).join('');
}

function applyProfileJsonEditor() {
  if (!state.doc) return;
  const validation = validateProfileJsonEditor();
  if (!validation.valid) {
    showToast(t('toast.jsonParseError', { msg: validation.error.message }), true);
    return;
  }
  const parsed = validation.parsed;
  const before = JSON.stringify(state.doc.profile, null, 2);
  const after = JSON.stringify(parsed, null, 2);
  if (before === after) {
    showToast(t('toast.noChanges'));
    return;
  }
  const diffHtml = buildLineDiff(before, after);
  openConfirmModal(t('json.confirmTitle'), '', () => {
    state.flowSelection = null;
    state.profileJsonDraft = null;
    state.inputSchemaDraft = null;
    state.doc.profile = parsed;
    markDirty(true);
    populateEditorForm();
    renderProfileHeader();
    renderTestCasesTable();
    renderFlowDiagram();
    autoRunTests();
    showToast(t('toast.jsonApplied'));
  }, {
    html: `<div class="json-diff-intro">${esc(t('json.diffIntro'))}</div><div class="json-diff">${diffHtml}</div>`,
    wide: true,
    okLabel: t('json.applyOk'),
    okVariant: 'primary'
  });
}

async function saveCurrentProfile() {
  if (!state.doc) return;
  if (inputSchemaDraft()) {
    showToast(t('step5.saveBlocked'), true);
    return false;
  }
  try {
    const res = await api(`/api/profiles/${encodeKeyPath(state.doc.profileKey)}`, {
      method: 'PUT',
      body: JSON.stringify({
        profile: state.doc.profile,
        testSuite: state.doc.testSuite
      })
    });
    state.doc = res.document;
    state.flowSelection = null;
    state.previewSeq++;
    state.tree = res.tree;
    markDirty(false);
    renderTree();
    renderProfileHeader();
    if (state.mode !== 'live') await runCurrentTests(true);
    else {
      // The Live results on screen are for what was just saved: keep them instead of paying for them again.
      renderTestCasesTable();
      scheduleGatePreview();
    }
    showToast(t('toast.saved', { key: state.doc.profileKey }));
    return true;
  } catch (e) {
    showToast(t('toast.saveFailed', { msg: e.message }), true);
    return false;
  }
}

/* Tabs, Modals, Utilities */
const PROFILE_MODES = ['try', 'editor', 'tests', 'history', 'json'];

function switchMode(name) {
  if (!PROFILE_MODES.includes(name)) name = 'try';
  state.profileMode = name;
  document.querySelectorAll('.mode-tabs .nav-tab').forEach(btn => {
    const active = btn.dataset.tab === name;
    btn.classList.toggle('active', active);
    btn.setAttribute('aria-selected', active ? 'true' : 'false');
    btn.tabIndex = active ? 0 : -1;
  });
  document.querySelectorAll('.profile-body .tab-panel').forEach(panel => {
    panel.classList.toggle('active', panel.id === `tab-${name}`);
  });
  // Editing needs room: the flow shrinks, but stays visible next to the result.
  document.querySelector('.canvas-card')?.classList.toggle('is-compact', name === 'editor');
  document.getElementById('profileWorkspace')?.setAttribute('data-mode', name);
  placeCaseToolbar();
  if (!state.flowFocused) applyFlowCollapsedForMode(name);
  document.getElementById('resultPeek')?.classList.toggle('hidden', name !== 'try' || !state.lastExecution);
  if (name === 'history') mountHistory('profile');
  if (name === 'json') refreshProfileRawJson();
  window.renderChatContext?.();
}
// Older callers (pipeline.js, chat.js, desktop shell) still say "tab".
const switchTab = name => switchMode(name === 'batch' ? 'try' : name);

function fillMcpModal() {
  const key = state.selectedKey || 'security/agent-safety-gate';
  const name = state.doc?.profile?.name || key;
  document.getElementById('mcpSnippetPre').textContent = state.meta?.mcpSnippet || '{}';
  const mac = typeof IS_MAC !== 'undefined' && IS_MAC;
  const cli = state.meta?.cliCommand || (mac ? 'dotnet run --project src/Decision.Cli --' : 'dotnet run --project src\\Decision.Cli --');
  const singleCmd = mac
    ? `pwsh ./scripts/Invoke-Decision.ps1 -Profile "${key}" -Text "rm -rf /tmp/old-backup" -Mode ${state.mode}`
    : `.\\scripts\\Invoke-Decision.ps1 -Profile "${key}" -Text "Remove-Item C:\\Prod\\*.bak -Force" -Mode ${state.mode}`;
  document.getElementById('cliSnippetPre').textContent = [
    t('cli.single'),
    singleCmd,
    ``,
    t('cli.tests'),
    `${cli} test "${key}" --mode ${state.mode}`,
    `${cli} test --mode ${state.mode}`
  ].join('\n');

  const editPromptEl = document.getElementById('aiCollabEditPromptPre');
  if (editPromptEl) {
    editPromptEl.textContent = t('prompt.edit', { key, name });
  }

  const newPromptEl = document.getElementById('aiCollabNewPromptPre');
  if (newPromptEl) {
    newPromptEl.textContent = t('prompt.new');
  }
}

function openMcpModal() {
  const integrationMenu = document.getElementById('integrationMenu');
  if (integrationMenu) integrationMenu.open = false;
  fillMcpModal();
  document.getElementById('mcpModal').classList.remove('hidden');
  window.resetMcpRegister?.();
}

function closeModal(id) {
  if (id === 'pipeCodeEditorModal') return window.closeCodeEditorModal();
  document.getElementById(id).classList.add('hidden');
  if (id === 'confirmModal' && state.confirmOnCancel) { // ✕, Esc or a click outside is also a "no": whoever asked is waiting.
    const onCancel = state.confirmOnCancel;
    state.confirmOnCancel = null;
    onCancel();
  }
  if (id === 'pipelineScheduleModal' || id === 'pipelineEnvModal' || id === 'mcpModal') window.renderChatContext?.();
}

function closeModalOnBackdrop(e, id) {
  if (e.target.id === id) closeModal(id);
}

async function copyTextById(id) {
  const el = document.getElementById(id);
  const text = el ? (el.tagName === 'TEXTAREA' || el.tagName === 'INPUT' ? el.value : el.textContent) || '' : '';
  try {
    await navigator.clipboard.writeText(text);
    showToast(t('toast.copied'));
  } catch {
    showToast(t('toast.copyFailed'), true);
  }
}

/* Busy state for long-running buttons */
function setBusy(btn, busy) {
  if (!btn) return;
  btn.disabled = busy;
  btn.classList.toggle('is-busy', busy);
  if (busy) btn.setAttribute('aria-busy', 'true');
  else btn.removeAttribute('aria-busy');
}

/* Model suggestions (datalist) */
const modelSuggestionCache = {};
async function loadModelSuggestions(mode = state.mode) {
  const list = document.getElementById('modelSuggestions');
  if (!list) return;
  const fill = models => {
    list.innerHTML = (models || [])
      .filter(m => m && m.id)
      .map(m => `<option value="${esc(m.id)}">${esc(m.name && m.name !== m.id ? m.name : '')}</option>`)
      .join('');
  };
  if (modelSuggestionCache[mode]) {
    fill(modelSuggestionCache[mode]);
    return;
  }
  try {
    const models = await api(`/api/models?mode=${encodeURIComponent(mode)}`);
    if (!Array.isArray(models)) throw new Error('unexpected response');
    modelSuggestionCache[mode] = models;
    fill(models);
  } catch {
    if (mode !== 'mock') loadModelSuggestions('mock');
  }
}

/* Color theme: system / light / dark */
const THEME_STORAGE_KEY = 'decision.theme';
const themeMedia = window.matchMedia ? window.matchMedia('(prefers-color-scheme: light)') : null;

function getThemePreference() {
  const v = localStorage.getItem(THEME_STORAGE_KEY);
  return v === 'light' || v === 'dark' ? v : 'system';
}

function applyTheme() {
  const pref = getThemePreference();
  const mode = pref === 'system' ? (themeMedia?.matches ? 'light' : 'dark') : pref;
  const changed = document.documentElement.getAttribute('data-color-mode') !== mode;
  document.documentElement.setAttribute('data-color-mode', mode);
  document.querySelector('meta[name="color-scheme"]')?.setAttribute('content', mode);
  document.querySelector('meta[name="theme-color"]')?.setAttribute('content', mode === 'light' ? '#f5f5f5' : '#111111');
  document.querySelectorAll('.theme-btn[data-theme]').forEach(b => {
    const on = b.dataset.theme === pref;
    b.classList.toggle('active', on);
    b.setAttribute('aria-checked', on ? 'true' : 'false');
    b.tabIndex = on ? 0 : -1;
  });
  if (changed && state.doc) {
    try { renderFlowDiagram(); } catch (e) { console.warn('Flow re-render failed', e); }
  }
}

function setThemePreference(pref) {
  localStorage.setItem(THEME_STORAGE_KEY, pref === 'light' || pref === 'dark' ? pref : 'system');
  applyTheme();
}

function setupTheme() {
  applyTheme();
  themeMedia?.addEventListener?.('change', () => {
    if (getThemePreference() === 'system') applyTheme();
  });
  document.querySelector('.theme-switch')?.addEventListener('keydown', e => {
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
    const order = ['system', 'light', 'dark'];
    const idx = order.indexOf(getThemePreference());
    const next = order[(idx + (e.key === 'ArrowRight' ? 1 : order.length - 1)) % order.length];
    e.preventDefault();
    setThemePreference(next);
    document.querySelector(`.theme-btn[data-theme="${next}"]`)?.focus();
  });
}

/* UI language: en / ja (dictionary and t() live in i18n.js) */
function setI18nText(el, key) {
  if (!el) return;
  el.dataset.i18n = key;
  el.textContent = t(key);
}

function batchSkipReason(it) {
  if (it?.skipReasonKey) return t(it.skipReasonKey, it.skipReasonParams);
  return it?.skipReason;
}

function updateFlowCollapseButton() {
  const btn = document.getElementById('flowCollapseBtn');
  if (!btn) return;
  const collapsed = !!document.querySelector('.canvas-card')?.classList.contains('is-collapsed');
  btn.setAttribute('aria-expanded', String(!collapsed));
  btn.title = t(collapsed ? 'flow.expand' : 'flow.collapse');
}

function setLanguage(lang) {
  if (lang === getLang()) return;
  storeLang(lang);
  applyI18n();
  rerenderForLanguage();
  syncDesktopWindowState();
}

function isModalOpen(id) {
  const el = document.getElementById(id);
  return !!el && !el.classList.contains('hidden');
}

function rerenderForLanguage() {
  const safe = fn => {
    try { fn(); } catch (e) { console.warn('Language re-render failed', e); }
  };
  safe(renderTree);
  safe(updateFlowCollapseButton);
  safe(renderBatchFilterChips);
  const runLabel = document.querySelector('#playRunBtn .btn-label');
  if (runLabel && !state.playAbort) runLabel.textContent = t(state.mode === 'live' ? 'run.live' : 'run.button');
  if (state.doc) {
    safe(renderSuiteBadges);
    safe(renderQuickTestButtons);
    safe(renderTestCasesTable);
    safe(renderPrimaryQuestionSelect);
    safe(renderQuestionsEditor);
    safe(renderRoutesEditor);
    safe(renderFlowDiagram);
    if (state.playAbort) safe(renderPendingAnswers);
    else safe(renderExecutionSummary);
    if (document.getElementById('profileJsonStatus')?.textContent) safe(validateProfileJsonEditor);
  }
  if (state.batchItems.length) safe(renderBatchTable);
  if (state.lastBatchSummary && !document.getElementById('batchSummaryBar')?.classList.contains('hidden')) {
    safe(() => renderBatchSummary(state.lastBatchSummary));
  }
  if (isModalOpen('newProfileModal')) safe(renderTemplatePicker);
  if (isModalOpen('transferProfileModal')) {
    document.getElementById('transferSourceHint').textContent = t('transfer.source', { key: state.transferSourceKey });
  }
  if (isModalOpen('mcpModal')) { safe(fillMcpModal); safe(() => window.renderMcpRegister?.()); }
  if (isHistoryVisible()) {
    safe(renderHistoryMeta);
    safe(renderHistoryTable);
  }
  window.renderPipelineUi?.();
  window.renderChatUi?.();
}

function setupLanguageSwitch() {
  applyI18n();
  document.querySelector('.lang-switch')?.addEventListener('keydown', e => {
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
    const next = getLang() === 'en' ? 'ja' : 'en';
    e.preventDefault();
    setLanguage(next);
    document.querySelector(`.lang-btn[data-lang="${next}"]`)?.focus();
  });
}

/* Resizable sidebar */
const SIDEBAR_WIDTH_KEY = 'decision.sidebarWidth';
const SIDEBAR_WIDTH_DEFAULT = 264;

function applySidebarWidth(width) {
  const n = Number(width);
  const w = Math.min(480, Math.max(220, Math.round(Number.isFinite(n) ? n : SIDEBAR_WIDTH_DEFAULT)));
  document.documentElement.style.setProperty('--sidebar-width', `${w}px`);
  document.getElementById('sidebarResizer')?.setAttribute('aria-valuenow', String(w));
  return w;
}

// direction is positive when the pane is above the divider.
function setupHeightResizer({ handle, pane, container, key, direction, maxHeight, onDrag, onResize }) {
  const min = Number(handle.getAttribute('aria-valuemin'));
  const max = () => Math.max(min, Math.floor(maxHeight()));
  const saved = Number(localStorage.getItem(key));
  if (Number.isFinite(saved) && saved >= min) pane.style.setProperty('--pane-height', saved + 'px');
  function resize(height) {
    const value = Math.round(Math.min(max(), Math.max(min, height)));
    pane.style.setProperty('--pane-height', value + 'px');
    onDrag?.();
  }
  function reset() {
    pane.style.removeProperty('--pane-height');
    localStorage.removeItem(key);
  }
  let drag;
  handle.addEventListener('pointerdown', ev => {
    if (ev.button !== 0 || drag) return;
    handle.setPointerCapture(ev.pointerId);
    drag = { id: ev.pointerId, y: ev.clientY, height: pane.offsetHeight };
  });
  handle.addEventListener('pointermove', ev => {
    if (drag?.id === ev.pointerId && (drag.moved || ev.clientY !== drag.y)) {
      drag.moved = true;
      resize(drag.height + direction * (ev.clientY - drag.y));
    }
  });
  handle.addEventListener('lostpointercapture', ev => {
    if (drag?.id !== ev.pointerId) return;
    if (drag.moved && handle.offsetWidth) localStorage.setItem(key, String(pane.offsetHeight));
    drag = null;
  });
  handle.addEventListener('dblclick', reset);
  handle.addEventListener('keydown', ev => {
    if (ev.key === 'Enter') return reset();
    if (!['ArrowUp', 'ArrowDown'].includes(ev.key)) return;
    ev.preventDefault();
    resize(pane.offsetHeight + direction * (ev.key === 'ArrowUp' ? -20 : 20));
    localStorage.setItem(key, String(pane.offsetHeight));
  });
  const observer = new ResizeObserver(() => {
    if (!handle.offsetWidth) return;
    pane.style.setProperty('--pane-max-height', max() + 'px');
    handle.setAttribute('aria-valuenow', pane.offsetHeight);
    handle.setAttribute('aria-valuemax', max());
    onResize?.();
  });
  observer.observe(container);
  observer.observe(pane);
  observer.observe(handle);
}

function setupProfileFlowResize() {
  const container = document.querySelector('.profile-body');
  const pane = container.querySelector('.flow-canvas-scroll');
  const card = container.querySelector('.canvas-card');
  setupHeightResizer({
    handle: document.getElementById('profileFlowResize'), pane, container,
    key: 'decision.profileFlowHeight', direction: 1,
    maxHeight: () => container.clientHeight - (card.offsetHeight - pane.offsetHeight) - 260
  });
}

function setupInspectorResizer(handle) {
  const grid = handle.parentElement;
  const pane = document.getElementById(handle.getAttribute('aria-controls'));
  const key = 'decision.' + pane.id + 'Width';
  const min = Number(handle.getAttribute('aria-valuemin'));
  // Leave room for the flow and the divider even when chat opens.
  const reserved = pane.id === 'pipeInspector' ? 320 : 400;
  const max = () => Math.max(min, grid.clientWidth - reserved);
  const width = () => Math.round(pane.getBoundingClientRect().width);
  function applyWidth(w) {
    grid.style.setProperty('--pane-width', `min(${w}px, max(${min}px, 100% - ${reserved}px))`);
  }
  function resize(value) {
    const w = Math.round(Math.max(min, Math.min(max(), value)));
    applyWidth(w);
    return w;
  }
  function reset() {
    grid.style.removeProperty('--pane-width');
    localStorage.removeItem(key);
  }
  const saved = Number(localStorage.getItem(key));
  // Restore without measuring the grid, which may still be hidden.
  if (saved >= min && Number.isFinite(saved)) applyWidth(saved);
  const observer = new ResizeObserver(() => {
    if (!handle.offsetWidth) return;
    handle.setAttribute('aria-valuenow', width());
    handle.setAttribute('aria-valuemax', Math.max(width(), max()));
  });
  observer.observe(grid);
  observer.observe(pane);

  let drag;
  handle.addEventListener('pointerdown', e => {
    if (e.button !== 0 || drag) return;
    e.preventDefault();
    handle.setPointerCapture(e.pointerId);
    drag = { id: e.pointerId, x: e.clientX, width: width() };
    handle.classList.add('dragging');
  });
  handle.addEventListener('pointermove', e => {
    if (drag?.id === e.pointerId && (drag.moved || e.clientX !== drag.x)) {
      drag.moved = true;
      resize(drag.width + drag.x - e.clientX);
    }
  });
  handle.addEventListener('lostpointercapture', e => {
    if (drag?.id !== e.pointerId) return;
    handle.classList.remove('dragging');
    if (drag.moved) localStorage.setItem(key, String(width()));
    drag = null;
  });
  handle.addEventListener('dblclick', reset);
  handle.addEventListener('keydown', e => {
    if (e.key === 'Enter') reset();
    else if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
      localStorage.setItem(key, String(resize(width() + (e.key === 'ArrowLeft' ? 16 : -16))));
    } else return;
    e.preventDefault();
  });
}

function setupSidebarResizer() {
  const saved = Number(localStorage.getItem(SIDEBAR_WIDTH_KEY));
  applySidebarWidth(saved || SIDEBAR_WIDTH_DEFAULT);
  const handle = document.getElementById('sidebarResizer');
  const sidebar = document.getElementById('sidebar');
  const shell = document.getElementById('appShell');
  if (!handle || !sidebar) return;
  const persist = w => localStorage.setItem(SIDEBAR_WIDTH_KEY, String(w));

  handle.addEventListener('pointerdown', e => {
    if (e.button !== 0) return;
    e.preventDefault();
    const left = sidebar.getBoundingClientRect().left;
    handle.setPointerCapture?.(e.pointerId);
    shell.classList.add('is-resizing');
    const onMove = ev => applySidebarWidth(ev.clientX - left);
    const onEnd = ev => {
      handle.removeEventListener('pointermove', onMove);
      handle.removeEventListener('pointerup', onEnd);
      handle.removeEventListener('pointercancel', onEnd);
      shell.classList.remove('is-resizing');
      persist(applySidebarWidth(ev.clientX - left));
      if (state.doc) renderFlowDiagram();
    };
    handle.addEventListener('pointermove', onMove);
    handle.addEventListener('pointerup', onEnd);
    handle.addEventListener('pointercancel', onEnd);
  });

  handle.addEventListener('keydown', e => {
    const current = sidebar.getBoundingClientRect().width;
    let next = null;
    if (e.key === 'ArrowLeft') next = current - 16;
    else if (e.key === 'ArrowRight') next = current + 16;
    else if (e.key === 'Home') next = 220;
    else if (e.key === 'End') next = 480;
    if (next === null) return;
    e.preventDefault();
    persist(applySidebarWidth(next));
  });

  handle.addEventListener('dblclick', () => persist(applySidebarWidth(SIDEBAR_WIDTH_DEFAULT)));
}

/* Modal accessibility: dialog roles, focus management, focus trap */
const modalOpeners = new Map();
let lastFocusOutsideModal = null;
const FOCUSABLE_SELECTOR = 'a[href], button:not([disabled]), input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

function isVisibleEl(el) {
  return !!(el.offsetWidth || el.offsetHeight || el.getClientRects().length);
}

function getModalFocusables(backdrop) {
  return Array.from(backdrop.querySelectorAll(FOCUSABLE_SELECTOR)).filter(isVisibleEl);
}

function getTopOpenModal() {
  const open = Array.from(document.querySelectorAll('.modal-backdrop:not(.hidden)'));
  // Confirmations can precede their opener in the DOM.
  return open.sort((a, b) => (Number(getComputedStyle(a).zIndex) || 0) - (Number(getComputedStyle(b).zIndex) || 0)).at(-1) || null;
}

function onModalOpened(backdrop) {
  if (backdrop.hasAttribute('data-chat-modal')) {
    backdrop.querySelector('.modal-dialog').setAttribute('aria-modal', String(!document.documentElement.classList.contains('chat-open')));
  }
  const active = document.activeElement;
  const opener = active && active !== document.body && !backdrop.contains(active) ? active : lastFocusOutsideModal;
  modalOpeners.set(backdrop.id, opener);
  requestAnimationFrame(() => {
    if (backdrop.classList.contains('hidden') || backdrop.contains(document.activeElement)) return;
    const focusables = getModalFocusables(backdrop);
    const field = focusables.find(el => el.matches('.modal-body input, .modal-body select, .modal-body textarea'))
      || focusables.find(el => !el.closest('.modal-head'))
      || focusables[0]
      || backdrop.querySelector('.modal-dialog');
    field?.focus();
  });
}

function onModalClosed(backdrop) {
  const opener = modalOpeners.get(backdrop.id);
  modalOpeners.delete(backdrop.id);
  const nextTop = getTopOpenModal();
  if (nextTop) {
    if (opener && nextTop.contains(opener) && isVisibleEl(opener)) {
      opener.focus();
    } else if (!nextTop.contains(document.activeElement)) {
      const focusables = getModalFocusables(nextTop);
      (focusables[0] || nextTop.querySelector('.modal-dialog'))?.focus();
    }
    return;
  }
  if (backdrop.contains(document.activeElement) || document.activeElement === document.body) {
    if (opener && document.contains(opener) && isVisibleEl(opener)) opener.focus();
  }
}

function setupModalChat(backdrop) {
  const button = document.querySelector('.app-shell [data-chat-toggle]').cloneNode(true);
  button.dataset.i18nTitle = 'pipe.modalChat';
  button.title = t('pipe.modalChat');
  button.setAttribute('aria-controls', 'chatDrawer');
  backdrop.querySelector('.modal-head .icon-btn, .modal-head .pipe-help-btn').before(button);
}

function setupTreeKeyboardNav() {
  const getVisibleItems = tree =>
    Array.from(tree.querySelectorAll('[role="treeitem"]')).filter(el => el.offsetWidth || el.offsetHeight || el.getClientRects().length);

  const restoreFocus = (tree, kind, path) => {
    if (!path) return;
    requestAnimationFrame(() => {
      const target = Array.from(tree.querySelectorAll('[role="treeitem"]')).find(
        el => el.dataset.treePath === path && (!kind || el.dataset.treeKind === kind)
      );
      target?.focus();
    });
  };

  ['folderTree', 'pipelineTree'].forEach(id => {
    const tree = document.getElementById(id);
    if (!tree) return;
    tree.addEventListener('keydown', e => {
      if (window.isImeComposing?.(e)) return;
      const item = e.target.closest?.('[role="treeitem"]');
      if (!item || !tree.contains(item)) return;
      if (e.target !== item && e.target.closest?.('button, a, input, select, textarea, .tree-row-actions')) return;

      const items = getVisibleItems(tree);
      const idx = items.indexOf(item);
      if (idx < 0) return;
      const expanded = item.getAttribute('aria-expanded');
      const caretBtn = item.querySelector('.tree-caret-btn');
      const caretExpanded = caretBtn?.getAttribute('aria-expanded');
      const path = item.dataset.treePath;
      const kind = item.dataset.treeKind;

      if (e.key === 'ArrowDown') {
        e.preventDefault();
        items[Math.min(items.length - 1, idx + 1)]?.focus();
      } else if (e.key === 'ArrowUp') {
        e.preventDefault();
        items[Math.max(0, idx - 1)]?.focus();
      } else if (e.key === 'Home') {
        e.preventDefault();
        items[0]?.focus();
      } else if (e.key === 'End') {
        e.preventDefault();
        items[items.length - 1]?.focus();
      } else if (e.key === 'ArrowRight') {
        e.preventDefault();
        if (expanded === 'false') {
          item.click();
          restoreFocus(tree, kind, path);
        } else if (caretBtn && caretExpanded === 'false') {
          caretBtn.click();
          restoreFocus(tree, kind, path);
        } else if (expanded === 'true' || caretExpanded === 'true') {
          items[idx + 1]?.focus();
        }
      } else if (e.key === 'ArrowLeft') {
        e.preventDefault();
        if (expanded === 'true') {
          item.click();
          restoreFocus(tree, kind, path);
        } else if (caretBtn && caretExpanded === 'true') {
          caretBtn.click();
          restoreFocus(tree, kind, path);
        }
      } else if (e.key === 'Enter' || e.key === ' ') {
        if (item.getAttribute('aria-disabled') === 'true') return;
        e.preventDefault();
        item.click();
        if (item.classList.contains('tree-folder')) restoreFocus(tree, kind, path);
      }
    });
  });

  document.addEventListener('keydown', e => {
    if (window.isImeComposing?.(e)) return;
    if (e.key !== 'Enter' && e.key !== ' ') return;
    const row = e.target.closest?.('tr.batch-row-clickable, tr.history-row, .pipe-branch-item');
    if (!row) return;
    if (e.target !== row && e.target.closest?.('button, a, input, select, textarea, [contenteditable]')) return;
    e.preventDefault();
    row.click();
  });
}

function setupModalA11y() {
  document.addEventListener('focusin', e => {
    if (e.target instanceof Element && !e.target.closest('.modal-backdrop')) lastFocusOutsideModal = e.target;
  });
  document.querySelectorAll('.modal-backdrop').forEach(backdrop => {
    if (backdrop.hasAttribute('data-chat-modal')) setupModalChat(backdrop);
    const dialog = backdrop.querySelector('.modal-dialog');
    if (dialog) {
      dialog.setAttribute('role', 'dialog');
      dialog.setAttribute('aria-modal', 'true');
      dialog.setAttribute('tabindex', '-1');
      const heading = dialog.querySelector('.modal-head h3');
      if (heading) {
        if (!heading.id) heading.id = `${backdrop.id}Title`;
        dialog.setAttribute('aria-labelledby', heading.id);
      }
    }
    backdrop.querySelectorAll('.modal-head .icon-btn').forEach(b => {
      if (!b.hasAttribute('aria-label')) {
        b.dataset.i18nAriaLabel = 'modal.close';
        b.setAttribute('aria-label', t('modal.close'));
      }
      if (!b.title) {
        b.dataset.i18nTitle = 'modal.closeTitle';
        b.title = t('modal.closeTitle');
      }
    });
    let wasHidden = backdrop.classList.contains('hidden');
    new MutationObserver(() => {
      const hidden = backdrop.classList.contains('hidden');
      if (hidden === wasHidden) return;
      wasHidden = hidden;
      if (hidden) onModalClosed(backdrop);
      else onModalOpened(backdrop);
    }).observe(backdrop, { attributes: true, attributeFilter: ['class'] });
  });
  document.addEventListener('keydown', e => {
    if (e.key !== 'Tab' || e.defaultPrevented || window.isImeComposing?.(e)) return;
    const modal = getTopOpenModal();
    if (!modal) return;
    const focusables = getModalFocusables(modal);
    const drawer = modal.hasAttribute('data-chat-modal') && document.querySelector('#chatDrawer:not(.hidden)');
    if (drawer) {
      // The drawer is a sibling. Cross both boundaries explicitly.
      const items = getModalFocusables(drawer);
      const active = document.activeElement;
      if (items.length && focusables.length) {
        const from = drawer.contains(active) ? items : focusables;
        const to = from === items ? focusables : items;
        if (active === from.at(e.shiftKey ? 0 : -1)) {
          e.preventDefault();
          to.at(e.shiftKey ? -1 : 0).focus();
        }
        if (from === items || e.defaultPrevented) return;
      }
    }
    if (!focusables.length) {
      e.preventDefault();
      return;
    }
    const first = focusables[0];
    const last = focusables[focusables.length - 1];
    const inside = modal.contains(document.activeElement);
    if (e.shiftKey && (!inside || document.activeElement === first)) {
      e.preventDefault();
      last.focus();
    } else if (!e.shiftKey && (!inside || document.activeElement === last)) {
      e.preventDefault();
      first.focus();
    }
  });
}

/* Tabs: arrow-key navigation */

function setupTabsA11y() {
  const tablist = document.querySelector('.mode-tabs[role="tablist"]');
  if (!tablist) return;
  tablist.addEventListener('keydown', e => {
    const tabs = Array.from(tablist.querySelectorAll('.nav-tab'));
    const idx = tabs.indexOf(document.activeElement);
    if (idx < 0) return;
    let next = null;
    if (e.key === 'ArrowRight') next = (idx + 1) % tabs.length;
    else if (e.key === 'ArrowLeft') next = (idx - 1 + tabs.length) % tabs.length;
    else if (e.key === 'Home') next = 0;
    else if (e.key === 'End') next = tabs.length - 1;
    if (next === null) return;
    e.preventDefault();
    tabs[next].focus();
    tabs[next].click();
  });
}

/* Batch filter summary chips */
function renderBatchFilterChips() {
  const el = document.getElementById('batchFilterChips');
  if (!el) return;
  const val = id => (document.getElementById(id)?.value || '').trim();
  const short = (s, n = 18) => (s.length > n ? `${s.slice(0, n)}…` : s);
  const chips = [];
  const exclude = val('batchExclude');
  if (exclude) chips.push({ text: t('chip.exclude', { v: short(exclude) }), title: t('chip.excludeTitle', { v: exclude }) });
  const contains = val('batchContains');
  if (contains) chips.push({ text: t('chip.contains', { v: short(contains, 12) }), title: t('chip.containsTitle', { v: contains }) });
  const hoursSel = document.getElementById('batchModifiedHours');
  if (hoursSel?.value) chips.push({ text: hoursSel.selectedOptions[0]?.textContent || t('chip.hours', { n: hoursSel.value }), title: t('batch.modified') });
  const minKb = Number(val('batchMinSizeKb'));
  if (minKb > 0) chips.push({ text: `≥${minKb}KB`, title: t('chip.minSize') });
  const maxKb = Number(val('batchMaxSizeKb'));
  if (maxKb > 0) chips.push({ text: `≤${maxKb}KB`, title: t('chip.maxSize') });
  const maxChars = Number(val('batchMaxChars'));
  if (maxChars > 0) chips.push({ text: t('chip.maxChars', { n: maxChars.toLocaleString() }), title: t('batch.maxChars') });
  el.innerHTML = chips.length
    ? chips.map(c => `<span class="filter-chip" title="${esc(c.title)}">${esc(c.text)}</span>`).join('')
    : `<span class="filter-chip is-empty">${esc(t('chip.none'))}</span>`;
}

// A failed start must not leave the workspace blank.
window.addEventListener('DOMContentLoaded', () => init().finally(() => document.documentElement.classList.remove('is-booting')));
// Sticky page header height & scrolled state, plus pinned STEP headings underneath it.
window.addEventListener('DOMContentLoaded', () => {
  const ws = document.querySelector('.workspace');
  const pageHeads = document.querySelectorAll('.workspace > * > .page-head');
  const syncPageHead = () => {
    if (!ws) return;
    let h = 0;
    for (const head of pageHeads) {
      if (head.offsetHeight > 0) { h = Math.floor(head.getBoundingClientRect().height); break; }
    }
    ws.style.setProperty('--page-head-h', `${h}px`);
  };
  const syncScrollState = () => {
    if (ws) ws.classList.toggle('is-scrolled', ws.scrollTop > 4);
  };
  // Profile header only: compact after scrolling down past 40px, expand again near the top (hysteresis avoids flicker).
  const profileHead = document.querySelector('#profileWorkspace > .page-head');
  const syncProfileHeadCompact = () => {
    if (!ws || !profileHead) return;
    if (ws.scrollTop > 40) profileHead.classList.add('is-header-compact');
    else if (ws.scrollTop < 10) profileHead.classList.remove('is-header-compact');
  };
  syncPageHead();
  syncScrollState();
  syncProfileHeadCompact();
  ws?.addEventListener('scroll', syncScrollState, { passive: true });
  ws?.addEventListener('scroll', syncProfileHeadCompact, { passive: true });
  window.addEventListener('resize', syncPageHead);

  const heads = document.querySelectorAll('.editor-grid > .panel-card > .panel-head');
  if (window.ResizeObserver) {
    const headRo = new ResizeObserver(syncPageHead);
    pageHeads.forEach(h => headRo.observe(h));
    const stepRo = new ResizeObserver(entries => {
      for (const e of entries) e.target.parentElement?.style.setProperty('--step-head-h', `${Math.floor(e.target.getBoundingClientRect().height)}px`);
    });
    heads.forEach(h => stepRo.observe(h));
  }

});
window.addEventListener('DOMContentLoaded', () => {
  setupTheme();
  setupLanguageSwitch();
  updateFlowCollapseButton();
  setupSidebarResizer();
  setupTreeKeyboardNav();
  setupProfileFlowResize();
  setupTryInput();
  showProfileStep(1);
  document.querySelectorAll('.inspector-resizer').forEach(setupInspectorResizer);
  setupModalA11y();
  setupTabsA11y();
  renderBatchFilterChips();
});
window.addEventListener('DOMContentLoaded', () => {
  const host = document.querySelector('.flow-canvas-scroll');
  if (!host || !window.ResizeObserver) return;
  let lastWidth = 0;
  new ResizeObserver(entries => {
    const w = Math.round(entries[0].contentRect.width);
    if (w === lastWidth) return;
    lastWidth = w;
    if (state.doc) renderFlowDiagram();
  }).observe(host);
});

/* Execution History */
const HISTORY_SOURCE_LABEL_KEYS = {
  playground: 'source.playground',
  'file-batch': 'source.fileBatch',
  'folder-batch': 'source.folderBatch',
  pipeline: 'source.pipeline'
};

function historySourceLabel(source) {
  if (source === 'api') return 'API';
  const key = HISTORY_SOURCE_LABEL_KEYS[source];
  return key ? t(key) : source;
}
let historyReloadTimer = null;

function collectProfileKeys(nodes, out = []) {
  for (const n of nodes || []) {
    if (n.kind === 'profile') out.push(n.path);
    else collectProfileKeys(n.children, out);
  }
  return out;
}

function openHistoryModal() {
  openProfileHistory();
}

function openGlobalHistory() {
  if (state.view !== 'history') return navigateTo('history');
  mountHistory('global');
}

function openProfileHistory() {
  if (!state.doc) return openGlobalHistory();
  if (state.view !== 'profile') navigateTo('profile');
  switchMode('history');
}

/* One history panel, mounted either in the profile's History mode or in the full-width history view. */
function mountHistory(scope) {
  const panel = document.getElementById('historyPanel');
  const host = document.getElementById(scope === 'profile' ? 'historyHostProfile' : 'historyHostGlobal');
  if (!panel || !host) return;
  if (panel.parentElement !== host) host.appendChild(panel);
  const scopeChanged = state.historyScope !== scope;
  state.historyScope = scope;
  panel.classList.toggle('is-profile-scope', scope === 'profile');
  const sel = document.getElementById('historyProfileFilter');
  const current = sel.value;
  const keys = collectProfileKeys(state.tree).sort();
  sel.innerHTML = `<option value="" data-i18n="history.allProfiles">${esc(t('history.allProfiles'))}</option>` +
    keys.map(k => `<option value="${esc(k)}">${esc(k)}</option>`).join('');
  if (scope === 'profile') sel.value = state.selectedKey || '';
  else sel.value = scopeChanged ? '' : (keys.includes(current) ? current : '');
  loadHistory();
}

function isHistoryVisible() {
  return (state.view === 'history' && state.historyScope === 'global')
    || (state.view === 'profile' && state.profileMode === 'history' && state.historyScope === 'profile');
}

function scheduleHistoryReload() {
  clearTimeout(historyReloadTimer);
  historyReloadTimer = setTimeout(loadHistory, 250);
}

function formatHistoryTime(iso) {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return esc(iso);
  const pad = n => String(n).padStart(2, '0');
  return `${d.getFullYear()}/${pad(d.getMonth() + 1)}/${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
}

function summarizeAnswer(a) {
  if (a.kind === 'boolean') return `${a.name}: ${formatPercent(a.probability)}`;
  if (a.kind === 'choice') return `${a.name}: ${a.value ?? '-'}${a.confidence != null ? ` (${formatPercent(a.confidence)})` : ''}`;
  if (a.kind === 'score') return `${a.name}: ${a.level ?? '-'}${a.score != null ? ` (${Number(a.score).toFixed(2)})` : ''}`;
  return `${a.name}: ${a.kind}${a.reason ? ` - ${a.reason}` : ''}`;
}

async function loadHistory() {
  const seq = ++state.historySeq;
  const params = new URLSearchParams();
  const profile = document.getElementById('historyProfileFilter').value;
  const mode = document.getElementById('historyModeFilter').value;
  const source = document.getElementById('historySourceFilter').value;
  const q = document.getElementById('historyKeyword').value.trim();
  if (profile) params.set('profile', profile);
  if (mode) params.set('mode', mode);
  if (source) params.set('source', source);
  if (q) params.set('q', q);
  params.set('limit', '1000');

  const body = document.getElementById('historyBody');
  // The full-width history also lists pipeline runs: a pipeline whose branches skip AI leaves no decision rows at all.
  const withRuns = state.historyScope === 'global' && (!source || source === 'pipeline-run');
  try {
    const [res, runs] = await Promise.all([
      api(`/api/history?${params}`),
      withRuns ? api('/api/pipeline-runs?limit=100').catch(() => []) : Promise.resolve([])
    ]);
    if (seq !== state.historySeq) return;
    state.historyEntries = source === 'pipeline-run' ? [] : (res.entries || []);
    const allRuns = Array.isArray(runs) ? runs : [];
    state.historyRuns = filterHistoryRuns(allRuns, { profile, mode, q });
    state.historyMeta = { total: res.total + allRuns.length, filePath: res.filePath };
    renderHistoryMeta();
    renderHistoryTable();
  } catch (e) {
    if (seq !== state.historySeq) return;
    body.innerHTML = `<div class="muted small">${esc(t('history.loadFailed', { msg: e.message }))}</div>`;
  }
}

function filterHistoryRuns(runs, { profile, mode, q }) {
  const needle = (q || '').toLowerCase();
  return runs.filter(r => {
    if (mode && (r.mode || 'mock') !== mode) return false;
    if (profile && r.profileKey !== profile && !(r.branches || []).some(b => b.profileKey === profile)) return false;
    if (needle && ![r.pipelineName, r.pipelineKey, r.runId, ...(r.branches || []).map(b => b.label)]
      .some(v => String(v || '').toLowerCase().includes(needle))) return false;
    return true;
  });
}

/* Decision rows and pipeline-run rows, newest first.
   Per-record decisions made by a pipeline (source "pipeline") are nested under the run that produced them.
   History entries carry no run id, so a decision belongs to the latest run that started at or before it
   (within the run's duration plus a small margin) and that uses its profile. */
function historyRows() {
  const runs = (state.historyRuns || []).map(r => ({
    kind: 'run', ts: r.timestamp, r, children: [], start: new Date(r.timestamp).getTime(),
    keys: new Set([r.profileKey, ...(r.branches || []).map(b => b.profileKey)].filter(Boolean))
  }));
  const byStart = [...runs].sort((a, b) => b.start - a.start);
  const loose = [];
  (state.historyEntries || []).forEach((e, i) => {
    const t0 = new Date(e.timestamp).getTime();
    let run = null;
    if (e.source === 'pipeline') {
      const cands = byStart.filter(x => x.start - 2000 <= t0 && t0 <= x.start + (x.r.durationMs || 0) + 10000);
      // Prefer a run that declares this profile; chained profiles are not listed on the run, so fall back to any.
      run = cands.find(x => x.keys.has(e.profileKey)) || cands[0] || null;
    }
    if (run) run.children.push({ kind: 'decision', ts: e.timestamp, e, i });
    else loose.push({ kind: 'decision', ts: e.timestamp, e, i });
  });
  runs.forEach(x => x.children.sort((a, b) => new Date(a.ts) - new Date(b.ts)));
  return [...loose, ...runs].sort((a, b) => new Date(b.ts) - new Date(a.ts));
}

function toggleHistoryRunGroup(runId) {
  state.historyOpenRuns = state.historyOpenRuns || new Set();
  if (state.historyOpenRuns.has(runId)) state.historyOpenRuns.delete(runId);
  else state.historyOpenRuns.add(runId);
  renderHistoryTable();
}

function historyRunRouteBadges(r) {
  const parts = (r.branches || []).length
    ? r.branches.filter(b => b.recordCount).map(b => ({ label: b.label || b.branchId, color: b.color, n: b.recordCount }))
    : Object.entries(r.routeCounts || {}).map(([route, n]) => ({ label: route, color: 'info', n }));
  return parts.map(p => `<span class="badge badge-${esc(p.color || 'info')}">${esc(p.label)} ${p.n}</span>`).join(' ');
}

function historyRunDecidedCount(r) {
  return (r.branches || []).length
    ? r.branches.filter(b => !b.skippedAi).reduce((n, b) => n + (b.processedCount || 0), 0)
    : (r.processedCount || 0);
}

function renderHistoryRunRow(r, scoped, childCount = 0) {
  const summary = t('history.runSummary', { n: r.totalRecords, ai: historyRunDecidedCount(r), err: r.errorCount || 0 });
  const open = !!state.historyOpenRuns?.has(r.runId);
  const toggle = childCount
    ? `<button type="button" class="history-run-toggle ${open ? 'is-open' : ''}" aria-expanded="${open}" title="${esc(t(open ? 'history.collapseRun' : 'history.expandRun', { n: childCount }))}" data-run-id="${esc(r.runId)}" onclick="event.stopPropagation();toggleHistoryRunGroup(this.dataset.runId)"><span aria-hidden="true">▸</span> <span class="mono small">${childCount}</span></button>`
    : '<span class="history-run-toggle-spacer"></span>';
  return `
    <tr class="history-row history-run-row" tabindex="0" data-pipeline-key="${esc(r.pipelineKey)}" data-run-id="${esc(r.runId)}" onclick="openPipelineRunFromHistory(this.dataset.pipelineKey, this.dataset.runId)" title="${esc(t('history.openRun'))}">
      <td class="mono nowrap">${toggle}${formatHistoryTime(r.timestamp)}</td>
      ${scoped ? '' : `<td class="mono nowrap history-profile" title="${esc(r.pipelineKey)}">${esc(r.pipelineName || r.pipelineKey)}</td>`}
      <td class="nowrap"><span class="badge badge-purple">${esc(t('source.pipelineRun'))}</span></td>
      <td class="nowrap"><span class="badge history-mode ${r.mode === 'live' ? 'badge-danger is-live' : 'is-mock'}">${esc(r.mode || 'mock')}</span>${r.oneOff ? ` <span class="badge">${esc(t('history.oneOff'))}</span>` : ''}</td>
      <td class="history-run-routes">${historyRunRouteBadges(r) || '-'}</td>
      <td class="mono num">-</td>
      <td class="mono num nowrap">${formatHistoryDuration(r.durationMs)}</td>
      <td class="history-input">${esc(summary)} <span class="muted small">· ${esc(t('history.openRun'))}</span></td>
    </tr>`;
}

function formatHistoryDuration(ms) {
  const v = Number(ms) || 0;
  if (v < 1000) return `${v} ms`;
  const s = Math.round(v / 1000);
  return s < 60 ? `${s} s` : `${Math.floor(s / 60)}m ${String(s % 60).padStart(2, '0')}s`;
}

async function openPipelineRunFromHistory(pipelineKey, runId) {
  // The Use side shows only results the AI gave, so a Mock run opens on the Edit side.
  const mock = isOtherMode((state.historyRuns || []).find(r => r.runId === runId)?.mode, 'live');
  if ((await navigateTo('pipeline', pipelineKey, mock ? 'edit' : '')) === false) return;
  await window.loadSavedPipelineRun?.(runId);
  const sel = document.getElementById('pipelineRunHistorySelect');
  if (sel && [...sel.options].some(o => o.value === runId)) sel.value = runId;
}

function renderHistoryMeta() {
  const meta = state.historyMeta;
  if (!meta) return;
  document.getElementById('historyCount').textContent =
    t('history.count', { n: (state.historyEntries || []).length + (state.historyRuns || []).length, total: meta.total });
  document.getElementById('historyFootnote').textContent =
    t('history.footnote', { path: meta.filePath });
}

/* "No history at all" and "nothing matches the filters" are different situations: say which one it is. */
function renderHistoryEmpty() {
  const total = state.historyMeta?.total ?? 0;
  const wrap = (text, action = '') =>
    `<div class="history-empty muted small"><p>${esc(text)}</p>${action}</div>`;
  if (!total) return wrap(t('history.empty'));
  const extraFilters = ['historyModeFilter', 'historySourceFilter', 'historyKeyword']
    .some(id => document.getElementById(id)?.value?.trim());
  const profileScoped = state.historyScope === 'profile';
  if (profileScoped && !extraFilters) {
    return wrap(t('history.emptyProfile', { total }),
      `<button class="btn btn-default btn-sm" type="button" onclick="openGlobalHistory()">${esc(t('history.openGlobal'))}</button>`);
  }
  return wrap(t('history.emptyFiltered', { total }),
    `<button class="btn btn-default btn-sm" type="button" onclick="clearHistoryFilters()">${esc(t('history.clearFilters'))}</button>`);
}

function clearHistoryFilters() {
  ['historyModeFilter', 'historySourceFilter', 'historyKeyword'].forEach(id => {
    const el = document.getElementById(id);
    if (el) el.value = '';
  });
  // In the profile tab the profile filter is the scope itself, so it stays.
  if (state.historyScope !== 'profile') document.getElementById('historyProfileFilter').value = '';
  loadHistory();
}

function renderHistoryDecisionRow(e, i, scoped, colCount, child) {
  return `
            <tr class="history-row${child ? ' history-child-row' : ''}" tabindex="0" onclick="toggleHistoryDetail(${i})">
              <td class="mono nowrap">${formatHistoryTime(e.timestamp)}</td>
              ${scoped ? '' : `<td class="mono nowrap history-profile" title="${esc(e.profileName || e.profileKey)}">${esc(e.profileKey)}</td>`}
              <td class="nowrap">${esc(historySourceLabel(e.source))}</td>
              <td class="nowrap"><span class="badge history-mode ${e.mode === 'live' ? 'badge-danger is-live' : 'is-mock'}">${esc(e.mode)}</span></td>
              <td class="nowrap">${e.errorKind
                ? `<span class="badge badge-danger">ERROR (${esc(e.errorKind)})</span>`
                : `<span class="badge badge-${esc(e.routeColor || 'info')}">${esc(e.routeLabel || e.route)}</span>`}</td>
              <td class="mono num">${formatPercent(e.primaryProbability)}</td>
              <td class="mono num nowrap">${e.latencyMs} ms</td>
              <td class="history-input" title="${esc((e.contextText || '').slice(0, 500))}">${e.sourceName ? `<span class="mono muted">${esc(e.sourceName)}</span> ` : ''}${esc((e.contextText || '').replace(/\s+/g, ' ').slice(0, 120))}</td>
            </tr>
            <tr id="historyDetail-${i}" class="history-detail hidden"><td colspan="${colCount}"></td></tr>`;
}

function renderHistoryTable() {
  const body = document.getElementById('historyBody');
  const rows = historyRows();
  if (!rows.length) {
    body.innerHTML = renderHistoryEmpty();
    return;
  }
  // プロファイルで絞り込んでいるときはプロファイル列を省き、入力列に幅を回す
  const scoped = !!document.getElementById('historyProfileFilter')?.value;
  const colCount = scoped ? 7 : 8;

  body.innerHTML = `
    <div class="table-wrap">
      <table class="gh-table history-table">
        <thead>
          <tr>
            <th>${esc(t('history.colTime'))}</th>
            ${scoped ? '' : `<th>${esc(t('history.colProfile'))}</th>`}
            <th>${esc(t('history.colSource'))}</th>
            <th>mode</th>
            <th>${esc(t('history.colRoute'))}</th>
            <th class="num">${esc(t('tile.primary'))}</th>
            <th class="num">${esc(t('tile.latency'))}</th>
            <th>${esc(t('history.colInput'))}</th>
          </tr>
        </thead>
        <tbody>
          ${rows.map(row => row.kind === 'run'
            ? renderHistoryRunRow(row.r, scoped, row.children.length)
              + (state.historyOpenRuns?.has(row.r.runId) ? row.children.map(c => renderHistoryDecisionRow(c.e, c.i, scoped, colCount, true)).join('') : '')
            : renderHistoryDecisionRow(row.e, row.i, scoped, colCount, false)).join('')}
        </tbody>
      </table>
    </div>`;
}

function toggleHistoryDetail(index) {
  const row = document.getElementById(`historyDetail-${index}`);
  if (!row) return;
  if (!row.classList.contains('hidden')) {
    row.classList.add('hidden');
    return;
  }
  const e = state.historyEntries[index];
  row.firstElementChild.innerHTML = `
    <div class="history-detail-grid">
      <div>
        <div class="muted small">${esc(t('history.inputLabel', { kind: e.contextKind }))}${e.contextTruncated ? esc(t('history.truncated')) : ''}</div>
        <pre class="code-pre history-context">${esc(e.contextText)}</pre>
      </div>
      <div>
        <div class="muted small">${esc(t('history.answers'))}</div>
        <ul class="history-answers mono">
          ${(e.answers || []).map(a => `<li>${esc(summarizeAnswer(a))}</li>`).join('')}
        </ul>
        <div class="muted small mono">model=${esc(e.model || 'default')} · threshold=${Number(e.threshold ?? 0).toFixed(2)}${e.primaryQuestion ? ` · primary=${esc(e.primaryQuestion)}` : ''}</div>
        ${e.errorMessage ? `<div class="small" style="color:var(--danger-fg);margin-top:6px;">${esc(e.errorMessage)}</div>` : ''}
        <div style="margin-top:10px;">
          <button class="btn btn-default btn-sm" type="button" onclick="event.stopPropagation(); openHistoryInPlayground(${index})">${esc(t('history.openInPlayground'))}</button>
        </div>
      </div>
    </div>`;
  row.classList.remove('hidden');
}

async function openHistoryInPlayground(index) {
  const e = state.historyEntries?.[index];
  if (!e) return;
  if (state.selectedKey !== e.profileKey) {
    if (!(await selectProfile(e.profileKey))) return;
  }
  document.getElementById('playContextKind').value = e.contextKind || 'text';
  document.getElementById('playContextText').value = e.contextText || '';
  playInputChanged();
  focusPlayground();
  showToast(t('toast.historyLoaded', { key: e.profileKey }));
}

function exportHistoryCsv() {
  const entries = state.historyEntries || [];
  const runs = state.historyRuns || [];
  if (!entries.length && !runs.length) {
    showToast(t('toast.noHistory'), true);
    return;
  }
  // "=HYPERLINK(...)" etc. would run as a formula in Excel: prefix ' (plain numbers like -5 stay as they are).
  const csvEsc = v => { let s = String(v ?? ''); if (/^[=+\-@\t\r]/.test(s) && !/^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$/.test(s)) s = "'" + s; return `"${s.replace(/"/g, '""')}"`; };
  const rows = [['timestamp', 'profileKey', 'source', 'sourceName', 'mode', 'model', 'route', 'routeLabel', 'primaryProbability', 'latencyMs', 'errorKind', 'answers', 'contextText'].join(',')];
  for (const e of entries) {
    rows.push([
      csvEsc(e.timestamp),
      csvEsc(e.profileKey),
      csvEsc(e.source),
      csvEsc(e.sourceName),
      csvEsc(e.mode),
      csvEsc(e.model),
      csvEsc(e.route),
      csvEsc(e.routeLabel),
      e.primaryProbability != null ? Number(e.primaryProbability).toFixed(4) : '',
      e.latencyMs ?? '',
      csvEsc(e.errorKind),
      csvEsc((e.answers || []).map(summarizeAnswer).join(' / ')),
      csvEsc(e.contextText)
    ].join(','));
  }
  for (const r of runs) {
    const counts = (r.branches || []).length
      ? r.branches.map(b => `${b.label || b.branchId}: ${b.recordCount}`).join(' / ')
      : Object.entries(r.routeCounts || {}).map(([k, n]) => `${k}: ${n}`).join(' / ');
    rows.push([
      csvEsc(r.timestamp), csvEsc(r.pipelineKey), csvEsc('pipeline-run'), csvEsc(r.runId), csvEsc(r.mode), '',
      '', csvEsc(counts), '', r.durationMs ?? '', '', '',
      csvEsc(t('history.runSummary', { n: r.totalRecords, ai: historyRunDecidedCount(r), err: r.errorCount || 0 }))
    ].join(','));
  }
  const blob = new Blob(['\uFEFF' + rows.join('\r\n')], { type: 'text/csv;charset=utf-8;' });
  downloadBlob(blob, 'decision-history.csv');
}

function confirmClearHistory() {
  openConfirmModal(t('history.clearTitle'), t('history.clearMessage'), async () => {
    await api('/api/history', { method: 'DELETE' });
    showToast(t('toast.historyCleared'));
    if (isHistoryVisible()) await loadHistory();
  }, { okLabel: t('history.clear'), destructive: true });
}

/* Remote Desktop calm mode: the desktop host sets html.remote-session itself; this lets a browser (or a session the host
   could not detect) opt in with ?remote=1 (remembered) or ?remote=0 (forget), or localStorage ds.remoteMode = '1'. */
(function applyRemoteModeOverride() {
  try {
    const q = new URLSearchParams(location.search).get('remote');
    if (q === '1') localStorage.setItem('ds.remoteMode', '1');
    else if (q === '0') localStorage.removeItem('ds.remoteMode');
    if (localStorage.getItem('ds.remoteMode') === '1') document.documentElement.classList.add('remote-session');
  } catch { /* storage unavailable */ }
  // The desktop host sets this flag before the page exists (<html> is not there yet), so the class is applied here.
  if (window.__decisionRemoteSession) document.documentElement.classList.add('remote-session');
})();
