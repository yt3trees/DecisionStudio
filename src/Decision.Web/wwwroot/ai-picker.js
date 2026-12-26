/* Decision Studio — which AI writes for you (questions, criteria, whole flows): the chat's own choice, shown on Home, Ask in bulk and
   From past decisions. The chat's fields hold the values; this only shows and changes them. The AI that judges is another setting. */
(() => {
  const $ = id => document.getElementById(id);
  const VIEWS = ['home', 'ask', 'learn'];
  const drawn = {};

  function activeJudgeName() {
    const judge = state.providerSettings, judgeModel = providerDefaultModel(judge);
    return `${PROVIDER_NAMES[judge?.provider] || PROVIDER_NAMES.copilot}${judgeModel ? ` ${judgeModel}` : ''}`;
  }
  window.activeJudgeName = activeJudgeName;

  function draw(view) {
    const b = currentBackend(), box = $(view + 'Ai'), menu = $(view + 'AiMenu');
    const judgeBtn = $(view + 'JudgeBtn'), judgeLabel = $(view + 'JudgeLabel');
    const judgeText = activeJudgeName();
    if (judgeBtn && judgeLabel) {
      judgeBtn.classList.remove('hidden');
      if (judgeLabel.textContent !== judgeText) judgeLabel.textContent = judgeText;
    }
    box.classList.toggle('hidden', !b);
    if (!b) return;
    const home = view === 'home'; // Only the chat takes an effort; the other screens send the AI and the model.
    const models = chat.models[b.id] || [], now = selectedModel(), effort = chatEl('chatEffort');
    const name = id => id === '' ? t('chat.modelDefault') : id === 'auto' ? t('chat.modelAuto') : models.find(m => m.id === id)?.name || id;
    const ids = [...chatEl('chatModel').options].map(o => o.value).filter(v => v !== '__custom__');
    const custom = chatEl('chatModel').value === '__custom__';
    const label = !home && !b.available ? `<b class="ai-none">${esc(t('ai.none'))}</b>`
      : `${esc(b.name)}<b>${esc(now === 'auto' || (!home && now === '') ? t('home.aiAuto') : name(now))}</b>${home && effort.value ? `<span>${esc(effort.value)}</span>` : ''}`;
    const html = `${home ? '' : `<p>${esc(t('ai.hint.' + view))}</p>`}
      <div class="mode-switch" role="group" aria-label="${esc(t('chat.backend'))}">${chat.backends.map(x => `<button type="button" class="mode-btn${x === b ? ' active' : ''}" data-ai="${esc(x.id)}" aria-pressed="${x === b}" ${x.available ? '' : `disabled title="${esc(x.detail || '')}"`}>${esc(x.name)}</button>`).join('')}</div>
      <div class="home-ai-models" role="group" aria-label="${esc(t('chat.model'))}">${ids.map((id, i) => `<button type="button" class="split-item" data-model="${esc(id)}" aria-pressed="${!custom && id === now}"><span>${esc(name(id))}</span>${!custom && id === now ? '<i aria-hidden="true">✓</i>' : i < 9 ? `<kbd aria-hidden="true">${i + 1}</kbd>` : ''}</button>`).join('')}</div>
      ${home && effort.options.length > 1 ? `<label class="home-ai-row"><span>${esc(t('chat.effort'))}</span><select id="homeEffort">${effort.innerHTML}</select></label>` : ''}
      ${b.allowCustomModel ? `<label class="home-ai-row"><span>${esc(t('home.aiOther'))}</span><input id="${view}Model" class="input input-sm" spellcheck="false" placeholder="${esc(t('chat.modelCustomPlaceholder'))}" value="${custom ? esc(now) : ''}"></label>` : ''}
      ${home ? `<p>${esc(t('home.aiHint'))}</p>` : `<div class="home-ai-row ai-judge"><span>${esc(t('ai.judge'))}<b>${esc(judgeText)}</b></span><button type="button" class="btn btn-default btn-sm" data-judge>${esc(t('ai.judgeChange'))}</button></div>`}`;
    // Only what changed: a label redrawn under the pointer would count as a click outside and close the menu.
    if (label !== drawn[view]?.label) $(view + 'AiLabel').innerHTML = label;
    if (html !== drawn[view]?.html) menu.innerHTML = html;
    drawn[view] = { label, html };
    if (home && $('homeEffort')) $('homeEffort').value = effort.value;
  }

  let timer = 0;
  // Later, not now: a menu redrawn during its own click counts as a click outside and closes.
  window.syncAiPickers = () => { clearTimeout(timer); timer = setTimeout(() => {
    for (const view of VIEWS) {
      const menu = $(view + 'AiMenu'), had = menu.contains(document.activeElement) ? document.activeElement : null;
      const back = had?.dataset.ai ? `[data-ai="${CSS.escape(had.dataset.ai)}"]` : had?.id ? '#' + had.id : '';
      draw(view);
      if (back) menu.querySelector(back)?.focus();
    }
    window.dispatchEvent(new Event('ds:ai-changed'));
  }, 0); };

  function pickModel(id, own = false) {
    if (own) chatEl('chatModelCustom').value = id;
    chatEl('chatModel').value = own ? '__custom__' : id;
    onChatModelChange();
  }

  for (const view of VIEWS) {
    const box = $(view + 'Ai'), menu = $(view + 'AiMenu');
    box.addEventListener('toggle', () => { if (box.open) menu.querySelector('.split-item[aria-pressed="true"]')?.focus(); });
    menu.addEventListener('click', e => {
      const b = e.target.closest('button');
      if (!b) return;
      if (b.dataset.ai) { chatEl('chatBackend').value = b.dataset.ai; onChatBackendChange(); return; }
      box.querySelector('summary').focus();
      if ('judge' in b.dataset) { box.open = false; openProviderModal(); }
      else pickModel(b.dataset.model);
    });
    menu.addEventListener('change', e => {
      if (e.target.id === 'homeEffort') { chatEl('chatEffort').value = e.target.value; onChatEffortChange(); }
      if (e.target.id === view + 'Model') { const v = e.target.value.trim(); pickModel(v || chatEl('chatModel').options[0].value, !!v); }
    });
    menu.addEventListener('keydown', e => {
      if (e.target.matches('input, select') || e.ctrlKey || e.metaKey || e.altKey) return;
      const items = [...menu.querySelectorAll('.split-item')], at = items.indexOf(document.activeElement);
      if (/^[1-9]$/.test(e.key)) items[e.key - 1]?.click();
      else if (e.key === 'ArrowDown') items[Math.min(at + 1, items.length - 1)]?.focus();
      else if (e.key === 'ArrowUp') items[Math.max(at - 1, 0)]?.focus();
      else return;
      e.preventDefault();
    });
  }

  new MutationObserver(() => window.syncAiPickers()).observe(document.documentElement, { attributes: true, attributeFilter: ['lang'] });

  /** Called when Ask in bulk or From past decisions opens. */
  window.showAiPicker = async () => {
    if (!state.providerSettings) await loadProviderSettings();
    if (!chat.backends.length) await loadChatBackends();
    window.syncAiPickers();
  };
})();
