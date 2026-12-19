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

  function formatPowerShellLines(src) {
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

  /* ---------- PowerShell: canonical layout ----------
   * Like Prettier / black, the script is re-laid out from its structure, so the
   * result does not depend on where the user broke lines:
   *   - line breaks that only continue a statement (after | , = or an opening
   *     bracket, before a closing one, "}\nelse", "if ($x)\n{", backticks) are
   *     dropped, ";" between statements becomes a new line
   *   - what fits in PRINT_WIDTH goes on one line; otherwise the last block,
   *     hashtable or bracket of the statement is expanded, then the pipeline is
   *     broken after each |, then command parameters go on backtick lines
   *   - bodies of if / foreach / function / try ... are always multi-line;
   *     a hashtable or script block argument stays inline when it fits
   * Line breaks that end a statement are never removed, so statements are never
   * joined. Trailing pipes keep the result valid for Windows PowerShell 5.1.
   * The printer is a small Wadler / Prettier-style document printer.
   */

  const PRINT_WIDTH = 120;
  const MODE_BREAK = 1;
  const MODE_FLAT = 2;
  const BLOCK_KEYWORDS = new Set(['if', 'elseif', 'else', 'foreach', 'for', 'while', 'switch', 'until', 'do', 'try',
    'catch', 'finally', 'function', 'filter', 'workflow', 'begin', 'process', 'end', 'dynamicparam', 'clean',
    'class', 'enum', 'trap']);
  const PS_OPERATOR_RE = /^-(?:[ci]?(?:eq|ne|gt|ge|lt|le|like|notlike|match|notmatch|contains|notcontains|in|notin|replace|split|join)|is|isnot|as|and|or|xor|not|band|bor|bxor|bnot|shl|shr|f)$/i;
  const CLOSE_FOR = { '{': '}', '@{': '}', '(': ')', '$(': ')', '@(': ')', '[': ']' };

  // ---- document builders
  const concat = (parts) => ({ type: 'concat', parts });
  const LINE = { type: 'line' };
  const SOFTLINE = { type: 'line', soft: true };
  const BREAK_PARENT = { type: 'breakParent' };
  const HARDLINE = concat([{ type: 'line', hard: true }, BREAK_PARENT]);
  const indentDoc = (contents) => ({ type: 'indent', contents });
  const group = (contents, shouldBreak = false) => ({ type: 'group', contents, break: shouldBreak });
  const conditionalGroup = (states) => ({ type: 'group', contents: states[0], expandedStates: states, break: false });
  const ifBreak = (breakContents, flatContents) => ({ type: 'ifBreak', breakContents, flatContents });
  const lineSuffix = (contents) => ({ type: 'lineSuffix', contents });

  // Display width: East Asian wide characters take two columns.
  function strWidth(s) {
    let w = 0;
    for (const ch of s) {
      const c = ch.codePointAt(0);
      w += (c >= 0x1100 && (c <= 0x115f || (c >= 0x2e80 && c <= 0xa4cf) || (c >= 0xac00 && c <= 0xd7a3)
        || (c >= 0xf900 && c <= 0xfaff) || (c >= 0xfe30 && c <= 0xfe4f) || (c >= 0xff00 && c <= 0xff60)
        || (c >= 0xffe0 && c <= 0xffe6) || c >= 0x1f300)) ? 2 : 1;
    }
    return w;
  }

  // A group that contains a hard line break must break; so must its parents
  // (conditional groups choose among their states instead).
  function propagateBreaks(doc) {
    const visited = new Set();
    const groups = [];   // { g, hard }: hard = a forced break was seen inside
    const markParent = () => {
      const p = groups[groups.length - 1];
      if (!p) return;
      p.hard = true;
      if (!p.g.expandedStates) p.g.break = true;
    };
    const visit = (d) => {
      if (!d || typeof d === 'string') return;
      switch (d.type) {
        case 'concat': d.parts.forEach(visit); break;
        case 'indent': case 'lineSuffix': visit(d.contents); break;
        case 'ifBreak': visit(d.breakContents); visit(d.flatContents); break;
        case 'breakParent': markParent(); break;
        case 'group':
          if (!visited.has(d)) {
            visited.add(d);
            const entry = { g: d, hard: false };
            groups.push(entry);
            if (d.expandedStates) {
              // A conditional group breaks its parent only when even its first
              // (flattest) state has a forced break.
              visit(d.expandedStates[0]);
              d.hardInside = entry.hard;
              d.expandedStates.slice(1).forEach(visit);
            } else {
              visit(d.contents);
            }
            groups.pop();
          }
          if (d.break || d.hardInside) markParent();
          break;
        default: break;
      }
    };
    visit(doc);
  }

  // Does the content fit in `width` columns up to the next line break?
  function fits(next, rest, width) {
    let restIdx = rest.length;
    const cmds = [next];
    while (width >= 0) {
      if (cmds.length === 0) {
        if (restIdx === 0) return true;
        cmds.push(rest[--restIdx]);
        continue;
      }
      const { mode, doc } = cmds.pop();
      if (typeof doc === 'string') {
        const nl = doc.indexOf('\n');
        if (nl >= 0) return width - strWidth(doc.slice(0, nl)) >= 0;
        width -= strWidth(doc);
        continue;
      }
      switch (doc.type) {
        case 'concat': for (let i = doc.parts.length - 1; i >= 0; i--) cmds.push({ mode, doc: doc.parts[i] }); break;
        case 'indent': cmds.push({ mode, doc: doc.contents }); break;
        case 'group': {
          const m = doc.break ? MODE_BREAK : mode;
          const contents = doc.expandedStates && m === MODE_BREAK ? doc.expandedStates[doc.expandedStates.length - 1] : doc.contents;
          cmds.push({ mode: m, doc: contents });
          break;
        }
        case 'ifBreak': cmds.push({ mode, doc: mode === MODE_BREAK ? doc.breakContents : doc.flatContents }); break;
        case 'line':
          if (mode === MODE_BREAK || doc.hard) return true;
          if (!doc.soft) width--;
          break;
        default: break;
      }
    }
    return false;
  }

  function printDoc(doc, width) {
    propagateBreaks(doc);
    const out = [];
    let pos = 0;
    let suffixes = [];
    const cmds = [{ ind: '', mode: MODE_BREAK, doc }];
    const trimEnd = () => {
      while (out.length) {
        const last = out[out.length - 1];
        const trimmed = last.replace(/[ \t]+$/, '');
        if (trimmed === last) break;
        if (trimmed) { out[out.length - 1] = trimmed; break; }
        out.pop();
      }
    };
    while (cmds.length || suffixes.length) {
      if (!cmds.length) {
        for (let i = suffixes.length - 1; i >= 0; i--) cmds.push(suffixes[i]);
        suffixes = [];
        continue;
      }
      const { ind, mode, doc: d } = cmds.pop();
      if (typeof d === 'string') {
        out.push(d);
        const nl = d.lastIndexOf('\n');
        pos = nl >= 0 ? strWidth(d.slice(nl + 1)) : pos + strWidth(d);
        continue;
      }
      switch (d.type) {
        case 'concat': for (let i = d.parts.length - 1; i >= 0; i--) cmds.push({ ind, mode, doc: d.parts[i] }); break;
        case 'indent': cmds.push({ ind: ind + INDENT, mode, doc: d.contents }); break;
        case 'group': {
          if (mode === MODE_FLAT) {
            const contents = d.break && d.expandedStates ? d.expandedStates[d.expandedStates.length - 1] : d.contents;
            cmds.push({ ind, mode: d.break ? MODE_BREAK : MODE_FLAT, doc: contents });
            break;
          }
          const flat = { ind, mode: MODE_FLAT, doc: d.contents };
          // A conditional group whose first state must break anyway (a multi-line
          // block inside) goes straight to the expanded states.
          if (!d.break && !d.hardInside && fits(flat, cmds, width - pos)) { cmds.push(flat); break; }
          if (!d.expandedStates) { cmds.push({ ind, mode: MODE_BREAK, doc: d.contents }); break; }
          const states = d.expandedStates;
          let chosen = { ind, mode: MODE_BREAK, doc: states[states.length - 1] };
          if (!d.break) {
            for (let i = 1; i < states.length - 1; i++) {
              const cmd = { ind, mode: MODE_FLAT, doc: states[i] };
              if (fits(cmd, cmds, width - pos)) { chosen = cmd; break; }
            }
          }
          cmds.push(chosen);
          break;
        }
        case 'ifBreak': cmds.push({ ind, mode, doc: mode === MODE_BREAK ? d.breakContents : d.flatContents }); break;
        case 'lineSuffix': suffixes.push({ ind, mode, doc: d.contents }); break;
        case 'line':
          if (mode === MODE_FLAT && !d.hard) {
            if (!d.soft) { out.push(' '); pos++; }
            break;
          }
          if (suffixes.length) {
            cmds.push({ ind, mode, doc: d });
            for (let i = suffixes.length - 1; i >= 0; i--) cmds.push(suffixes[i]);
            suffixes = [];
            break;
          }
          trimEnd();
          out.push(`\n${ind}`);
          pos = ind.length;
          break;
        default: break;
      }
    }
    trimEnd();
    return out.join('');
  }

  // ---- parser: statements, items (tokens / groups / comments)

  function isWord(item, re) {
    return item && item.kind === 'tok' && item.type === 'word' && re.test(item.text);
  }

  function isBlockGroup(item) {
    return item && item.kind === 'group' && item.open === '{';
  }

  function parsePowerShell(toks) {
    let i = 0;
    let ok = true;

    function nextSignificant(from) {
      for (let j = from; j < toks.length; j++) {
        const t = toks[j];
        if (t.type !== 'ws' && t.type !== 'nl' && t.type !== 'cont') return t;
      }
      return null;
    }

    // kind: block (statements split by new lines and ;), hash (entries), paren (; is a token)
    function parseList(kind, close) {
      const stmts = [];
      let cur = null;
      let ws = false;
      let cont = false;
      let newlines = 0;   // new lines since the last content
      let contNewlines = 0;   // line breaks inside the current statement since its last item
      const start = () => {
        if (!cur) cur = { items: [], blankBefore: stmts.length > 0 && newlines >= 2 };
      };
      const end = () => {
        if (cur && cur.items.length) stmts.push(cur);
        cur = null;
      };
      const add = (item) => {
        start();
        if (contNewlines >= 2) item.blank = true;
        contNewlines = 0;
        cur.items.push(item);
        ws = false;
        cont = false;
        newlines = 0;
      };

      while (i < toks.length) {
        const t = toks[i];
        if (t.type === 'ws') { ws = true; i++; continue; }
        if (t.type === 'cont') { ws = true; cont = true; i++; continue; }
        if (t.type === 'nl') {
          i++;
          if (!cur) { newlines++; continue; }
          const items = cur.items;
          let prev = null;
          for (let k = items.length - 1; k >= 0; k--) {
            if (items[k].kind !== 'comment') { prev = items[k]; break; }
          }
          const next = nextSignificant(i);
          const first = items[0];
          const continues = cont
            || (prev && prev.kind === 'tok' && (prev.type === 'pipe' || prev.type === 'assign' || prev.text === ','
              || (kind === 'paren' && prev.text === ';')))
            || (prev && prev.kind === 'group' && items[items.length - 1] === prev && next && (
              next.type === 'pipe' || next.type === 'close'
              || (isBlockGroup(prev) && next.type === 'word' && /^(else|elseif|catch|finally)$/i.test(next.text))
              || (isBlockGroup(prev) && next.type === 'word' && /^(while|until)$/i.test(next.text) && isWord(first, /^do$/i))
              || (!isBlockGroup(prev) && next.type === 'open' && next.text === '{' && isWord(first, /^\w+$/) && BLOCK_KEYWORDS.has(first.text.toLowerCase()))))
            || (kind === 'switch' && prev && items[items.length - 1] === prev && !isBlockGroup(prev) && next && next.type === 'open' && next.text === '{')
            || (prev && prev.kind === 'tok' && items[items.length - 1] === prev && next && (
              next.type === 'pipe' || next.type === 'close'
              || (next.type === 'open' && next.text === '{' && isWord(first, /^\w+$/) && BLOCK_KEYWORDS.has(first.text.toLowerCase()))));
          // A backtick continues one line only: "`" followed by a blank line ends the statement.
          if (continues) { ws = true; cont = false; contNewlines++; continue; }
          contNewlines = 0;
          end();
          newlines = 1;
          continue;
        }
        if (t.type === 'comment') {
          i++;
          if (!cur || !cur.items.length) {
            start();
            cur.comment = t.text;
            stmts.push(cur);
            cur = null;
            newlines = 0;
            continue;
          }
          if (t.text.startsWith('#')) {
            cur.items.push({ kind: 'comment', text: t.text });
            ws = true;
          } else {
            add({ kind: 'tok', type: 'word', text: t.text, ws });
          }
          continue;
        }
        if (t.text === ';' && kind !== 'paren') {
          i++;
          end();
          newlines = 0;
          continue;
        }
        if (t.type === 'open') {
          i++;
          const wsBefore = ws;
          const isSwitchBody = t.text === '{' && cur && isWord(cur.items[0], /^switch$/i) && !cur.items.some(isBlockGroup);
          const listKind = t.text === '@{' ? 'hash' : (t.text === '(' || t.text === '[') ? 'paren' : isSwitchBody ? 'switch' : 'block';
          const list = parseList(listKind, CLOSE_FOR[t.text]);
          add({ kind: 'group', open: t.text, close: CLOSE_FOR[t.text], list, ws: wsBefore });
          continue;
        }
        if (t.type === 'close') {
          if (t.text === close) {
            i++;
            end();
            return stmts;
          }
          ok = false;
          if (close) { end(); return stmts; }
          i++;
          add({ kind: 'tok', type: 'close', text: t.text, ws });
          continue;
        }
        i++;
        add({ kind: 'tok', type: t.type, text: t.text, ws });
      }
      if (close) ok = false;
      end();
      return stmts;
    }

    const list = parseList('block', null);
    return { list, ok };
  }

  // ---- layout

  function buildDoc(topList) {
    // Separators between the items of a statement (same rules as the line formatter).
    function prepare(stmt, listKind) {
      if (stmt.seps) return;
      const items = stmt.items;
      stmt.seps = items.map(() => '');
      let stmtFirst = items[0];
      let assignSeen = false;
      const view = (item, asPrev) => {
        if (item.kind === 'group') return { type: asPrev ? 'close' : 'open', text: asPrev ? item.close : item.open, ws: item.ws ? ' ' : '' };
        return { type: item.type, text: item.text, ws: item.ws ? ' ' : '', isAssign: item.isAssign };
      };
      for (let k = 1; k < items.length; k++) {
        const cur = items[k];
        const prev = items[k - 1];
        if (cur.kind === 'comment' || prev.kind === 'comment') continue;
        const ctx = {
          assign: !assignSeen && (listKind === 'hash' || (stmtFirst.kind === 'tok' && (stmtFirst.type === 'var')) || (stmtFirst.kind === 'group' && stmtFirst.open === '['))
        };
        const curView = view(cur, false);
        if (cur.kind === 'tok' && cur.type === 'assign') cur.isAssign = curView.isAssign = ctx.assign;
        stmt.seps[k] = spaceBefore(view(prev, true), curView, ctx);
        if (cur.kind === 'tok' && (cur.type === 'assign' || cur.type === 'pipe')) assignSeen = true;
      }
      stmt.forceBodies = isWord(items[0], /^\w+$/) && BLOCK_KEYWORDS.has(items[0].text.toLowerCase());
      // Pipeline segments; comments right after a pipe stay with the segment before it.
      const segs = [];
      let seg = { stmt, from: 0, to: 0, pipe: null, pipeComments: [] };
      for (let k = 0; k < items.length; k++) {
        const it = items[k];
        if (it.kind === 'tok' && it.type === 'pipe') {
          seg.to = k;
          seg.pipe = it.text;
          let j = k + 1;
          while (j < items.length && items[j].kind === 'comment') { seg.pipeComments.push(items[j].text); j++; }
          segs.push(seg);
          seg = { stmt, from: j, to: j, pipe: null, pipeComments: [] };
          k = j - 1;
        }
      }
      seg.to = items.length;
      segs.push(seg);
      stmt.segs = segs.filter((s) => s.to > s.from || s.pipe);
    }

    const commentDoc = (text) => concat([lineSuffix(` ${text}`), BREAK_PARENT]);

    function itemDoc(stmt, item, expandTarget, last) {
      if (item.kind === 'tok') return item.text;
      // A comment inside a statement ends its line there (the source broke the
      // line at that continuation point too); a trailing one rides at the end.
      if (item.kind === 'comment') return last ? commentDoc(item.text) : concat([` ${item.text}`, HARDLINE]);
      if (item === expandTarget) return expandedGroupDoc(item, stmt.forceBodies);
      return groupDoc(item, stmt.forceBodies && item.open === '{');
    }

    // Items from..to of a statement, optionally with `expandTarget` expanded.
    function rangeDoc(stmt, from, to, expandTarget, sepOverride) {
      const parts = [];
      for (let k = from; k < to; k++) {
        const item = stmt.items[k];
        const afterComment = k > from && stmt.items[k - 1].kind === 'comment';
        if (k > from && item.kind !== 'comment' && !afterComment) parts.push(sepOverride && sepOverride[k] !== undefined ? sepOverride[k] : stmt.seps[k]);
        parts.push(itemDoc(stmt, item, expandTarget, k === stmt.items.length - 1));
      }
      return concat(parts);
    }

    function pipeTail(seg) {
      return seg.pipeComments.map((c) => ` ${c}`);
    }

    function lastGroup(stmt, from = 0, to = stmt.items.length) {
      for (let k = to - 1; k >= from; k--) {
        const it = stmt.items[k];
        if (it.kind === 'group' && it.open !== '[') return it;
      }
      return null;
    }

    function segsFlat(stmt, expandTarget) {
      const parts = [];
      stmt.segs.forEach((seg, n) => {
        parts.push(rangeDoc(stmt, seg.from, seg.to, expandTarget));
        if (seg.pipe) parts.push(` ${seg.pipe} `, ...pipeTail(seg));
      });
      return concat(parts);
    }

    // Long command: parameters after the first one go on backtick continuation lines.
    function paramsDoc(stmt, seg) {
      const items = stmt.items;
      let s = seg.from;
      const isCommandWord = (it) => it && it.kind === 'tok' && it.type === 'word' && /^[A-Za-z_]/.test(it.text) && !BLOCK_KEYWORDS.has(it.text.toLowerCase());
      if (!isCommandWord(items[s])) {
        let a = -1;
        for (let k = seg.from; k < seg.to; k++) if (items[k].kind === 'tok' && items[k].type === 'assign') { a = k; break; }
        if (a < 0 || !isCommandWord(items[a + 1])) return null;
        s = a + 1;
      }
      const params = [];
      for (let k = s + 1; k < seg.to; k++) {
        const it = items[k];
        if (it.kind === 'comment') return null;
        if (it.kind === 'tok' && it.type === 'word' && /^-[A-Za-z_][\w-]*:?$/.test(it.text) && !PS_OPERATOR_RE.test(it.text) && it.ws) params.push(k);
      }
      if (params.length < 2) return null;
      const override = {};
      for (const k of params.slice(1)) override[k] = concat([' `', HARDLINE]);
      return concat([rangeDoc(stmt, seg.from, params[1], null), indentDoc(concat([override[params[1]], rangeDoc(stmt, params[1], seg.to, null, override)]))]);
    }

    function segmentDoc(stmt, seg) {
      if (seg.doc) return seg.doc;
      const states = [rangeDoc(stmt, seg.from, seg.to, null)];
      const g = lastGroup(stmt, seg.from, seg.to);
      if (g) states.push(rangeDoc(stmt, seg.from, seg.to, g));
      const p = paramsDoc(stmt, seg);
      states.push(p || states[0]);
      seg.doc = conditionalGroup(states);
      return seg.doc;
    }

    function stmtDoc(stmt, listKind) {
      if (stmt.doc) return stmt.doc;
      if (stmt.comment !== undefined) {
        stmt.doc = concat([stmt.comment, BREAK_PARENT]);
        return stmt.doc;
      }
      prepare(stmt, listKind);
      // A comment after a pipe keeps the pipeline broken there.
      const pipeComments = stmt.segs.some((seg) => seg.pipeComments.length);
      const states = pipeComments ? [] : [segsFlat(stmt, null)];
      const g = lastGroup(stmt);
      if (g && !pipeComments) states.push(segsFlat(stmt, g));
      if (stmt.segs.length > 1) {
        const rest = [];
        stmt.segs.forEach((seg, n) => {
          if (n === 0) return;
          const prevSeg = stmt.segs[n - 1];
          rest.push(` ${prevSeg.pipe}`, ...pipeTail(prevSeg), HARDLINE, segmentDoc(stmt, seg));
        });
        states.push(concat([segmentDoc(stmt, stmt.segs[0]), indentDoc(concat(rest))]));
      } else {
        states.push(paramsDoc(stmt, stmt.segs[0]) || states[0]);
      }
      stmt.doc = states.length === 1 ? group(states[0], true) : conditionalGroup(states);
      return stmt.doc;
    }

    function listDoc(stmts, listKind) {
      const parts = [];
      stmts.forEach((s, k) => {
        if (k > 0) parts.push(s.blankBefore ? concat([HARDLINE, HARDLINE]) : HARDLINE);
        parts.push(stmtDoc(s, listKind));
      });
      return concat(parts);
    }

    // A bracket group holding one statement with top-level commas: the commas
    // are the break points (one item per line when it does not fit).
    function commaChunks(g) {
      if (g.list.length !== 1) return null;
      return commaChunksOf(g.list[0]);
    }

    function commaChunksOf(stmt) {
      if (stmt.comment !== undefined) return null;
      prepare(stmt, 'paren');
      if (stmt.segs.length !== 1) return null;
      const cuts = [];
      stmt.items.forEach((it, k) => { if (it.kind === 'tok' && it.text === ',') cuts.push(k); });
      // Only binary commas (a,b / a, b): in command mode "a ,b" passes two arguments.
      if (!cuts.length || cuts.some((k) => stmt.items[k].ws)) return null;
      const chunks = [];
      let from = 0;
      for (const c of cuts) { chunks.push([from, c]); from = c + 1; }
      chunks.push([from, stmt.items.length]);
      if (chunks.some(([a, b]) => b <= a || stmt.items[a].kind === 'comment' || stmt.items[b - 1].kind === 'comment')) return null;
      return { stmt, chunks };
    }

    function groupContents(g) {
      const { open, close, list } = g;
      if (!list.length) return `${open}${close}`;
      if (open === '[') return concat([open, listDoc(list, 'paren'), close]);
      if (open === '{') return concat([open, indentDoc(concat([LINE, listDoc(list, 'block')])), LINE, close]);
      if (open === '@{') {
        const parts = [];
        list.forEach((s, k) => {
          if (k > 0) parts.push(s.blankBefore ? concat([HARDLINE, HARDLINE]) : concat([ifBreak('', ';'), LINE]));
          parts.push(stmtDoc(s, 'hash'));
        });
        return concat([open, indentDoc(concat([LINE, concat(parts)])), LINE, close]);
      }
      const commaParts = (cc, breakEach) => {
        const parts = [];
        cc.chunks.forEach(([a, b], n) => {
          if (n > 0) {
            parts.push(',', breakEach ? HARDLINE : LINE);
            if (cc.stmt.items[a].blank) parts.push(HARDLINE);
          }
          parts.push(rangeDoc(cc.stmt, a, b, null));
        });
        return concat(parts);
      };
      const cc = (open === '(' || open === '@(') ? commaChunks(g) : null;
      if (cc) return concat([open, indentDoc(concat([SOFTLINE, commaParts(cc, false)])), SOFTLINE, close]);
      if ((open === '(' || open === '@(') && list.length > 1) {
        // Several lines (e.g. param() with attributes on their own lines):
        // one comma-separated item per line as well.
        const parts = [];
        list.forEach((s, k) => {
          if (k > 0) parts.push(s.blankBefore ? concat([HARDLINE, HARDLINE]) : HARDLINE);
          const sc = commaChunksOf(s);
          parts.push(sc ? commaParts(sc, true) : stmtDoc(s, 'paren'));
        });
        return concat([open, indentDoc(concat([SOFTLINE, concat(parts)])), SOFTLINE, close]);
      }
      return concat([open, indentDoc(concat([SOFTLINE, listDoc(list, open === '(' ? 'paren' : 'block')])), SOFTLINE, close]);
    }

    function groupDoc(g, forced) {
      const key = forced ? 'docForced' : 'doc';
      if (g[key]) return g[key];
      const contents = groupContents(g);
      if (typeof contents === 'string') {
        g[key] = contents;
      } else {
        // ( / @( / $( holding one statement: flat, else hug its last group
        // (if ($a -and (Test-X -Name {  ...  })) {), else break inside.
        const hug = (g.open === '(' || g.open === '@(' || g.open === '$(') ? hugDoc(g) : null;
        g[key] = hug ? conditionalGroup([contents, hug, group(contents, true)]) : group(contents, forced && g.open === '{');
      }
      return g[key];
    }

    // The last group of a statement, expanded. A bracket holding a single
    // statement hugs it: @(Get-Item | ForEach-Object {  ...  })
    function expandedGroupDoc(g, forceBodies) {
      if (g.expanded) return g.expanded;
      let doc = hugDoc(g);
      if (!doc) {
        const contents = groupContents(g);
        doc = typeof contents === 'string' ? contents : group(contents, true);
      }
      void forceBodies;
      g.expanded = doc;
      return doc;
    }

    function hugDoc(g) {
      if (g.hug !== undefined) return g.hug;
      let doc = null;
      if ((g.open === '(' || g.open === '@(' || g.open === '$(') && g.list.length === 1 && g.list[0].comment === undefined) {
        const cc = commaChunks(g);
        const inner = g.list[0];
        prepare(inner, 'paren');
        if (cc) {
          const [a, b] = cc.chunks[cc.chunks.length - 1];
          const target = lastGroup(inner, a, b);
          if (target) {
            const parts = [];
            cc.chunks.forEach(([x, y], n) => {
              if (n > 0) parts.push(', ');
              parts.push(rangeDoc(inner, x, y, n === cc.chunks.length - 1 ? target : null));
            });
            doc = concat([g.open, concat(parts), g.close]);
          }
        } else {
          const target = lastGroup(inner);
          if (target) doc = concat([g.open, segsFlat(inner, target), g.close]);
        }
      }
      g.hug = doc;
      return doc;
    }

    return listDoc(topList, 'block');
  }

  // Significant tokens, each with whether whitespace (or a line break) preceded it.
  function significantTokens(text) {
    const out = [];
    let space = false;
    for (const t of tokenize(text)) {
      if (t.type === 'ws' || t.type === 'nl' || t.type === 'cont' || t.text === ';') { space = true; continue; }
      out.push({ key: `${t.type}\u0000${t.type === 'comment' ? t.text.replace(/[ \t]+$/gm, '') : t.text}`, space });
      space = false;
    }
    return out;
  }

  // Same tokens in the same order, and no two tokens glued together that were
  // apart in the source (spaces may only be added).
  function sameTokens(source, formatted) {
    const a = significantTokens(source);
    const b = significantTokens(formatted);
    const isOpen = (t) => t && t.key.startsWith('open\u0000');
    const isClose = (t) => t && t.key.startsWith('close\u0000');
    // Space right inside brackets never matters: ( $x ) -> ($x), { } -> {}
    return a.length === b.length
      && a.every((x, k) => x.key === b[k].key && (k === 0 || !x.space || b[k].space || isOpen(a[k - 1]) || isClose(x)));
  }

  function formatPowerShellCanonical(text, width) {
    const toks = tokenize(text);
    // "word`<newline>" without a space escapes the newline into the word instead
    // of continuing the line; leave such scripts to the line-preserving formatter.
    if (toks.some((t, k) => t.type === 'cont' && k > 0 && toks[k - 1].type !== 'ws')) return null;
    const { list, ok } = parsePowerShell(toks);
    if (!ok) return null;
    return printDoc(buildDoc(list), width);
  }

  function formatPowerShell(src, options = {}) {
    const text = String(src || '').replace(/\r\n/g, '\n').replace(/\r/g, '\n');
    const width = options.printWidth || PRINT_WIDTH;
    let out = null;
    try {
      out = formatPowerShellCanonical(text, width);
    } catch {
      out = null;
    }
    // Safety net: the layout must keep every token in order; otherwise (or for
    // unbalanced brackets while typing) fall back to the line-preserving formatter.
    if (out === null || !sameTokens(text, out)) return formatPowerShellLines(text);
    return keepFinalNewline(text, out.replace(/^\n+/, ''));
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
