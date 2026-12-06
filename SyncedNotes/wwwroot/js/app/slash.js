/* SyncedNotes – slash commands: type "/" in the editor for a menu of quick inserts (/table, /code, /todo, /date…).
 * The menu opens when "/" is typed at the start of a line or after a space, so "and/or", URLs and paths are left
 * alone, and never inside a fenced code block. The letters after the slash filter it; Enter or Tab inserts and Esc
 * dismisses. An insert replaces the "/command" in one undo step, so Ctrl+Z brings back what you typed. */
(function ($) {
    'use strict';
    const { util, ui, store, markdown } = SN;
    const esc = util.escapeHtml;

    /** A command name can contain letters, digits and _ - + # (for /c++ and /c#). */
    const NAME_CHAR = /[\p{L}\p{N}_+#-]/u;
    const QUERY = /^[\p{L}\p{N}_+#-]*$/u;
    const MAX_QUERY = 30;

    // ------------------------------------------------------------------ What each command inserts
    // A plan is { start, end, text, selStart, selEnd }: replace [start, end) of the note with text and select.

    const isBlank = (line) => line === null || !line.trim();
    // Leading quote markers, then a list, task or heading marker.
    const MARKERS = /^(?:>[ \t]?)*(?:[-*+][ \t]+(?:\[[ xX]\][ \t]+)?|\d{1,9}[.)][ \t]+|#{1,6}[ \t]+)?/;

    /** The line around the "/command" at [start, end), the text either side of it, and the lines above and below. */
    function lineContext(v, start, end) {
        const lineStart = v.lastIndexOf('\n', start - 1) + 1;
        const nl = v.indexOf('\n', end);
        const lineEnd = nl < 0 ? v.length : nl;
        let prevLine = null, nextLine = null;
        if (lineStart > 0) prevLine = v.slice(lineStart >= 2 ? v.lastIndexOf('\n', lineStart - 2) + 1 : 0, lineStart - 1);
        if (nl >= 0) {
            const after = v.indexOf('\n', nl + 1);
            nextLine = v.slice(nl + 1, after < 0 ? v.length : after);
        }
        return { lineStart, lineEnd, before: v.slice(lineStart, start), after: v.slice(end, lineEnd), prevLine, nextLine };
    }

    /** Joins the text either side of the removed command without leaving a double or trailing space. */
    function closeGap(left, right) {
        if (!right.trim()) return [left.replace(/[ \t]+$/, ''), ''];
        if (!left.trim() || /[ \t]$/.test(left)) right = right.replace(/^[ \t]+/, '');
        return [left, right];
    }

    /** The marker for a list, quote or heading line, continuing the list above (same bullet, next number). */
    function linePrefix(kind, indent, prevLine) {
        const prev = prevLine === null ? null : /^([ \t]*)(?:([-*+])|(\d{1,9})([.)]))[ \t]/.exec(prevLine);
        const above = prev && prev[1] === indent ? prev : null;
        switch (kind) {
            case 'h1': return '# ';
            case 'h2': return '## ';
            case 'h3': return '### ';
            case 'ul': return `${indent}${above && above[2] ? above[2] : '-'} `;
            case 'task': return `${indent}${above && above[2] ? above[2] : '-'} [ ] `;
            case 'ol': return `${indent}${above && above[3] ? `${Number(above[3]) + 1}${above[4]}` : '1.'} `;
            default: return `${indent}> `;
        }
    }

    /** Turns the command's line into a heading, list item, checklist item or quote: "Buy milk /todo" → "- [ ] Buy milk". */
    function planLine(v, start, end, kind) {
        const c = lineContext(v, start, end);
        const indent = /^[ \t]*/.exec(c.before)[0];
        const text = c.before.slice(indent.length);
        const [left, right] = closeGap(text.slice(MARKERS.exec(text)[0].length), c.after);
        const prefix = linePrefix(kind, indent, c.prevLine);
        const caret = c.lineStart + prefix.length + left.length;
        return { start: c.lineStart, end: c.lineEnd, text: prefix + left + right, selStart: caret, selEnd: caret };
    }

    /**
     * Inserts a block (table, code block, divider). An empty line (or one with only a list marker) becomes the
     * block; on a line with text, the block goes below it. Blank lines keep it apart from the text around it, so a
     * divider never turns the line above into a heading and the line below a table doesn't become a row.
     */
    function planBlock(v, start, end, block) {
        const c = lineContext(v, start, end);
        const indent = /^[ \t]*/.exec(c.before)[0];
        const rest = (c.before + c.after).slice(indent.length);
        const bare = !rest.slice(MARKERS.exec(rest)[0].length).trim();
        const lines = block.lines.map((l) => (bare ? indent : '') + l);
        const head = bare ? (isBlank(c.prevLine) ? '' : '\n') : `${closeGap(c.before, c.after).join('')}\n\n`;
        const tail = isBlank(c.nextLine) ? '' : '\n';
        let selStart = c.lineStart + head.length + (bare ? indent.length : 0) + block.sel.col;
        for (let i = 0; i < block.sel.line; i++) selStart += lines[i].length + 1;
        return { start: c.lineStart, end: c.lineEnd, text: head + lines.join('\n') + tail, selStart, selEnd: selStart + block.sel.length };
    }

    /** Replaces just the "/command" with text, selecting [from, to) of it (by default the caret goes after it). */
    function planText(start, end, text, from, to) {
        const s = start + (from ?? text.length);
        return { start, end, text, selStart: s, selEnd: to === undefined ? s : start + to };
    }

    const TABLE = {
        lines: ['| Column 1 | Column 2 | Column 3 |', '| --- | --- | --- |', '|  |  |  |', '|  |  |  |'],
        sel: { line: 0, col: 2, length: 8 },
    };
    const DIVIDER = { lines: ['---', ''], sel: { line: 1, col: 0, length: 0 } };
    const codeBlock = (lang) => ({ lines: ['```' + lang, '', '```'], sel: { line: 1, col: 0, length: 0 } });

    const pad = (n) => String(n).padStart(2, '0');
    const isoDate = (d) => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
    const longDate = (d) => d.toLocaleDateString(undefined, { weekday: 'long', year: 'numeric', month: 'long', day: 'numeric' });
    const time = (d) => d.toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });

    const toLine = (kind) => (v, s, e) => planLine(v, s, e, kind);
    const toBlock = (b) => (v, s, e) => planBlock(v, s, e, b);
    /** A date or time: the menu previews exactly what will be inserted. */
    const stamp = (format) => ({ sub: () => format(new Date()), plan: (v, s, e) => planText(s, e, format(new Date())) });

    // ------------------------------------------------------------------ Commands
    /*
     * name: what you type after the slash. aliases: other names (languages). words: extra search terms.
     * hidden: only listed when it matches what you've typed (the code block languages).
     */
    const COMMANDS = [
        { name: 'h1', title: 'Heading 1', icon: 'bi-type-h1', words: 'heading title', plan: toLine('h1') },
        { name: 'h2', title: 'Heading 2', icon: 'bi-type-h2', words: 'heading subtitle', plan: toLine('h2') },
        { name: 'h3', title: 'Heading 3', icon: 'bi-type-h3', words: 'heading', plan: toLine('h3') },
        { name: 'bullet', title: 'Bulleted list', icon: 'bi-list-ul', words: 'unordered ul', plan: toLine('ul') },
        { name: 'numbered', title: 'Numbered list', icon: 'bi-list-ol', words: 'ordered ol', plan: toLine('ol') },
        { name: 'todo', title: 'Checklist', icon: 'bi-check2-square', words: 'task checkbox list', plan: toLine('task') },
        { name: 'quote', title: 'Quote', icon: 'bi-quote', words: 'blockquote', plan: toLine('quote') },
        { name: 'code', title: 'Code block', icon: 'bi-code-square', words: 'snippet fence', plan: toBlock(codeBlock('')) },
        { name: 'table', title: 'Table', icon: 'bi-table', words: 'grid columns rows', plan: toBlock(TABLE) },
        { name: 'divider', title: 'Divider', icon: 'bi-dash-lg', words: 'hr horizontal rule line separator', plan: toBlock(DIVIDER) },
        { group: 'Insert', name: 'date', title: 'Date', icon: 'bi-calendar-event', words: 'today', ...stamp(isoDate) },
        { group: 'Insert', name: 'longdate', title: 'Long date', icon: 'bi-calendar3', words: 'today day', ...stamp(longDate) },
        { group: 'Insert', name: 'time', title: 'Time', icon: 'bi-clock', words: 'clock hour', ...stamp(time) },
        { group: 'Insert', name: 'now', title: 'Date and time', icon: 'bi-calendar-check', words: 'datetime timestamp today', ...stamp((d) => `${isoDate(d)} ${time(d)}`) },
        { group: 'Insert', name: 'link', title: 'Link', icon: 'bi-link-45deg', words: 'url hyperlink web', plan: (v, s, e) => planText(s, e, '[link text](https://)', 1, 10) },
        { group: 'Insert', name: 'wikilink', title: 'Link to a note', icon: 'bi-journal-arrow-up', words: 'note page wiki', plan: (v, s, e) => planText(s, e, '[[Note title]]', 2, 12) },
        {
            group: 'Insert', name: 'image', title: 'Image', icon: 'bi-image', words: 'img picture photo upload',
            plan: (v, s, e) => planText(s, e, ''),
            after: () => SN.editor.format('image'), // the file picker; the image goes where the command was
        },
    ];

    // "/sql", "/csharp", "/js"… insert a code block for that language.
    const aliasesOf = {};
    for (const [alias, id] of Object.entries(markdown.LANGUAGE_ALIASES)) (aliasesOf[id] = aliasesOf[id] || []).push(alias);
    for (const [id, label] of markdown.LANGUAGE_MENU) {
        if (id === 'plaintext') continue;
        COMMANDS.push({ name: id, aliases: aliasesOf[id], title: 'Code block', sub: label, icon: 'bi-code-square', words: `code ${label}`, hidden: true, plan: toBlock(codeBlock(id)) });
    }

    for (const c of COMMANDS) {
        c.group = c.group || 'Blocks';
        c.names = [c.name, ...(c.aliases || [])];
        c.terms = `${c.title} ${c.words || ''}`.toLowerCase().split(/[\s,/]+/).filter(Boolean);
        c.text = `${c.name} ${c.title}`.toLowerCase();
    }

    /** Higher is better; -1 hides the command. Names beat search terms, and exact matches beat prefixes. */
    function score(c, q) {
        if (!q) return c.hidden ? -1 : 0;
        let s = -1;
        if (c.names.includes(q)) s = 4000;
        else if (c.names.some((n) => n.startsWith(q))) s = 3000 - Math.min(...c.names.filter((n) => n.startsWith(q)).map((n) => n.length));
        else if (c.terms.includes(q)) s = 2500;
        else if (c.terms.some((t) => t.startsWith(q))) s = 2000;
        else if (q.length > 1 && c.text.includes(q)) s = 1000;
        return s > 0 && c.hidden ? s / 2 : s;
    }

    function filter(q) {
        q = q.toLowerCase();
        return COMMANDS.map((c, i) => ({ c, s: score(c, q), i })).filter((x) => x.s >= 0)
            .sort((a, b) => b.s - a.s || a.i - b.i).map((x) => x.c);
    }

    // ------------------------------------------------------------------ The menu
    let ta, menu, list;
    let slashAt = -1;     // position of the "/" being completed, or -1 when the menu is closed
    let query = null;
    let results = [];
    let index = 0;
    let picked = false;   // the user chose an item with the arrows or the mouse
    let pointerInMenu = false;
    let positionQueued = false;

    const enabled = () => store.state.prefs.slashCommands !== false;
    const isOpen = () => slashAt >= 0 && !menu.hidden;

    /** Called on every "/" typed into the editor: opens the menu if the slash starts a command. */
    function maybeOpen() {
        const v = ta.value, pos = ta.selectionStart - 1;
        if (!enabled() || pos < 0 || ta.selectionStart !== ta.selectionEnd || v[pos] !== '/') return;
        if (pos > 0 && !/\s/.test(v[pos - 1])) return;           // "and/or", "https://", "src/app"
        if (NAME_CHAR.test(v[pos + 1] || '')) return;            // typed in front of a word
        if (markdown.inFence(v, pos)) return;                    // code
        slashAt = pos;
        query = null;
        update();
    }

    /** Follows the text and caret: refilters as you type and closes once you've left the command. */
    function update() {
        if (slashAt < 0) return;
        const v = ta.value, caret = ta.selectionStart;
        const q = v.slice(slashAt + 1, caret);
        if (!enabled() || !SN.editor.currentId() || SN.editor.isReadOnly() || document.activeElement !== ta ||
            caret !== ta.selectionEnd || caret <= slashAt || v[slashAt] !== '/' ||
            q.length > MAX_QUERY || !QUERY.test(q) || NAME_CHAR.test(v[caret] || '')) {
            close();
            return;
        }
        if (q !== query) {
            query = q;
            results = filter(q);
            index = 0;
            picked = false;
            render();
        }
        queuePosition();
    }

    function close() {
        if (slashAt < 0) return;
        slashAt = -1;
        query = null;
        results = [];
        menu.hidden = true;
        list.innerHTML = '';
        ta.removeAttribute('aria-activedescendant');
        ta.removeAttribute('aria-controls');
    }

    function render() {
        const grouped = !query;
        let group = null;
        const html = [];
        results.forEach((c, i) => {
            if (grouped && c.group !== group) { group = c.group; html.push(`<li class="slash-group" role="presentation">${esc(group)}</li>`); }
            const sub = typeof c.sub === 'function' ? c.sub() : c.sub;
            html.push(`<li class="slash-item${i === index ? ' active' : ''}" role="option" id="slash-opt-${i}" data-index="${i}" aria-selected="${i === index}">
                <span class="si-icon"><i class="bi ${c.icon}" aria-hidden="true"></i></span>
                <span class="si-text"><span class="si-title">${esc(c.title)}</span>${sub ? `<span class="si-sub">${esc(sub)}</span>` : ''}</span>
                <span class="si-key" aria-hidden="true">/${esc(c.name)}</span></li>`);
        });
        list.innerHTML = html.join('');
        list.scrollTop = 0;
        // No matches: hide the menu but keep following the text, so Backspace brings it back.
        menu.hidden = !results.length;
        if (results.length) {
            ta.setAttribute('aria-controls', list.id);
            ta.setAttribute('aria-activedescendant', 'slash-opt-0');
        } else {
            ta.removeAttribute('aria-activedescendant');
        }
    }

    function select(i, byUser) {
        if (!results.length) return;
        index = (i + results.length) % results.length;
        if (byUser) picked = true;
        for (const el of list.querySelectorAll('.slash-item')) {
            const on = Number(el.dataset.index) === index;
            el.classList.toggle('active', on);
            el.setAttribute('aria-selected', String(on));
        }
        const el = document.getElementById(`slash-opt-${index}`);
        if (!el) return;
        if (index === 0) list.scrollTop = 0; else el.scrollIntoView({ block: 'nearest' });
        ta.setAttribute('aria-activedescendant', el.id);
    }

    /** Places the menu under the slash, or above it when there's more room there (e.g. near the keyboard). */
    function position() {
        if (!isOpen()) return;
        const at = ui.caretRect(ta, slashAt);
        const box = ta.getBoundingClientRect();
        if (at.bottom < box.top || at.top > box.bottom) { close(); return; } // scrolled out of sight
        const vv = window.visualViewport;
        const viewTop = vv ? vv.offsetTop : 0;
        const viewBottom = vv ? vv.offsetTop + vv.height : window.innerHeight;
        const viewRight = vv ? vv.offsetLeft + vv.width : window.innerWidth;
        const gap = 4, margin = 8;
        menu.style.maxHeight = '';
        const natural = menu.offsetHeight;
        const below = viewBottom - margin - (at.bottom + gap);
        const above = at.top - gap - (viewTop + margin);
        const useBelow = below >= Math.min(natural, 180) || below >= above;
        const height = Math.min(natural, Math.max(useBelow ? below : above, 96));
        menu.style.maxHeight = `${height}px`;
        menu.style.top = `${Math.round(useBelow ? at.bottom + gap : at.top - gap - height)}px`;
        menu.style.left = `${Math.round(util.clamp(at.left - 14, margin, viewRight - menu.offsetWidth - margin))}px`;
        menu.classList.toggle('above', !useBelow);
    }

    function queuePosition() {
        if (positionQueued) return;
        positionQueued = true;
        requestAnimationFrame(() => { positionQueued = false; position(); });
    }

    /** Runs the i-th command: replaces the "/command" (one undo step), then any follow-up such as the file picker. */
    function accept(i) {
        const c = results[i];
        if (!c || slashAt < 0) return;
        const v = ta.value, start = slashAt, end = ta.selectionStart;
        close();
        const p = c.plan(v, start, end);
        SN.editor.replaceRange(p.start, p.end, p.text, p.selStart, p.selEnd);
        if (c.after) c.after();
    }

    /** Keyboard handling while the menu shows; called first by the editor's keydown. Returns true if it used the key. */
    function handleKey(e) {
        if (!isOpen() || e.ctrlKey || e.metaKey || e.altKey) return false;
        switch (e.key) {
            case 'ArrowDown': select(index + 1, true); break;
            case 'ArrowUp': select(index - 1, true); break;
            case 'PageDown': select(Math.min(index + 5, results.length - 1), true); break;
            case 'PageUp': select(Math.max(index - 5, 0), true); break;
            case 'Enter':
            case 'Tab':
                if (e.shiftKey) return false;
                // A lone "/" at the end of a line followed by Enter is just text: only insert once you've chosen.
                if (!query && !picked) { close(); return false; }
                accept(index);
                break;
            case 'Escape': close(); break;
            default: return false;
        }
        e.preventDefault();
        return true;
    }

    // ------------------------------------------------------------------ Events
    function bind() {
        ta.addEventListener('input', (e) => {
            // The editor's own input handler has already run, and its 'change' event refiltered an open menu.
            if (slashAt < 0 && e.data === '/' && (e.inputType === 'insertText' || e.inputType === 'insertCompositionText')) maybeOpen();
        });
        // Moving the caret out of the command (arrows, Home, a click) closes the menu.
        ta.addEventListener('keyup', () => update());
        ta.addEventListener('click', () => update());
        ta.addEventListener('blur', () => { if (!pointerInMenu) close(); });
        ta.addEventListener('scroll', queuePosition, { passive: true });
        window.addEventListener('resize', queuePosition);
        if (window.visualViewport) {
            window.visualViewport.addEventListener('resize', queuePosition);
            window.visualViewport.addEventListener('scroll', queuePosition);
        }

        // The menu never takes focus, so the caret stays in the note and typing keeps filtering.
        $(menu).on('pointerdown', () => { pointerInMenu = true; })
            .on('mousedown', (e) => e.preventDefault())
            .on('mousemove', '.slash-item', function () {
                const i = Number(this.dataset.index);
                if (i !== index) select(i, true);
            })
            .on('click', '.slash-item', function () { accept(Number(this.dataset.index)); });
        document.addEventListener('pointerup', () => setTimeout(() => { pointerInMenu = false; }, 0), true);
        document.addEventListener('pointercancel', () => { pointerInMenu = false; }, true);

        SN.editor.onEvent((type) => {
            if (type === 'change') update(); else close(); // another note, preview mode, read-only, closed
        });
        store.on('prefs', () => { if (!enabled()) close(); });
    }

    function init() {
        ta = SN.editor.textarea();
        menu = document.getElementById('slashMenu');
        list = document.getElementById('slashList');
        bind();
    }

    SN.slash = { init, handleKey, isOpen, close, commands: () => COMMANDS.map((c) => c.name) };
})(jQuery);
