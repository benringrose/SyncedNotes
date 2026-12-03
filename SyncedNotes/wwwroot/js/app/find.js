/* SyncedNotes – find and replace in the Markdown editor (Ctrl+F / Ctrl+H).
 * A textarea can't style parts of its text, so matches are drawn by a mirror element behind the
 * (transparent) textarea. The mirror copies the textarea's font, padding and width, so every <mark>
 * sits exactly under its text, and it follows the textarea's scroll position. */
(function ($) {
    'use strict';
    const { util, ui, store } = SN;
    const esc = util.escapeHtml;

    /** Matches beyond this are still replaced by "Replace all" but aren't highlighted or counted. */
    const MAX_MATCHES = 10000;
    /** Notes shorter than this re-highlight on every keystroke; longer ones wait for a pause in typing. */
    const INSTANT_LENGTH = 50000;
    const WORD_CHAR = /[\p{L}\p{N}_]/u;
    const MIRRORED = [
        'fontFamily', 'fontSize', 'fontWeight', 'fontStyle', 'fontStretch', 'fontVariant', 'fontKerning',
        'fontFeatureSettings', 'fontVariationSettings', 'fontVariantLigatures', 'lineHeight', 'letterSpacing',
        'wordSpacing', 'textIndent', 'textTransform', 'textRendering', 'tabSize', 'direction',
        'whiteSpace', 'wordBreak', 'overflowWrap', 'paddingTop', 'paddingRight', 'paddingBottom', 'paddingLeft',
    ];
    const OPTION_KEYS = { KeyC: 'matchCase', KeyW: 'wholeWord', KeyR: 'regex' };

    let ta, bar, findInput, replaceInput, replaceRow, toggleBtn, countEl, mirror, inner;
    let isOpen = false;
    let showReplace = false;
    const opts = { matchCase: false, wholeWord: false, regex: false };

    let matches = [];      // [{ start, end, m }] sorted by start; m is the RegExp match (for $1 in replacements)
    let capped = false;
    let error = null;
    let current = -1;      // index into matches
    let anchor = 0;        // the current match is the first one that starts at or after this position
    let searchedValue = null;
    let suppressChange = false;
    let renderQueued = false;

    const refreshSoon = util.debounce(() => { anchor = ta.selectionStart; refresh(); }, 150, 600);

    // ------------------------------------------------------------------ Searching
    const escapeRegex = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    const isWordChar = (ch) => !!ch && WORD_CHAR.test(ch);

    function buildRegex(query) {
        const flags = 'g' + (opts.matchCase ? '' : 'i');
        if (!opts.regex) return new RegExp(escapeRegex(query), flags);
        // ^ and $ match at line breaks. Try Unicode mode first (for \p{…} and \u{…}) and fall back for
        // patterns that are only valid without it, such as \- outside a character class.
        try { return new RegExp(query, flags + 'mu'); } catch { return new RegExp(query, flags + 'm'); }
    }

    /** "cat" in "concat" isn't a whole word; "#tag" in "a #tag." is (only word characters need a boundary). */
    function isWholeWord(v, start, end) {
        if (start > 0 && isWordChar(v[start - 1]) && isWordChar(v[start])) return false;
        if (end < v.length && isWordChar(v[end]) && isWordChar(v[end - 1])) return false;
        return true;
    }

    function search(value, query, limit) {
        const result = { list: [], capped: false, error: null };
        if (!query) return result;
        let re;
        try { re = buildRegex(query); } catch { result.error = 'Invalid regular expression'; return result; }
        // Moves on one character. In Unicode mode a whole surrogate pair: V8 steps back to the start of a
        // pair if lastIndex points inside it, which would find the same match forever.
        const nextIndex = (i) => {
            if (re.unicode && i + 1 < value.length) {
                const a = value.charCodeAt(i), b = value.charCodeAt(i + 1);
                if (a >= 0xd800 && a <= 0xdbff && b >= 0xdc00 && b <= 0xdfff) return i + 2;
            }
            return i + 1;
        };
        let m;
        while ((m = re.exec(value)) !== null) {
            const start = m.index, end = start + m[0].length;
            if (end === start) re.lastIndex = nextIndex(start); // step past empty matches such as ^ or \b
            if (opts.wholeWord && !isWholeWord(value, start, end)) { re.lastIndex = nextIndex(start); continue; }
            if (result.list.length >= limit) { result.capped = true; break; }
            result.list.push({ start, end, m: opts.regex ? m : null });
        }
        return result;
    }

    /** Expands $&, $1, $<name>, $$ and \n, \t in regex mode; otherwise the replacement is literal. */
    function expand(template, match, value) {
        if (!opts.regex) return template;
        const m = match.m;
        return template.replace(/\$(?:(\$)|(&)|(`)|(')|(\d{1,2})|<([^>]*)>)|\\([nt\\])/g, (all, dollar, amp, before, after, num, name, escaped) => {
            if (dollar) return '$';
            if (amp) return m[0];
            if (before) return value.slice(0, match.start);
            if (after) return value.slice(match.end);
            if (num !== undefined) {
                const n = Number(num);
                if (n >= 1 && n < m.length) return m[n] ?? '';
                const first = Number(num[0]); // $12 with only one group means $1 followed by "2"
                if (num.length === 2 && first >= 1 && first < m.length) return (m[first] ?? '') + num[1];
                return all;
            }
            if (name !== undefined) return m.groups && Object.hasOwn(m.groups, name) ? (m.groups[name] ?? '') : all;
            if (escaped) return escaped === 'n' ? '\n' : escaped === 't' ? '\t' : '\\';
            return all;
        });
    }

    /** Index of the first match starting at or after pos (wrapping to the first match). */
    function indexAtOrAfter(pos) {
        let lo = 0, hi = matches.length;
        while (lo < hi) {
            const mid = (lo + hi) >> 1;
            if (matches[mid].start < pos) lo = mid + 1; else hi = mid;
        }
        return lo < matches.length ? lo : 0;
    }

    function refresh(o) {
        if (!isOpen) return;
        refreshSoon.cancel();
        const value = ta.value;
        const r = search(value, findInput.value, MAX_MATCHES);
        matches = r.list;
        capped = r.capped;
        error = r.error;
        searchedValue = value;
        current = matches.length ? indexAtOrAfter(anchor) : -1;
        renderCount();
        renderHighlights();
        if (o && o.reveal) reveal();
    }

    /** Makes sure the matches describe the text as it is now (typing may have a refresh pending). */
    function ensureFresh() {
        if (refreshSoon.pending()) refreshSoon.flush();
        else if (searchedValue !== ta.value) { anchor = ta.selectionStart; refresh(); }
    }

    // ------------------------------------------------------------------ Rendering
    function renderCount() {
        const query = findInput.value;
        let text = '', short = '';
        if (error) { text = 'Invalid regex'; short = 'Invalid'; }
        else if (query && !matches.length) { text = 'No results'; short = '0/0'; }
        else if (matches.length) {
            const n = current + 1, total = `${matches.length}${capped ? '+' : ''}`;
            text = `${n.toLocaleString()} of ${matches.length.toLocaleString()}${capped ? '+' : ''}`;
            short = `${n}/${total}`;
        }
        // The short form is shown when the editor column is narrow (see the container query in app.css).
        countEl.innerHTML = text ? `<span class="fc-long">${esc(text)}</span><span class="fc-short" aria-hidden="true">${esc(short)}</span>` : '';
        const failed = !!query && !matches.length;
        bar.classList.toggle('no-results', failed);
        findInput.setAttribute('aria-invalid', failed ? 'true' : 'false');
        countEl.title = error ? 'The regular expression isn\'t valid' : capped ? `Only the first ${MAX_MATCHES.toLocaleString()} matches are highlighted` : '';
        $(bar).find('[data-find=prev], [data-find=next]').prop('disabled', !matches.length);
        $(bar).find('[data-find=replace], [data-find=replaceAll]').prop('disabled', !matches.length || SN.editor.isReadOnly());
    }

    function syncGeometry() {
        const cs = getComputedStyle(ta);
        for (const prop of MIRRORED) inner.style[prop] = cs[prop];
        mirror.style.left = `${ta.offsetLeft + ta.clientLeft}px`;
        mirror.style.top = `${ta.offsetTop + ta.clientTop}px`;
        mirror.style.width = `${ta.clientWidth}px`;
        mirror.style.height = `${ta.clientHeight}px`;
        inner.style.width = `${ta.clientWidth}px`;
    }

    function syncScroll() {
        if (isOpen) inner.style.transform = `translate(${-ta.scrollLeft}px, ${-ta.scrollTop}px)`;
    }

    function renderHighlights() {
        if (!isOpen) return;
        syncGeometry();
        if (!matches.length) { inner.textContent = ''; return; }
        const v = searchedValue;
        const parts = [];
        let last = 0;
        for (let i = 0; i < matches.length; i++) {
            const { start, end } = matches[i];
            parts.push(esc(v.slice(last, start)), i === current ? '<mark class="current">' : '<mark>', esc(v.slice(start, end)), '</mark>');
            last = end;
        }
        // Finish the last line: the rest of a word can push the last match onto the next line.
        const nl = v.indexOf('\n', last);
        parts.push(esc(v.slice(last, nl < 0 ? v.length : nl)));
        inner.innerHTML = parts.join('');
        syncScroll();
    }

    function queueRender() {
        if (renderQueued || !isOpen) return;
        renderQueued = true;
        requestAnimationFrame(() => { renderQueued = false; renderHighlights(); });
    }

    function setCurrent(i) {
        const marks = inner.getElementsByTagName('mark');
        if (marks[current]) marks[current].classList.remove('current');
        current = i;
        if (marks[current]) marks[current].classList.add('current');
        renderCount();
    }

    const isSelected = (match) => !!match && ta.selectionStart === match.start && ta.selectionEnd === match.end;

    /** Selects the current match in the textarea and scrolls it into view (centred if it was off screen). */
    function reveal() {
        const match = matches[current];
        if (!match) return;
        ta.setSelectionRange(match.start, match.end);
        const mark = inner.getElementsByTagName('mark')[current];
        if (!mark) return;
        const lineHeight = parseFloat(getComputedStyle(ta).lineHeight) || 24;
        const top = mark.offsetTop;
        const height = mark.offsetHeight || lineHeight;
        const view = ta.clientHeight;
        const margin = Math.min(view / 4, lineHeight * 2);
        if (top < ta.scrollTop + margin || top + height > ta.scrollTop + view - margin) {
            ta.scrollTop = Math.max(0, top - (view - height) / 2);
        }
        syncScroll();
    }

    // ------------------------------------------------------------------ Navigation and replacing
    function step(dir) {
        ensureFresh();
        if (!matches.length) return;
        let i;
        if (isSelected(matches[current])) {
            i = current + dir;
        } else {
            // Start from wherever the cursor is now: the next match after it, or the one before it.
            anchor = ta.selectionStart;
            const after = indexAtOrAfter(anchor);
            i = dir > 0 ? after : (matches[after].start >= anchor ? after - 1 : matches.length - 1);
        }
        i = (i + matches.length) % matches.length;
        anchor = matches[i].start;
        setCurrent(i);
        reveal();
    }

    function canReplace() {
        return isOpen && showReplace && !SN.editor.isReadOnly() && !!SN.editor.currentId();
    }

    /** Replaces the selected match and moves to the next one. If no match is selected yet, selects one first. */
    function replaceOne() {
        if (!canReplace()) return;
        ensureFresh();
        const match = matches[current];
        if (!match) return;
        if (!isSelected(match)) { step(1); return; }
        const text = expand(replaceInput.value, match, searchedValue);
        const scroll = ta.scrollTop;
        suppressChange = true;
        try {
            SN.editor.replaceRange(match.start, match.end, text, match.start, match.start + text.length, { focus: false });
        } finally {
            suppressChange = false;
        }
        ta.scrollTop = scroll;
        anchor = match.start + text.length + (match.start === match.end && !text ? 1 : 0);
        refresh({ reveal: true });
    }

    function replaceAll() {
        if (!canReplace()) return;
        ensureFresh();
        const value = ta.value;
        const all = search(value, findInput.value, Infinity).list;
        if (!all.length) return;
        const template = replaceInput.value;
        const first = all[0].start;
        const lastEnd = all[all.length - 1].end;
        const parts = [];
        let pos = first;
        for (const match of all) {
            parts.push(value.slice(pos, match.start), expand(template, match, value));
            pos = match.end;
        }
        const text = parts.join('');
        if (text === value.slice(first, lastEnd)) return;
        const scroll = ta.scrollTop;
        suppressChange = true;
        try {
            SN.editor.replaceRange(first, lastEnd, text, first, first, { focus: false });
        } finally {
            suppressChange = false;
        }
        ta.scrollTop = scroll;
        anchor = first;
        refresh();
        ui.toast(`Replaced ${all.length.toLocaleString()} match${all.length === 1 ? '' : 'es'}`, { type: 'success', timeout: 2500 });
    }

    // ------------------------------------------------------------------ Open / close
    function updateReplaceUi() {
        const readOnly = SN.editor.isReadOnly();
        if (readOnly) showReplace = false;
        replaceRow.hidden = !showReplace;
        toggleBtn.disabled = readOnly;
        toggleBtn.setAttribute('aria-expanded', String(showReplace));
        const label = showReplace ? 'Hide replace' : 'Show replace';
        toggleBtn.setAttribute('aria-label', label);
        toggleBtn.title = showReplace ? label : `${label} (${ui.formatShortcut(SN.find.REPLACE_KEYS)})`;
        toggleBtn.firstElementChild.className = `bi ${showReplace ? 'bi-chevron-down' : 'bi-chevron-right'}`;
        bar.classList.toggle('with-replace', showReplace);
    }

    /**
     * Opens the find bar (with the replace row if opts.replace). A single-line selection in the editor
     * becomes the search text.
     */
    function open(o) {
        o = o || {};
        if (!SN.editor.currentId()) return false;
        if (SN.editor.mode() === 'preview') SN.editor.setMode('split'); // becomes 'edit' on small screens
        const fromBar = bar.contains(document.activeElement);
        if (!fromBar) {
            if (document.activeElement === ta) {
                const selected = ta.value.slice(ta.selectionStart, ta.selectionEnd);
                if (selected && !selected.includes('\n') && selected.length <= 200) {
                    findInput.value = opts.regex ? escapeRegex(selected) : selected;
                }
            }
            anchor = ta.selectionStart;
        }
        if (o.replace) showReplace = true;
        else if (!isOpen) showReplace = false;
        const wasOpen = isOpen;
        isOpen = true;
        bar.hidden = false;
        mirror.hidden = false;
        updateReplaceUi();
        if (!wasOpen || !fromBar) refresh();
        const target = showReplace && o.replace && findInput.value ? replaceInput : findInput;
        target.focus();
        target.select();
        return true;
    }

    function close(o) {
        if (!isOpen) return;
        isOpen = false;
        refreshSoon.cancel();
        bar.hidden = true;
        mirror.hidden = true;
        inner.textContent = '';
        inner.style.transform = '';
        matches = [];
        current = -1;
        searchedValue = null;
        // Back to the editor with the current match still selected.
        if (!o || o.focus !== false) SN.editor.focus('content');
    }

    function toggleOption(name) {
        opts[name] = !opts[name];
        $(bar).find(`[data-find-opt=${name}]`).attr('aria-pressed', String(opts[name])).toggleClass('active', opts[name]);
        refresh({ reveal: true });
    }

    // ------------------------------------------------------------------ Events
    function bind() {
        const editorEl = document.getElementById('editor');

        // Ctrl+F / Ctrl+H anywhere in the editor except the rendered preview (the browser's own find covers that).
        editorEl.addEventListener('keydown', (e) => {
            if (e.defaultPrevented || e.isComposing || e.keyCode === 229) return;
            if (!SN.editor.currentId() || SN.editor.mode() === 'preview') return;
            if (e.target.closest && e.target.closest('#previewScroll')) return;
            const mod = e.ctrlKey || e.metaKey;
            const altGr = e.getModifierState && e.getModifierState('AltGraph');
            const k = (e.key || '').toLowerCase();
            if (mod && !e.altKey && !e.shiftKey && k === 'f') { e.preventDefault(); open(); return; }
            // Ctrl+H, plus Cmd+Option+F because Cmd+H hides the app on a Mac.
            if (mod && !e.shiftKey && ((!e.altKey && k === 'h') || (e.altKey && !altGr && e.code === 'KeyF'))) {
                e.preventDefault();
                open({ replace: true });
                return;
            }
            if (e.key === 'F3' && !mod && !e.altKey && isOpen && findInput.value) { e.preventDefault(); step(e.shiftKey ? -1 : 1); }
        });

        $(bar).on('keydown', (e) => {
            if (e.isComposing || e.keyCode === 229) return;
            const mod = e.ctrlKey || e.metaKey;
            if (e.key === 'Escape') { e.preventDefault(); close(); return; }
            if (e.key === 'Enter' && mod && e.altKey) { e.preventDefault(); replaceAll(); return; }
            const optionMod = ui.isMac ? e.metaKey && e.altKey && !e.ctrlKey : e.altKey && !e.ctrlKey && !e.metaKey;
            if (optionMod && !e.shiftKey && OPTION_KEYS[e.code]) { e.preventDefault(); toggleOption(OPTION_KEYS[e.code]); }
        });

        $(findInput).on('input', () => refresh({ reveal: true })).on('keydown', (e) => {
            if (e.key === 'Enter' && !e.ctrlKey && !e.metaKey && !e.altKey && !e.isComposing) { e.preventDefault(); step(e.shiftKey ? -1 : 1); }
        });
        $(replaceInput).on('keydown', (e) => {
            if (e.key === 'Enter' && !e.ctrlKey && !e.metaKey && !e.altKey && !e.shiftKey && !e.isComposing) { e.preventDefault(); replaceOne(); }
        });

        // Buttons don't take focus, so Enter keeps working in whichever box you were typing in.
        $(bar).on('mousedown', '.fo, .fb, .find-action', (e) => e.preventDefault())
            .on('click', '[data-find-opt]', function () { toggleOption(this.dataset.findOpt); })
            .on('click', '[data-find]', function () {
                switch (this.dataset.find) {
                    case 'next': return step(1);
                    case 'prev': return step(-1);
                    case 'replace': return replaceOne();
                    case 'replaceAll': return replaceAll();
                    case 'close': return close();
                    default: return undefined;
                }
            });
        $(toggleBtn).on('click', () => {
            showReplace = !showReplace;
            updateReplaceUi();
            renderCount();
            (showReplace ? replaceInput : findInput).focus();
        });

        ta.addEventListener('scroll', syncScroll, { passive: true });
        new ResizeObserver(() => queueRender()).observe(ta);
        store.on('prefs', () => queueRender()); // font and size change how lines wrap

        SN.editor.onEvent((type) => {
            if (!isOpen) return;
            switch (type) {
                case 'change':
                    if (suppressChange) return;
                    if (ta.value.length < INSTANT_LENGTH) { anchor = ta.selectionStart; refresh(); } else refreshSoon();
                    return;
                case 'note': anchor = 0; refresh(); return;
                case 'close': close({ focus: false }); return;
                case 'mode': if (SN.editor.mode() === 'preview') close({ focus: false }); else queueRender(); return;
                case 'readonly': updateReplaceUi(); renderCount(); return;
                default: return;
            }
        });
    }

    function init() {
        ta = SN.editor.textarea();
        bar = document.getElementById('findBar');
        findInput = document.getElementById('findInput');
        replaceInput = document.getElementById('replaceInput');
        replaceRow = document.getElementById('findReplaceRow');
        toggleBtn = document.getElementById('findToggleReplace');
        countEl = document.getElementById('findCount');
        mirror = document.getElementById('findHighlights');
        inner = mirror.firstElementChild;
        mirror.hidden = true;
        $(bar).find('[data-find-opt]').each(function () {
            const key = Object.keys(OPTION_KEYS).find((code) => OPTION_KEYS[code] === this.dataset.findOpt).slice(3);
            this.title = `${this.getAttribute('aria-label')} (${ui.formatShortcut(SN.find.OPTION_MOD + key)})`;
        });
        $(bar).find('[data-find=replaceAll]').attr('title', `Replace all (${ui.formatShortcut('Ctrl+Alt+Enter')})`);
        bind();
    }

    SN.find = {
        init, open, close,
        isOpen: () => isOpen,
        next: () => step(1),
        previous: () => step(-1),
        /** Cmd+H hides the app on a Mac, so Macs use Cmd+Option+F (shown as ⌘⌥F). */
        REPLACE_KEYS: ui.isMac ? 'Ctrl+Alt+F' : 'Ctrl+H',
        /** Modifiers for the match case / whole word / regex toggles: Alt+C, or Cmd+Option+C on a Mac. */
        OPTION_MOD: ui.isMac ? 'Ctrl+Alt+' : 'Alt+',
    };
})(jQuery);
