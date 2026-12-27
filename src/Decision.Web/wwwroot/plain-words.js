/* Decision Studio — says in plain words why a record got its result, from the descriptions the profile already has.
   Shared by the Use side (use.js), Reviews (reviews.js) and the record detail of the editor (pipeline.js). */
window.plainWords = (() => {
  const same = (a, b) => String(a ?? '').toLowerCase() === String(b ?? '').toLowerCase();

  function compare(actual, operator, target) {
    if (actual == null || Number.isNaN(actual)) return false;
    switch ((operator || 'gte').toLowerCase()) {
      case 'gt': return actual > target;
      case 'lte': return actual <= target;
      case 'lt': return actual < target;
      case 'eq': return Math.abs(actual - target) < 1e-9;
      case 'neq': return Math.abs(actual - target) >= 1e-9;
      default: return actual >= target;
    }
  }

  function leafMatches(c, ex) {
    if (c.input) {
      const v = ex.inputValues?.[c.input];
      if (v == null) return false;
      if (c.stringValue != null) {
        const text = typeof v === 'object' ? JSON.stringify(v) : String(v), op = String(c.operator || 'eq').toLowerCase();
        if (op === 'contains' || op === 'not_contains') return !!c.stringValue && text.toLowerCase().includes(c.stringValue.toLowerCase()) === (op === 'contains');
        return same(text, c.stringValue) !== (op === 'neq');
      }
      return compare(Array.isArray(v) ? v.length : Number(v), c.operator, c.value ?? 0);
    }
    const a = ex.answers?.find(x => same(x.name, c.question));
    if (!a || a.kind === 'refused') return false;
    if (c.stringValue && !conditionMetric(c)) return same(a.value ?? a.level, c.stringValue) !== same(c.operator, 'neq');
    return compare(answerMetric(a, conditionMetric(c)), c.operator, conditionTarget(c, ex.threshold, ex.warnThreshold));
  }

  /** The single conditions that made this condition true, or null when it is not true. */
  function matched(c, ex, depth = 0) {
    if (!c || c.isDefault || depth > 16) return null;
    const out = [];
    if (c.question || c.input) {
      if (!leafMatches(c, ex)) return null;
      out.push(c);
    }
    for (const child of c.all || []) {
      const m = matched(child, ex, depth + 1);
      if (!m) return null;
      out.push(...m);
    }
    if (c.any?.length) {
      const hits = c.any.map(child => matched(child, ex, depth + 1)).filter(Boolean);
      if (!hits.length) return null;
      hits.forEach(m => out.push(...m));
    }
    return out;
  }

  function schemaAt(schema, path) {
    return String(path).split('.').reduce((s, k) => s?.properties?.[k], schema);
  }

  const plainValue = v => v === true || v === 'true' ? t('use.yes') : v === false || v === 'false' ? t('use.no')
    : Array.isArray(v) ? v.map(x => typeof x === 'object' ? JSON.stringify(x) : x).join(', ')
    : typeof v === 'number' ? v.toLocaleString() : v && typeof v === 'object' ? JSON.stringify(v) : String(v ?? '');

  /** One calculated value as a sentence. "Over the limit" says it already; only a name that asks, or any other value, needs the value. */
  const asks = name => /(か|有無|可否|要否|フラグ|[?？])$|^(whether|is|has|does)\b|\bflag$/i.test(name);
  const fact = (name, v) => (v === true || v === 'true') && !asks(name) ? name : `${name}: ${plainValue(v)}`;

  /** An answer or a calculated yes / no, as a tag: it must not look like the text it answers. Without a color for good or bad, which only the profile knows. */
  const resultTag = (text, yes) => `<span class="result-tag${yes ? ' is-yes' : ''}">${esc(text)}</span>`;
  const yesNoTag = v => resultTag(t(v ? 'use.yes' : 'use.no'), v);

  /** One reason, with the value of a "no" as a tag behind the name. */
  const reasonText = x => x.answer == null ? esc(x.text) : `${esc(x.name)} ${yesNoTag(x.answer)}`;
  const calculated = (name, v) => {
    const text = fact(name, v), yes = v === true || v === 'true';
    return text !== name && (yes || v === false || v === 'false') ? { text, name, answer: yes } : { text };
  };

  /** "Over the limit: accounting reviews" -> when a route applies, and what to do next. `when` is empty for a description that is not written in two parts. */
  function routeParts(description) {
    const text = String(description || '').trim(), m = /^([^:：]{4,}?)(?:：|:\s)\s*(\S[^]{2,})$/.exec(text);
    return m ? { when: m[1], todo: m[2] } : { when: '', todo: text };
  }

  /** The answer that says what the "yes" of a question is about, when the profile names one and it says something. */
  function explaining(q, ex, profile) {
    const by = q?.explainedBy && profile.questions.find(x => same(x.name, q.explainedBy));
    const a = by && ex.answers.find(x => same(x.name, by.name));
    return a && ['choice', 'score'].includes(a.kind) && !/^(none|other|unknown|n\/a|なし|該当なし|不明|その他)$/i.test(a.value ?? a.level ?? '') ? { q: by, a } : null;
  }

  /** How sure the answer is: the probability its list of choices shows. The confidence of an API can be another number (runs saved earlier have it). */
  const certainty = a => a.probabilities?.[a.value ?? a.level] ?? answerMetric(a, 'confidence');

  /** A condition on how sure the AI was that asks for doubt. "At least 80% sure" is the opposite. */
  const asksDoubt = (c, a) => conditionMetric(c) === 'tied' ? answerMetric(a, 'tied') === 1 : ['lt', 'lte'].includes(String(c.operator).toLowerCase());

  function answerText(q, a) {
    if (a.kind === 'boolean') return (a.probability >= 0.5 ? q?.whenTrue : q?.whenFalse) || `${q?.instructions || a.name}: ${t(a.probability >= 0.5 ? 'use.yes' : 'use.no')}`;
    if (a.kind === 'choice') return lead(q?.options?.find(o => o.value === a.value)?.description) || a.value || '-';
    if (a.kind === 'score') {
      const level = q?.levels?.find(l => l.label === a.level);
      return level?.description ? `${a.level}: ${lead(level.description)}` : a.level || '-';
    }
    return refusedText(a) || a.reason || a.kind;
  }

  /** Why a long record has no answer to a question, or empty for any other reason. */
  const refusedText = a => ['partsDisagree', 'partNotAnswered', 'notReadToTheEnd'].includes(a.reason) ? t('use.long.' + a.reason) : '';

  /** That a record was judged in parts, or that its end was not judged at all. */
  const longNote = r => !r.execution || r.execution.errorKind ? '' : r.truncated ? t(r.splitAt ? 'use.long.cut' : 'use.long.cutOff')
    : r.execution.partCount ? t('use.long.parts', { n: r.execution.partCount }) : '';

  /** What made the route of a judgement match: [{ by: 'calc' | 'ai', text, input | question, sure }], the most telling one first. Empty for a default route. */
  function routeReasons(ex, profile) {
    const route = profile?.routes?.find(x => x.id === ex.route);
    const out = (matched(route?.condition, ex) || []).map(c => {
      if (c.input) {
        return { rank: 0, by: 'calc', input: c.input, ...calculated(lead(schemaAt(profile.inputSchema, c.input)?.description) || c.input, ex.inputValues?.[c.input]) };
      }
      const q = profile.questions?.find(x => same(x.name, c.question));
      const a = ex.answers.find(x => same(x.name, c.question));
      if (conditionMetric(c) && asksDoubt(c, a)) return { rank: 3, by: 'ai', question: c.question, unsure: true, text: t('use.unsure') };
      const why = { by: 'ai', question: c.question, sure: certainty(a) };
      if (conditionMetric(c)) return { ...why, rank: 2, text: answerText(q, a) };
      if (a.kind !== 'boolean') return { ...why, rank: 1, text: answerText(q, a) };
      if (['lt', 'lte'].includes(String(c.operator).toLowerCase())) return { ...why, rank: 2, text: q?.whenFalse || answerText(q, a) };
      const told = explaining(q, ex, profile);
      if (told) Object.assign(why, { question: told.q.name, sure: certainty(told.a) });
      const text = told ? answerText(told.q, told.a) : q?.whenTrue || answerText(q, a);
      return { ...why, rank: 2, text: a.probability < (ex.threshold ?? 0.5) ? t('use.maybe', { text }) : text };
    }).sort((a, b) => a.rank - b.rank);
    // No condition matched because the parts of a long record left a question open: say which one.
    if (!out.length) {
      for (const a of ex.answers || []) {
        if (refusedText(a)) out.push({ by: 'ai', question: a.name, text: `${lead(profile?.questions?.find(x => same(x.name, a.name))?.instructions) || a.name}: ${refusedText(a)}` });
      }
    }
    return out.filter((x, i) => out.findIndex(y => y.text === x.text) === i);
  }

  /** Why a judgement took its route. When no condition says it, what the route says about itself. */
  function whyRoute(ex, profile) {
    const why = routeReasons(ex, profile);
    if (why.length) return why;
    const about = ex.routeDescription || profile?.routes?.find(x => x.id === ex.route)?.description;
    return [{ by: '', text: routeParts(about).when || about || t('use.otherwise') }];
  }

  const byTag = x => x.by ? `<span class="use-by">${esc(t(x.by === 'calc' ? 'use.byCalc' : 'use.byAi'))}</span>` : '';
  const sureText = p => p == null ? '' : `<small>${esc(t('use.sure', { p: Math.round(p * 100) + '%' }))}</small>`;

  /** Reasons as a list: whether it was calculated or judged, the sentence, and how sure the AI was. */
  const reasonsHtml = list => `<ul class="use-reasons">${list.map(x => `<li>${byTag(x)}<span>${reasonText(x)}${sureText(x.sure)}</span></li>`).join('')}</ul>`;

  /** Every answer as a sentence, below the question it answers. */
  const answersHtml = (answers, profile) => `<ul class="use-reasons">${answers.map(a => {
    const q = profile?.questions?.find(x => same(x.name, a.name));
    return `<li><span>${q?.instructions ? `<small>${esc(q.instructions)}</small>` : ''}${esc(answerText(q, a))}${sureText(certainty(a))}</span></li>`;
  }).join('')}</ul>`;

  /** What the profiles of a pipeline call a field of its records. Nothing when they do not agree. */
  function told(profiles, path) {
    const all = [...new Set(profiles.map(p => schemaAt(p?.inputSchema, path)?.description).filter(Boolean))];
    return all.length === 1 ? all[0] : '';
  }

  /** The name a description gives: its first sentence. The rest is for the AI that judges, and for the tooltip. */
  const lead = text => String(text || '').split(/。|\n|\.\s+(?=[A-Z])/)[0].trim();

  /** The first words of a description when they are short enough for a column heading. */
  function shortTold(text) {
    const head = String(text || '').split(/[。．:：;(（]|\. /)[0].trim();
    return head.length <= (/[^\x00-\x7f]/.test(head) ? 16 : 28) ? head : '';
  }

  const fieldAt = (fields, path) => String(path).split('.').reduce((o, k) => o && typeof o === 'object' ? o[Object.keys(o).find(x => same(x, k))] : undefined, fields);

  /** Why a record went to a branch that uses no AI: what was found, or what the branch says about itself when a field has no description. */
  function branchReasons(branch, fields, profiles) {
    if (!branch) return [];
    const inputValues = {};
    forEachLeafCondition(branch.condition, c => { if (c.input) inputValues[c.input] = fieldAt(fields, c.input); });
    const out = (matched(branch.condition, { inputValues }) || []).map(c => ({ by: 'calc', input: c.input, name: lead(told(profiles, c.input)), text: '' }));
    if (out.length && out.every(x => x.name)) return out.map(x => ({ ...x, ...calculated(x.name, inputValues[x.input]) }));
    return branch.description ? [{ by: 'calc', text: branch.description }] : [];
  }

  return { same, matched, schemaAt, plainValue, answerText, certainty, fact, resultTag, yesNoTag, reasonText, refusedText, longNote, routeParts, routeReasons, whyRoute, branchReasons, byTag, reasonsHtml, answersHtml, told, lead, shortTold };
})();
