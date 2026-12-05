/* SyncedNotes – typewriter scrolling: the line you're writing on stays in the middle of the editor and the text
 * moves up past it, so your eyes stay in one place. It follows typing and keyboard caret moves, not clicks (the text
 * you click stays under the pointer until you type). On in focus mode by default; Settings → Editor has the choice.
 * A textarea can't say where it draws its caret, so a hidden mirror with the textarea's font, padding and width
 * lays out the text up to the caret, and the caret's line is at the same height in both. */
(function ($) {
    'use strict';
    const { store, ui } = SN;

    const SETTINGS = ['off', 'focus', 'always'];
    /** Jumps of more than this many lines (typing after clicking far away, Ctrl+End) glide instead, for GLIDE_MS. */
    const SMOOTH_LINES = 3;
    const GLIDE_MS = 180;
    /** Moving the caret with these keys recentres the line, as typing does. */
    const NAV_KEYS = new Set(['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'PageUp', 'PageDown', 'Home', 'End']);
    const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)');

    /** Text above the caret's paragraph is laid out in pieces of about this many characters (see prefixHeight). */
    const PIECE_LENGTH = 16384;
    /** Zero width, and no line break is allowed either side of it. */
    const WORD_JOINER = '\u2060';

    let ta, bodyEl, mirror, prefixEl, before, markerText, marker;
    let active = false;
    let queued = false;
    let glide = 0; // requestAnimationFrame id of a glide in progress
    /**
     * Known heights of the text up to the start of a paragraph, [{ end, height }] sorted by end. They hold for
     * knownText laid out with knownLayout, and stay true while the text before each end is unchanged.
     */
    let known = [];
    let knownText = '';
    let knownLayout = '';

    /** 'off', 'focus' (only in focus mode, the default) or 'always'. */
    function setting() {
        const v = store.state.prefs.typewriter;
        return SETTINGS.includes(v) ? v : 'focus';
    }

    function update() {
        const next = setting() === 'always' || (setting() === 'focus' && SN.app.isFocusMode());
        if (next === active) return;
        active = next;
        bodyEl.classList.toggle('typewriter', active);
        if (active) schedule();
        else { stopGlide(); ta.style.removeProperty('--typewriter-room'); }
    }

    function schedule() {
        if (!active || queued) return;
        queued = true;
        requestAnimationFrame(() => { queued = false; recentre(); });
    }

    // ------------------------------------------------------------------ Measuring
    /** How many characters a and b have in common at the start, up to limit. */
    function commonLength(a, b, limit) {
        const n = Math.min(limit, a.length, b.length);
        if (a === b) return n;
        let i = 0;
        while (i + 4096 <= n && a.slice(i, i + 4096) === b.slice(i, i + 4096)) i += 4096; // compared natively
        while (i < n && a.charCodeAt(i) === b.charCodeAt(i)) i++;
        return i;
    }

    /**
     * Height of the text before lineStart, the start of a paragraph. Each paragraph wraps on its own, so text that
     * ends in a line break is exactly as tall as its lines, and heights of consecutive pieces add up. Only the text
     * after the nearest known height is laid out, in pieces that each leave a known height behind: typing in a
     * paragraph lays out nothing above it, and moving to another paragraph lays out at most one piece.
     */
    function prefixHeight(v, lineStart, layout) {
        if (layout !== knownLayout || known.length > 10000) { known = []; knownLayout = layout; }
        const last = known.length ? known[known.length - 1].end : 0;
        const same = commonLength(v, knownText, Math.max(lineStart, last));
        while (known.length && known[known.length - 1].end > same) known.pop(); // the text before them changed
        knownText = v;

        let i = known.length - 1;
        while (i >= 0 && known[i].end > lineStart) i--;
        let end = i >= 0 ? known[i].end : 0;
        let height = i >= 0 ? known[i].height : 0;
        if (end === lineStart) return height;

        const ends = [];
        while (end < lineStart) {
            const nl = lineStart - end > PIECE_LENGTH ? v.indexOf('\n', end + PIECE_LENGTH - 1) : -1;
            const next = nl >= 0 && nl < lineStart ? nl + 1 : lineStart;
            const piece = document.createElement('div');
            piece.textContent = v.slice(end, next);
            prefixEl.append(piece);
            ends.push(next);
            end = next;
        }
        const added = ends.map((e, k) => ({ end: e, height: (height += prefixEl.children[k].getBoundingClientRect().height) }));
        prefixEl.replaceChildren();
        known.splice(i + 1, 0, ...added);
        return height;
    }

    /** The vertical centre of the caret's line, in the textarea's scroll coordinates (or null if unknown). */
    function caretCentre(cs) {
        for (const prop of ui.TEXT_LAYOUT_PROPS) mirror.style[prop] = cs[prop];
        mirror.style.width = `${ta.clientWidth}px`;
        const layout = ui.TEXT_LAYOUT_PROPS.map((p) => cs[p]).join('|') + '|' + ta.clientWidth;

        const v = ta.value;
        const pos = ta.selectionDirection === 'backward' ? ta.selectionStart : ta.selectionEnd;
        const lineStart = v.lastIndexOf('\n', pos - 1) + 1;
        const nl = v.indexOf('\n', pos);
        prefixEl.style.height = `${prefixHeight(v, lineStart, layout)}px`;

        // The rest of the line keeps a half-typed word wrapping as it does in the textarea, and the word joiner
        // gives an empty line something to measure.
        before.nodeValue = v.slice(lineStart, pos);
        markerText.nodeValue = v.slice(pos, nl < 0 ? v.length : nl) + WORD_JOINER;
        const line = marker.getClientRects()[0];
        const centre = line ? (line.top + line.bottom) / 2 - mirror.getBoundingClientRect().top : null;
        before.nodeValue = '';
        markerText.nodeValue = '';
        return centre;
    }

    /**
     * Where the caret's line goes: the middle of the part of the textarea that's on screen, so an on-screen
     * keyboard doesn't cover it. Also returns the room needed under it to bring the last line up that far.
     */
    function target(lineHeight) {
        const top = ta.getBoundingClientRect().top + ta.clientTop;
        const bottom = top + ta.clientHeight;
        let from = top, to = bottom;
        const vv = window.visualViewport;
        if (vv) {
            const visibleFrom = Math.max(top, vv.offsetTop), visibleTo = Math.min(bottom, vv.offsetTop + vv.height);
            if (visibleTo - visibleFrom >= lineHeight * 3) { from = visibleFrom; to = visibleTo; }
        }
        const middle = (from + to) / 2;
        return { offset: middle - top, room: bottom - middle };
    }

    function recentre() {
        if (!active || document.activeElement !== ta || !ta.clientHeight || !SN.editor.currentId()) return;
        const cs = getComputedStyle(ta);
        const lineHeight = parseFloat(cs.lineHeight) || 24;
        const centre = caretCentre(cs);
        if (centre === null) return;
        const t = target(lineHeight);
        ta.style.setProperty('--typewriter-room', `${Math.ceil(t.room + lineHeight)}px`);
        const top = Math.max(0, Math.round(centre - t.offset));
        const distance = Math.abs(top - ta.scrollTop);
        if (distance < 1) { stopGlide(); return; }
        if (distance > lineHeight * SMOOTH_LINES && !reducedMotion.matches) glideTo(top);
        else { stopGlide(); ta.scrollTop = top; }
    }

    function stopGlide() {
        if (glide) cancelAnimationFrame(glide);
        glide = 0;
    }

    /**
     * Eases the textarea to scrollTop. Not scrollTo({ behavior: 'smooth' }): Chromium drops that animation when
     * typing scrolls the textarea at the same time, and then ignores another request for the same position.
     */
    function glideTo(top) {
        stopGlide();
        const from = ta.scrollTop;
        const start = performance.now();
        const step = (now) => {
            const p = Math.min(1, (now - start) / GLIDE_MS);
            ta.scrollTop = from + (top - from) * (1 - (1 - p) ** 3);
            glide = p < 1 ? requestAnimationFrame(step) : 0;
        };
        glide = requestAnimationFrame(step);
    }

    // ------------------------------------------------------------------ Turning it on and off
    /** Turns typewriter scrolling off if it's on; otherwise on, for focus mode only if that's where you are. */
    function toggle() {
        const next = active ? 'off' : SN.app.isFocusMode() ? 'focus' : 'always';
        store.setPrefs({ typewriter: next });
        const messages = { off: 'Typewriter scrolling is off', focus: 'Typewriter scrolling is on in focus mode', always: 'Typewriter scrolling is on' };
        ui.toast(messages[next], { timeout: 2500 });
    }

    function bind() {
        // Typing, formatting, undo and redo, and switching between edit and split view.
        SN.editor.onEvent((type) => { if (type === 'change' || type === 'mode') schedule(); });
        ta.addEventListener('keydown', (e) => { if (NAV_KEYS.has(e.key)) schedule(); });
        // Scrolling by hand (wheel, touch, dragging the scroll bar) wins over a glide.
        for (const type of ['wheel', 'touchstart', 'pointerdown']) ta.addEventListener(type, stopGlide, { passive: true });
        new ResizeObserver(() => schedule()).observe(ta);
        if (window.visualViewport) window.visualViewport.addEventListener('resize', () => schedule());
        store.on('prefs', () => { update(); schedule(); });
        $(document).on('sn:focusmode', () => update());
    }

    function init() {
        ta = SN.editor.textarea();
        bodyEl = document.getElementById('editorBody');
        const host = document.createElement('div');
        host.className = 'typewriter-measure';
        host.setAttribute('aria-hidden', 'true');
        mirror = document.createElement('div');
        mirror.className = 'typewriter-mirror';
        prefixEl = document.createElement('div');
        const paragraph = document.createElement('div');
        before = document.createTextNode('');
        marker = document.createElement('span');
        markerText = document.createTextNode('');
        marker.append(markerText);
        paragraph.append(before, marker);
        mirror.append(prefixEl, paragraph);
        host.append(mirror);
        document.body.append(host);
        bind();
        update();
    }

    SN.typewriter = { init, toggle, setting, isActive: () => active };
})(jQuery);
