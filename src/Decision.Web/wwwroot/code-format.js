/* PowerShell code formatter.
 *
 * Aims at the output of the common formatters (VS Code PowerShell extension /
 * PSScriptAnalyzer Invoke-Formatter, OTBS-like defaults):
 *   - 4-space indentation driven by (), @(), $(), {}, @{}, [] and pipeline /
 *     backtick continuation lines; several openers on one line indent once
 *   - open brace on the same line ("if ($x)\n{" -> "if ($x) {")
 *   - spaces: "if(" -> "if (", "){" -> ") {", "}else" -> "} else",
 *     "{$_}" -> "{ $_ }", "a|b" -> "a | b", "a,b" -> "a, b", "a;b" -> "a; b",
 *     "$x=1" -> "$x = 1" (assignments and hashtable entries only)
 *   - trailing whitespace removed, runs of blank lines collapsed to one
 * Strings, here-strings and comments are kept verbatim, and no rule changes how
 * PowerShell parses the script: spaces are only added where the parser ignores
 * them, never removed between tokens.
 */
(function (root) {
  'use strict';

  const INDENT = '    ';
  const PAREN_KEYWORDS = new Set(['if', 'elseif', 'foreach', 'for', 'while', 'switch', 'until']);
  const BRANCH_KEYWORDS = new Set(['else', 'elseif', 'catch', 'finally', 'until', 'while']);
  const BLOCK_HEAD_RE = /^(if|elseif|else|foreach|for|while|switch|until|do|try|catch|finally|function|filter|workflow|begin|process|end|dynamicparam|clean|class|enum|trap)$/i;
  const PIPE_OPS = new Set(['|', '||', '&&']);
  const ASSIGN_RE = /^(?:\?\?=|\+=|-=|\*=|\/=|%=|=)/;
  const WORD_STOP_RE = /[\s{}()[\],;|'"`$=]/;

  function scanSingle(src, i) {
    let j = i + 1;
    while (j < src.length) {
      if (src[j] === "'") {
        if (src[j + 1] === "'") { j += 2; continue; }
        return j + 1;
      }
      j++;
    }
    return src.length;
  }

  function scanParens(src, i) {
    let depth = 0;
    let j = i;
    while (j < src.length) {
      const c = src[j];
      if (c === '(') depth++;
      else if (c === ')') { depth--; if (depth === 0) return j + 1; }
      else if (c === '@' && isHereStart(src, j)) { j = scanHere(src, j); continue; }
      else if (c === "'") { j = scanSingle(src, j); continue; }
      else if (c === '"') { j = scanDouble(src, j); continue; }
      else if (c === '`') { j += 2; continue; }
      j++;
    }
    return src.length;
  }

  // @" / @' followed only by whitespace up to the end of the line.
  function isHereStart(src, i) {
    const q = src[i + 1];
    if (src[i] !== '@' || (q !== '"' && q !== "'")) return false;
    const lineEnd = src.indexOf('\n', i + 2);
    return lineEnd >= 0 && /^[ \t]*$/.test(src.slice(i + 2, lineEnd));
  }

  // Index just past the closing "@ / '@ (at the start of a line). Expandable
  // here-strings may hold $( ... ) subexpressions, which may hold here-strings.
  function scanHere(src, i) {
    const q = src[i + 1];
    let j = src.indexOf('\n', i + 2) + 1;
    while (j < src.length) {
      if ((j === 0 || src[j - 1] === '\n') && src[j] === q && src[j + 1] === '@') return j + 2;
      if (q === '"') {
        if (src[j] === '`') { j += 2; continue; }
        if (src[j] === '$' && src[j + 1] === '(') { j = scanParens(src, j + 1); continue; }
      }
      j++;
    }
    return src.length;
  }

  function scanDouble(src, i) {
    let j = i + 1;
    while (j < src.length) {
      const c = src[j];
      if (c === '`') { j += 2; continue; }
      if (c === '"') {
        if (src[j + 1] === '"') { j += 2; continue; }
        return j + 1;
      }
      if (c === '$' && src[j + 1] === '(') { j = scanParens(src, j + 1); continue; }
      j++;
    }
    return src.length;
  }

  // Splits the script into tokens: nl, ws, comment, string, var, word, open,
  // close, pipe (| || &&), sep (, ;), assign (= += ...), cont (line-ending backtick).
  function tokenize(src) {
    const toks = [];
    const n = src.length;
    let i = 0;
    const push = (type, start, end) => { toks.push({ type, text: src.slice(start, end) }); i = end; };
    while (i < n) {
      const ch = src[i];
      const next = src[i + 1];
      if (ch === '\n') { push('nl', i, i + 1); continue; }
      if (ch === ' ' || ch === '\t' || ch === '\f' || ch === '\u00a0') {
        let j = i;
        while (j < n && /[ \t\f\u00a0]/.test(src[j])) j++;
        push('ws', i, j);
        continue;
      }
      if (ch === '`' && next === '\n') { push('cont', i, i + 1); continue; }
      if (ch === '<' && next === '#') {
        const end = src.indexOf('#>', i + 2);
        push('comment', i, end < 0 ? n : end + 2);
        continue;
      }
      if (ch === '#') {
        const end = src.indexOf('\n', i);
        push('comment', i, end < 0 ? n : end);
        continue;
      }
      if (isHereStart(src, i)) { push('string', i, scanHere(src, i)); continue; }
      if ((ch === '@' || ch === '$') && (next === '(' || (ch === '@' && next === '{'))) {
        push('open', i, i + 2);
        continue;
      }
      if (ch === '$' && next === '{') {
        const end = src.indexOf('}', i + 2);
        push('var', i, end < 0 ? n : end + 1);
        continue;
      }
      if (ch === '$' || ch === '@') {
        let j = i + 1;
        if (ch === '$' && (next === '$' || next === '?' || next === '^')) j = i + 2;
        else while (j < n && /[\p{L}\p{N}_:]/u.test(src[j])) j++;
        push(j > i + 1 ? 'var' : 'word', i, j);
        continue;
      }
      if (ch === "'") { push('string', i, scanSingle(src, i)); continue; }
      if (ch === '"') { push('string', i, scanDouble(src, i)); continue; }
      if (ch === '(' || ch === '{' || ch === '[') { push('open', i, i + 1); continue; }
      if (ch === ')' || ch === '}' || ch === ']') { push('close', i, i + 1); continue; }
      if (ch === '|') { push('pipe', i, next === '|' ? i + 2 : i + 1); continue; }
      if (ch === '&' && next === '&') { push('pipe', i, i + 2); continue; }
      if (ch === ',' || ch === ';') { push('sep', i, i + 1); continue; }
      const assign = ASSIGN_RE.exec(src.slice(i, i + 3));
      if (assign) { push('assign', i, i + assign[0].length); continue; }
      let j = i;
      while (j < n) {
        const c = src[j];
        if (c === '`') {
          if (src[j + 1] === '\n' || j + 1 >= n) break;
          j += 2;
          continue;
        }
        if (WORD_STOP_RE.test(c)) break;
        if (j > i && ASSIGN_RE.test(src.slice(j, j + 3)) && c !== '=') {
          // "a+=b": stop before the compound assignment
          if (/^[+\-*/%?]/.test(c) && /=/.test(src.slice(j + 1, j + 3))) break;
        }
        j++;
      }
      push('word', i, Math.max(j, i + 1));
    }
    return toks;
  }

  // Groups tokens into physical lines (multi-line strings and comments stay
  // inside the line they start on). Each line keeps only significant tokens,
  // each with the whitespace that preceded it on that line.
  function splitLines(toks) {
    const lines = [];
    let cur = [];
    let ws = '';
    for (const t of toks) {
      if (t.type === 'nl') { lines.push(cur); cur = []; ws = ''; continue; }
      if (t.type === 'ws') { ws += t.text; continue; }
      cur.push({ type: t.type, text: t.text, ws: cur.length ? ws : '' });
      ws = '';
    }
    lines.push(cur);
    return lines;
  }

  // "if ($x)" / "{" on the next line -> "if ($x) {"
  function joinOpenBraces(lines) {
    const out = [];
    for (const line of lines) {
      const prev = out[out.length - 1];
      const isLoneBrace = line.length > 0 && line[0].text === '{' && line[0].type === 'open'
        && (line.length === 1 || (line.length === 2 && line[1].type === 'comment'));
      if (isLoneBrace && prev && prev.length > 0) {
        const last = prev[prev.length - 1];
        const head = prev[0].type === 'close' && prev[1] ? prev[1] : prev[0];
        if (head.type === 'word' && BLOCK_HEAD_RE.test(head.text)
          && last.type !== 'comment' && last.type !== 'cont' && last.type !== 'open'
          && last.type !== 'sep' && last.type !== 'pipe') {
          prev.push({ ...line[0], ws: ' ' });
          if (line[1]) prev.push(line[1]);
          continue;
        }
      }
      out.push(line);
    }
    return out;
  }

  function spaceBefore(prev, cur, ctx) {
    const ws = cur.ws;
    const has = ws.length > 0;
    const keep = has ? ws : '';
    if (cur.type === 'comment') return has ? ws : ' ';
    if (cur.type === 'cont') return keep;
    if (prev.type === 'pipe' || cur.type === 'pipe') return ' ';
    if (prev.text === ';') return ' ';
    if (prev.text === ',') return !prev.ws && cur.type !== 'close' ? (has ? ws : ' ') : keep;
    if ((cur.type === 'assign' && ctx.assign) || (prev.type === 'assign' && prev.isAssign)) return has ? ws : ' ';
    if (cur.type === 'open' && cur.text === '(' && prev.type === 'word' && PAREN_KEYWORDS.has(prev.text.toLowerCase())) return ' ';
    if (cur.type === 'open' && cur.text === '{') {
      if (prev.type === 'close' && prev.text === ')') return ' ';
      if (prev.type === 'word' && !/[:.]$/.test(prev.text)) return ' ';
    }
    if (prev.type === 'close' && prev.text === '}' && cur.type === 'word' && BRANCH_KEYWORDS.has(cur.text.toLowerCase())) return ' ';
    if (prev.type === 'open' && (prev.text === '{' || prev.text === '@{') && !(cur.type === 'close' && cur.text === '}')) return has ? ws : ' ';
    if (cur.type === 'close' && cur.text === '}' && !(prev.type === 'open' && (prev.text === '{' || prev.text === '@{'))) return has ? ws : ' ';
    return keep;
  }

  function formatPowerShell(src) {
    const text = String(src || '').replace(/\r\n/g, '\n').replace(/\r/g, '\n');
    const lines = joinOpenBraces(splitLines(tokenize(text)));
    const stack = [];        // { text, base }: open groups and the indent of the line that opened them
    const contBase = [];     // contBase[depth]: indent of the statement still continuing at that depth
    const out = [];
    let blankRun = 0;

    for (const line of lines) {
      if (line.length === 0) {
        blankRun++;
        if (blankRun <= 1 && out.length > 0) out.push('');
        continue;
      }
      blankRun = 0;

      let k = 0;
      let poppedBase = null;
      while (k < line.length && line[k].type === 'close') {
        const e = stack.pop();
        if (e) poppedBase = e.base;
        k++;
      }
      contBase.length = Math.min(contBase.length, stack.length + 1);
      const depth = stack.length;
      let indent;
      if (poppedBase !== null) indent = poppedBase;
      else if (contBase[depth] !== undefined) indent = contBase[depth] + 1;
      else indent = depth ? stack[depth - 1].base + 1 : 0;
      if (poppedBase === null && contBase[depth] === undefined && line[0].type === 'pipe') indent++;

      // Render with spacing rules; track opener/closer changes as we go.
      let rendered = '';
      let stmtFirst = null;
      let assignSeen = false;   // only the first = of a statement is an assignment (git --abbrev=0 stays)
      for (let idx = 0; idx < line.length; idx++) {
        const tok = line[idx];
        if (idx >= k) {
          if (stmtFirst === null && tok.type !== 'comment') stmtFirst = tok;
        }
        if (idx === 0) {
          rendered = tok.text;
        } else {
          const top = stack[stack.length - 1];
          const ctx = {
            assign: !assignSeen && ((top && top.text === '@{') || (stmtFirst !== null && (stmtFirst.type === 'var' || stmtFirst.text === '[')))
          };
          if (tok.type === 'assign') tok.isAssign = ctx.assign;
          rendered += spaceBefore(line[idx - 1], tok, ctx) + tok.text;
        }
        if (idx < k) continue;
        if (tok.type === 'open') {
          stack.push({ text: tok.text, base: indent, outer: { stmtFirst, assignSeen } });
          stmtFirst = null;
          assignSeen = false;
        } else if (tok.type === 'close') {
          const e = stack.pop();
          if (e && e.outer) ({ stmtFirst, assignSeen } = e.outer);
          contBase.length = Math.min(contBase.length, stack.length + 1);
        } else if (tok.text === ';') {
          stmtFirst = null;
          assignSeen = false;
        } else if (tok.type === 'assign' || tok.type === 'pipe') {
          assignSeen = true;
        }
      }

      out.push(INDENT.repeat(indent) + rendered.replace(/[ \t]+$/, ''));

      let lastIdx = line.length - 1;
      while (lastIdx >= 0 && line[lastIdx].type === 'comment') lastIdx--;
      const last = line[lastIdx];
      const endDepth = stack.length;
      if (last && (last.type === 'pipe' || last.type === 'cont')) {
        if (contBase[endDepth] === undefined) contBase[endDepth] = indent;
      } else {
        contBase.length = Math.min(contBase.length, endDepth);
      }
    }

    while (out.length > 0 && out[out.length - 1] === '') out.pop();
    return keepFinalNewline(text, out.join('\n'));
  }

  // Like the usual formatters, a script that ended with a newline keeps exactly one.
  function keepFinalNewline(original, formatted) {
    return formatted && /\n\s*$/.test(original) ? `${formatted}\n` : formatted;
  }

  /* ---------- Python ----------
   * Indentation is syntax in Python, so lines are never re-indented (only
   * leading tabs become 4 spaces). Within lines, PEP 8 / black-like spacing:
   * "a,b" -> "a, b", "( a )" -> "(a)", "a==b" -> "a == b", "x=1" -> "x = 1"
   * (statement-level assignments only, keyword arguments are left alone),
   * "x+=1" -> "x += 1", "x = 1 #c" -> "x = 1  # c". Blank lines: two around
   * top-level def / class, one before a nested def / class, at most two in a
   * row at the top level and one inside blocks. Strings (including multi-line
   * ones) are kept verbatim.
   */

  const PY_AUG_RE = /^(?:\/\/=|\*\*=|>>=|<<=|[+\-*/%&|^@]=)/;
  const PY_CMP_RE = /^(?:==|!=|<=|>=)/;

  function pyTrimEnd(s, keepIndent) {
    const trimmed = s.replace(/[ \t]+$/, '');
    return keepIndent && trimmed === '' ? s : trimmed;
  }

  // Formats one physical line. state: { depth, str: null | { quote } } carried
  // between lines (open brackets and triple-quoted strings).
  function formatPythonLine(line, state) {
    let out = '';
    let i = 0;
    const n = line.length;
    const hasCode = () => /\S/.test(out);

    if (state.str) {
      const close = findPyStringEnd(line, 0, state.str.quote);
      if (close < 0) return { text: line };
      out = line.slice(0, close);
      i = close;
      state.str = null;
    } else {
      const lead = /^[ \t]*/.exec(line)[0];
      out = state.depth > 0 || state.cont ? lead : lead.replace(/\t/g, '    ');
      i = lead.length;
    }
    state.cont = false;

    while (i < n) {
      const ch = line[i];
      const rest = line.slice(i);

      // strings (a prefix such as f / rb was already copied as part of a word)
      if (ch === '"' || ch === "'") {
        const quote = line.startsWith(ch.repeat(3), i) ? ch.repeat(3) : ch;
        const close = findPyStringEnd(line, i + quote.length, quote);
        if (close < 0) {
          out += line.slice(i);
          // triple quotes, or a one-quote string continued with a trailing backslash
          if (quote.length === 3 || line.endsWith('\\')) state.str = { quote };
          return { text: out };
        }
        out += line.slice(i, close);
        i = close;
        continue;
      }
      if (ch === '#') {
        let comment = line.slice(i).replace(/[ \t]+$/, '');
        if (/^#[^\s#!:]/.test(comment) && !(state.lineNo === 0 && comment.startsWith('#!'))) comment = `# ${comment.slice(1)}`;
        if (hasCode()) out = `${pyTrimEnd(out)}  ${comment}`;
        else out += comment;
        return { text: out };
      }
      if (ch === '\\' && i === n - 1) {
        state.cont = true;
        out += ch;
        i++;
        continue;
      }
      if (ch === '(' || ch === '[' || ch === '{') {
        state.depth++;
        out += ch;
        i++;
        while (i < n && (line[i] === ' ' || line[i] === '\t') && line[i + 1] !== '#' && i + 1 < n) i++;
        continue;
      }
      if (ch === ')' || ch === ']' || ch === '}') {
        state.depth = Math.max(0, state.depth - 1);
        out = pyTrimEnd(out, true);
        out += ch;
        i++;
        continue;
      }
      if (ch === ',') {
        out = pyTrimEnd(out, true) + ',';
        i++;
        while (i < n && (line[i] === ' ' || line[i] === '\t')) i++;
        if (i < n && !/[)\]}]/.test(line[i])) out += ' ';
        continue;
      }
      if (ch === ':' && line[i + 1] !== '=' && state.depth === 0) {
        // "if x :" -> "if x:"
        out = pyTrimEnd(out, true) + ':';
        i++;
        continue;
      }
      const prevCh = out[out.length - 1] || '';
      const opChars = '=!<>:+-*/%&|^@~';
      const aug = state.depth === 0 && !opChars.includes(prevCh) ? PY_AUG_RE.exec(rest) : null;
      const cmp = !aug && !opChars.includes(prevCh) ? PY_CMP_RE.exec(rest) : null;
      const isAssign = !aug && !cmp && ch === '=' && state.depth === 0 && !opChars.includes(prevCh)
        && line[i + 1] !== '=' && !/\blambda\b/.test(out) && hasCode();
      const op = aug ? aug[0] : cmp ? cmp[0] : isAssign ? '=' : null;
      if (op && !(aug && line[i + op.length] === '=')) {
        out = `${pyTrimEnd(out)} ${op}`;
        i += op.length;
        while (i < n && (line[i] === ' ' || line[i] === '\t')) i++;
        if (i < n) out += ' ';
        continue;
      }
      out += ch;
      i++;
    }
    return { text: out.replace(/[ \t]+$/, '') };
  }

  // Index just past the closing quote, or -1 if the string runs past this line.
  function findPyStringEnd(line, from, quote) {
    let j = from;
    while (j < line.length) {
      if (line[j] === '\\') { j += 2; continue; }
      if (line.startsWith(quote, j)) return j + quote.length;
      j++;
    }
    return -1;
  }

  function formatPython(src) {
    const source = String(src || '').replace(/\r\n/g, '\n').replace(/\r/g, '\n');
    const lines = source.split('\n');
    const state = { depth: 0, str: null, cont: false, lineNo: 0 };
    const items = [];   // { text, blank, logical, indent, head, comment }
    for (let idx = 0; idx < lines.length; idx++) {
      state.lineNo = idx;
      const raw = lines[idx];
      const inString = !!state.str;
      const continuation = inString || state.depth > 0 || state.cont;
      if (!inString && !raw.trim()) {
        if (continuation) items.push({ text: '', logical: false });
        else items.push({ blank: true });
        continue;
      }
      const res = formatPythonLine(raw, state);
      const text = res.text;
      const item = { text, logical: !continuation };
      if (item.logical) {
        const body = text.trimStart();
        item.indent = text.length - body.length;
        item.comment = body.startsWith('#');
        item.head = /^(?:@|(?:async\s+)?def\b|class\b)/.test(body);
        item.decorator = body.startsWith('@');
      }
      items.push(item);
    }

    // Blank-line pass.
    const out = [];
    let pendingBlank = 0;
    let lastLogical = null;       // last non-comment logical line
    let topBlockIsDef = false;    // the current top-level statement opened a def / class
    const flush = (want, min) => {
      // Move col-0/same-indent comment lines that sit directly above (no blank in between) with the head.
      let attached = [];
      if (pendingBlank === 0) {
        while (out.length && out[out.length - 1].comment && out[out.length - 1].indent === want.indent) {
          attached.unshift(out.pop());
        }
      }
      let blanks = pendingBlank;
      if (attached.length) {
        while (out.length && out[out.length - 1].blank) { out.pop(); blanks++; }
      }
      const limit = want.indent === 0 ? 2 : 1;
      const count = out.length === 0 ? 0 : Math.max(min, Math.min(blanks, limit));
      for (let b = 0; b < count; b++) out.push({ blank: true });
      out.push(...attached);
    };

    for (const it of items) {
      if (it.blank) { pendingBlank++; continue; }
      if (!it.logical) {
        for (let b = 0; b < pendingBlank; b++) out.push({ blank: true });
        pendingBlank = 0;
        out.push(it);
        continue;
      }
      let min = 0;
      if (!it.comment) {
        const prev = lastLogical;
        if (it.indent === 0) {
          const endsTopDef = prev && prev.indent > 0 && topBlockIsDef;
          if ((it.head && !(prev && prev.decorator && prev.indent === 0)) || endsTopDef) min = 2;
        } else if (it.head && prev && !prev.decorator && prev.indent >= it.indent && !/:\s*(#.*)?$/.test(prev.text)) {
          min = 1;
        }
        if (prev === null) min = 0;
        flush(it, min);
        pendingBlank = 0;
        out.push(it);
        lastLogical = it;
        if (it.indent === 0) topBlockIsDef = it.head || (topBlockIsDef && it.decorator);
      } else {
        const limit = it.indent === 0 ? 2 : 1;
        const count = out.length === 0 ? 0 : Math.min(pendingBlank, limit);
        for (let b = 0; b < count; b++) out.push({ blank: true });
        pendingBlank = 0;
        out.push(it);
      }
    }

    const text = out.map((it) => (it.blank ? '' : it.text));
    while (text.length && text[text.length - 1] === '') text.pop();
    while (text.length && text[0] === '') text.shift();
    return keepFinalNewline(source, text.join('\n'));
  }

  const api = { formatPowerShell, formatPython };
  root.DsCodeFormat = api;
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
})(typeof window !== 'undefined' ? window : globalThis);
