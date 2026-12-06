/* SyncedNotes – the onboarding tour: a short, skippable walk-through of binders, search, the command palette
 * and offline mode, ending with a few more things to try (slash commands, reminders, sharing and export).
 *
 * New accounts are seeded with the synced preference tour: "pending" (see SeedService), so the tour starts once,
 * on whichever device the account is used first, and finishing or closing it sets tour: "done" for every device.
 * "Take the tour" in the account menu and the command palette replays it at any time.
 *
 * The tour dims the app and highlights one element at a time. The highlighted element stays usable (you can
 * click a binder, type in the search box or click the sync status), and the tour steps aside whenever a dialog,
 * the mobile menu or a dropdown from the highlighted element opens. */
(function ($) {
    'use strict';
    const { util, store, ui, db } = SN;
    const esc = util.escapeHtml;

    const AUTO_START_DELAY = 700;
    const MARGIN = 12; // between the card and the edge of the window
    const GAP = 14; // between the card and the highlighted element
    const PAD = 6; // around the highlighted element

    const media = (q) => window.matchMedia(q).matches;
    /** Below this width the sidebar is an off-canvas menu behind the menu button. */
    const narrow = () => media('(max-width: 991.98px)');
    const phone = () => media('(max-width: 575.98px)');
    const touchOnly = () => media('(hover: none) and (pointer: coarse)');
    const kbd = (keys) => keys.split('+').map((k) => `<kbd>${esc(ui.formatShortcut(k))}</kbd>`).join(' ');
    const menuButton = () => document.querySelector('#listPane [data-bs-toggle="offcanvas"][data-bs-target="#sidebar"]');
    const openMenu = () => bootstrap.Offcanvas.getOrCreateInstance(document.getElementById('sidebar')).show();
    const overlayOpen = () => !!document.querySelector('.modal.show, .offcanvas.show, .offcanvas.showing');
    const isLocked = () => !!(SN.lock && SN.lock.isLocked());

    // ------------------------------------------------------------------ Steps
    // target: the element to highlight (none, or not visible: the card is centred).
    // tryIt: an optional button in the card. When it opens a dialog or the menu (`opens`, the element's id),
    // closing that again moves the tour on to the next step.
    const STEPS = [
        {
            id: 'welcome',
            hero: true,
            title: () => 'Welcome to SyncedNotes',
            body: () => `<p>Here's a quick look at four things that help you get the most out of your notes:
                <strong>binders</strong>, <strong>search</strong>, the <strong>command palette</strong> and <strong>offline mode</strong>.</p>
                <p class="tour-muted">It takes about a minute.</p>`,
            back: { label: 'Not now', action: 'skip' },
            next: 'Start the tour',
        },
        {
            id: 'binders',
            counted: true,
            title: () => 'Organise notes in binders',
            target: () => (narrow() ? menuButton() : $('#navBinders').closest('.nav-section')[0]),
            placement: () => (narrow() ? 'bottom' : 'right'),
            body: () => (narrow()
                ? `<p>Binders group your notes by area, like Work or Home. You'll find them in the menu, along with your tags, pinned notes and archive.</p>
                   <p class="tour-muted">To file a note, tap the binder button at the top of the note.</p>`
                : `<p>Binders group your notes by area, like Work or Home. Drag a note onto a binder to file it, or select
                   <i class="bi bi-plus-lg" role="img" aria-label="New binder"></i> to create your own with a colour and icon.</p>
                   <p class="tour-muted">Right-click a binder to rename, recolour or delete it.</p>`),
            tryIt: () => (narrow() ? { label: 'Open the menu', icon: 'bi-list', opens: 'sidebar', run: openMenu } : null),
        },
        {
            id: 'search',
            counted: true,
            title: () => 'Find any note',
            target: () => document.querySelector('#listPane .search-box'),
            placement: () => 'right',
            body: () => `<p>Search looks through titles, text and tags as you type, and forgives typos. Add filters to narrow it down:</p>
                <dl class="tour-filters">
                    <dt><code>"exact words"</code></dt><dd>A phrase, word for word</dd>
                    <dt><code>binder:Work</code></dt><dd>Notes in a binder</dd>
                    <dt><code>is:pinned</code></dt><dd>Pinned notes (or <code>has:image</code>)</dd>
                    <dt><code>updated:7d</code></dt><dd>Edited in the last week</dd>
                </dl>
                <p class="tour-muted">${touchOnly()
                ? 'Tap <i class="bi bi-funnel" role="img" aria-label="Search filters"></i> in the search box for every filter.'
                : `Select <i class="bi bi-funnel" role="img" aria-label="Search filters"></i> for every filter, or press ${kbd('/')} to jump to the search box.`}</p>`,
        },
        {
            id: 'palette',
            counted: true,
            title: () => 'Meet the command palette',
            body: () => `<p>${touchOnly()
                ? `Find a note or run any command from one search box. With a keyboard, open it with ${kbd('Ctrl+K')}.`
                : `Press ${kbd('Ctrl+K')} anywhere to find a note or run any command without leaving the keyboard.`}
                Start with a symbol to narrow it down:</p>
                <ul class="tour-keys">
                    <li><kbd>&gt;</kbd><span>Commands, like <em>Remind me</em>, <em>Export as PDF</em> or <em>Dark theme</em></span></li>
                    <li><kbd>#</kbd><span>Tags</span></li>
                    <li><kbd>@</kbd><span>Binders, or move the open note into one</span></li>
                </ul>`,
            tryIt: () => ({ label: 'Try it now', icon: 'bi-command', opens: 'paletteModal', run: () => SN.commands.palette.open('') }),
        },
        {
            id: 'offline',
            counted: true,
            title: () => 'Keep writing offline',
            target: () => (narrow() ? menuButton() : document.getElementById('syncStatus')),
            placement: () => (narrow() ? 'bottom' : 'right'),
            body: () => `<p>Notes, images and files are saved on this device first, so SyncedNotes works without a connection.
                Changes sync when you're back online, and nothing is lost if two devices edit the same note.</p>
                <ul class="tour-legend">
                    <li><i class="bi bi-cloud-check is-synced" aria-hidden="true"></i><span><strong>Synced</strong>: up to date on all your devices</span></li>
                    <li><i class="bi bi-cloud-arrow-up is-waiting" aria-hidden="true"></i><span><strong>3 to sync</strong>: saved here, waiting to upload</span></li>
                    <li><i class="bi bi-cloud-slash is-waiting" aria-hidden="true"></i><span><strong>Offline</strong>: keep writing, it all syncs later</span></li>
                </ul>
                <p class="tour-muted">${narrow()
                ? 'You\'ll find the sync status at the bottom of the menu.'
                : `Click the status, or press ${kbd('Ctrl+S')}, to sync straight away.`}</p>`,
            tryIt: () => (narrow() ? { label: 'Open the menu', icon: 'bi-list', opens: 'sidebar', run: openMenu } : null),
        },
        {
            id: 'done',
            hero: true,
            title: () => 'You\'re all set',
            body: () => `<p>A few more things to try in a note:</p>
                <ul class="tour-legend">
                    <li><i class="bi bi-slash-square" aria-hidden="true"></i><span>Type <kbd>/</kbd> to insert a table, code block, checklist or date</span></li>
                    <li><i class="bi bi-bell" aria-hidden="true"></i><span>Set a reminder${touchOnly() ? '' : ` (${kbd('Alt+R')})`} and get notified when it's due</span></li>
                    <li><i class="bi bi-share" aria-hidden="true"></i><span>Share a read-only link, or export it as HTML or PDF</span></li>
                </ul>
                <p>${store.findNoteByTitle('Welcome to SyncedNotes') ? 'Your pinned <strong>Welcome to SyncedNotes</strong> note has more ideas. ' : ''}To see this tour again,
                choose <strong>Take the tour</strong> from the account menu or the command palette.</p>
                ${touchOnly() ? '' : `<p class="tour-muted">Press ${kbd('?')} to see every keyboard shortcut.</p>`}
                ${SN.pwa && SN.pwa.canInstall() ? '<p class="tour-muted">Install SyncedNotes to open it in its own window, straight from your desktop or home screen.</p>' : ''}`,
            tryIt: () => (SN.pwa && SN.pwa.canInstall() ? { label: 'Install the app', icon: 'bi-download', run: () => SN.pwa.install() } : null),
            next: 'Done',
        },
    ];
    const COUNTED = STEPS.filter((s) => s.counted);

    // ------------------------------------------------------------------ State
    let active = false;
    let index = 0;
    let paused = false; // hidden while a dialog or the mobile menu is open
    let pausedBy = null; // id of the dialog or menu that paused the tour
    let target = null;
    let wasNarrow = false;
    let returnFocus = null;
    let resizeObserver = null;
    let frame = 0;
    let autoStarted = false;
    let autoTimer = null;
    let doneHere = false; // the tour was finished or closed on this device (survives a lost preference)
    let $root = null, $card = null, $spot = null, $blocker = null;

    // ------------------------------------------------------------------ DOM
    function ensureDom() {
        if ($root) return;
        $root = $(`<div class="tour" id="tour" hidden>
                <div class="tour-blocker"></div>
                <div class="tour-spotlight no-target" aria-hidden="true"></div>
                <div class="tour-card" role="dialog" aria-modal="true" aria-labelledby="tourTitle" aria-describedby="tourProgress tourBody" tabindex="-1"></div>
            </div>`).appendTo(document.body);
        $card = $root.find('.tour-card');
        $spot = $root.find('.tour-spotlight');
        $blocker = $root.find('.tour-blocker');

        $card.on('click', '[data-tour]', function () {
            const action = this.dataset.tour;
            if (action === 'next') next();
            else if (action === 'back') go(index - 1);
            else if (action === 'skip' || action === 'close') close({ skipped: index < STEPS.length - 1 });
            else if (action === 'try') tryIt();
        });
        // A click on the dimmed area does nothing but draw attention back to the card.
        $blocker.on('click', () => {
            $card.removeClass('nudge');
            void $card[0].offsetWidth; // restart the animation
            $card.addClass('nudge');
        });
    }

    function cardHtml(step) {
        const pos = COUNTED.indexOf(step);
        const extra = step.tryIt ? step.tryIt() : null;
        const back = step.back || (index > 0 ? { label: 'Back', action: 'back' } : null);
        return `<span class="tour-arrow" aria-hidden="true"></span>
            <div class="tour-inner">
                <button type="button" class="btn-close tour-close" data-tour="close" aria-label="Close the tour"></button>
                ${step.hero ? '<img class="tour-hero" src="/icons/icon.svg" alt="" width="44" height="44" />' : ''}
                <h2 class="tour-title" id="tourTitle">${esc(step.title())}</h2>
                <div class="tour-body" id="tourBody">${step.body()}</div>
                ${extra ? `<button type="button" class="btn btn-sm btn-outline-primary tour-try" data-tour="try"><i class="bi ${extra.icon}" aria-hidden="true"></i>${esc(extra.label)}</button>` : ''}
                <div class="tour-footer">
                    <div class="tour-progress" id="tourProgress">${pos < 0 ? '' : `
                        <span class="tour-dots" aria-hidden="true">${COUNTED.map((s, i) => `<span${i === pos ? ' class="on"' : ''}></span>`).join('')}</span>
                        <span class="visually-hidden">Step ${pos + 1} of ${COUNTED.length}</span>`}</div>
                    <div class="tour-buttons">
                        ${back ? `<button type="button" class="btn btn-sm btn-link" data-tour="${back.action}">${esc(back.label)}</button>` : ''}
                        <button type="button" class="btn btn-sm btn-primary" data-tour="next">${esc(step.next || 'Next')}</button>
                    </div>
                </div>
            </div>`;
    }

    // ------------------------------------------------------------------ Rendering and positioning
    function render() {
        const step = STEPS[index];
        wasNarrow = narrow();
        $card.html(cardHtml(step)).attr('data-step', step.id);
        target = step.target ? step.target() : null;
        if (target && target.isConnected) target.scrollIntoView({ block: 'nearest' });
        if (resizeObserver) {
            resizeObserver.disconnect();
            resizeObserver.observe($card[0]);
            if (target) resizeObserver.observe(target);
        }
        position();
        $card.removeClass('entering nudge');
        void $card[0].offsetWidth;
        $card.addClass('entering');
        if (!typingInTarget()) $card[0].focus({ preventScroll: true });
    }

    /** The search box (or another text field in the highlighted element) has the focus. */
    function typingInTarget(el) {
        el = el || document.activeElement;
        return !!(target && el && target.contains(el) && el.matches('input, textarea'));
    }

    /** The highlighted area in viewport coordinates, or null if there's nothing visible to highlight. */
    function targetRect() {
        if (!target || !target.isConnected) return null;
        const r = target.getBoundingClientRect();
        const vw = document.documentElement.clientWidth, vh = window.innerHeight;
        if (!r.width || !r.height || r.bottom <= 0 || r.right <= 0 || r.top >= vh || r.left >= vw) return null;
        const left = Math.max(2, r.left - PAD), top = Math.max(2, r.top - PAD);
        const right = Math.min(vw - 2, r.right + PAD), bottom = Math.min(vh - 2, r.bottom + PAD);
        return { left, top, right, bottom, width: right - left, height: bottom - top };
    }

    function position() {
        if (!active || paused) return;
        const rect = targetRect();
        if (rect) {
            $spot.removeClass('no-target').css({ left: rect.left, top: rect.top, width: rect.width, height: rect.height });
            // Everything but the highlighted area ignores clicks (clip-path also clips hit-testing).
            const { left: l, top: t, right: r, bottom: b } = rect;
            $blocker.css('clip-path', `polygon(evenodd, 0 0, 100% 0, 100% 100%, 0 100%, 0 0, ${l}px ${t}px, ${r}px ${t}px, ${r}px ${b}px, ${l}px ${b}px, ${l}px ${t}px)`);
        } else {
            $spot.addClass('no-target').css({ left: '50%', top: '50%', width: 0, height: 0 });
            $blocker.css('clip-path', '');
        }
        placeCard(rect, STEPS[index].placement ? STEPS[index].placement() : 'right');
    }

    function placeCard(rect, preferred) {
        const card = $card[0];
        const vw = document.documentElement.clientWidth, vh = window.innerHeight;
        const w = card.offsetWidth, h = card.offsetHeight;
        let placement = 'center';
        let left = (vw - w) / 2;
        let top = Math.max(MARGIN, (vh - h) / 2);
        let arrow = null;

        if (rect && phone()) {
            // Phones: a full-width card at the bottom (or the top, if the highlight is in the lower half).
            placement = 'dock';
            top = rect.top + rect.height / 2 > vh / 2 ? MARGIN : Math.max(MARGIN, vh - h - MARGIN);
        } else if (rect) {
            const order = [preferred, 'right', 'bottom', 'left', 'top'].filter((p, i, all) => all.indexOf(p) === i);
            for (const p of order) {
                const spot = fit(p, rect, w, h, vw, vh);
                if (spot) { ({ left, top, arrow } = spot); placement = p; break; }
            }
        }
        $card.attr('data-placement', placement).css({ left: Math.round(left), top: Math.round(top) });
        if (arrow !== null) {
            const size = placement === 'left' || placement === 'right' ? h : w;
            card.style.setProperty('--tour-arrow', `${Math.round(util.clamp(arrow, 18, size - 18))}px`);
        }
    }

    /** Where the card goes on one side of the highlight, or null if it doesn't fit there. */
    function fit(side, r, w, h, vw, vh) {
        const cx = r.left + r.width / 2, cy = r.top + r.height / 2;
        const clampX = (x) => Math.max(MARGIN, Math.min(x, vw - w - MARGIN));
        const clampY = (y) => Math.max(MARGIN, Math.min(y, vh - h - MARGIN));
        let left, top;
        switch (side) {
            case 'right':
                left = r.right + GAP;
                if (left + w > vw - MARGIN) return null;
                top = clampY(cy - h / 2);
                return { left, top, arrow: cy - top };
            case 'left':
                left = r.left - GAP - w;
                if (left < MARGIN) return null;
                top = clampY(cy - h / 2);
                return { left, top, arrow: cy - top };
            case 'bottom':
                top = r.bottom + GAP;
                if (top + h > vh - MARGIN) return null;
                left = clampX(cx - w / 2);
                return { left, top, arrow: cx - left };
            case 'top':
                top = r.top - GAP - h;
                if (top < MARGIN) return null;
                left = clampX(cx - w / 2);
                return { left, top, arrow: cx - left };
            default:
                return null;
        }
    }

    function schedulePosition() {
        if (frame) return;
        frame = requestAnimationFrame(() => {
            frame = 0;
            if (!active || paused) return;
            // Crossing the breakpoint changes what's highlighted (sidebar or menu button) and the wording.
            if (narrow() !== wasNarrow) render(); else position();
        });
    }

    // ------------------------------------------------------------------ Navigation
    function go(i) {
        index = util.clamp(i, 0, STEPS.length - 1);
        render();
    }

    function next() {
        if (index >= STEPS.length - 1) close({ skipped: false });
        else go(index + 1);
    }

    function tryIt() {
        const step = STEPS[index];
        const extra = step.tryIt && step.tryIt();
        if (!extra) return;
        extra.run();
        // Actions that don't open anything (such as installing) leave the card as it is: refresh it.
        if (!extra.opens) setTimeout(() => { if (active && !paused && STEPS[index] === step) render(); }, 300);
    }

    // ------------------------------------------------------------------ Dialogs and the mobile menu
    function onOverlayShow(e) {
        if (!active || paused) return;
        // Only the highlighted element can be clicked, so any dropdown that opens is one of its own.
        if (e.type === 'show' && e.namespace === 'bs.dropdown' && !(target && target.contains(e.target))) return;
        paused = true;
        pausedBy = e.target && e.target.id;
        $root.prop('hidden', true);
    }

    function onOverlayHidden() {
        if (!active || !paused) return;
        // Wait a moment: a command run from the palette may open another dialog straight away. (Locking closes
        // dialogs too: the tour comes back underneath the lock screen, which hides it until the app is unlocked.)
        setTimeout(() => {
            if (!active || !paused || overlayOpen()) return;
            const step = STEPS[index];
            const extra = step.tryIt && step.tryIt();
            const advance = !!(extra && extra.opens && extra.opens === pausedBy);
            paused = false;
            pausedBy = null;
            $root.prop('hidden', false);
            if (advance) next(); else render();
        }, 150);
    }

    // ------------------------------------------------------------------ Keyboard
    function trapFocus(e) {
        const items = $card.find('button:not(:disabled), a[href]').filter(':visible').toArray();
        if (!items.length) return;
        const first = items[0], last = items[items.length - 1];
        const current = document.activeElement;
        const inside = $card[0].contains(current) && current !== $card[0];
        if (e.shiftKey ? (!inside || current === first) : (!inside && current !== $card[0]) || current === last) {
            e.preventDefault();
            (e.shiftKey ? last : first).focus();
        }
    }

    /** While the tour is showing it owns the keyboard, apart from the palette and lock shortcuts. */
    function onKeyDown(e) {
        if (!active || paused || isLocked()) return;
        if (document.querySelector('.ctx-menu')) return; // opened from the highlighted area; it handles its own keys
        const mod = e.ctrlKey || e.metaKey;
        if (mod && !e.altKey && (e.code === 'KeyK' || e.code === 'KeyP' || (e.shiftKey && e.code === 'KeyL'))) return;
        // Typing in the highlighted search box: the keys are the box's, apart from Tab (back to the card) and shortcuts.
        if (!mod && !e.altKey && e.key !== 'Tab' && typingInTarget(e.target)) return;
        e.stopPropagation(); // keep the app's shortcuts from acting behind the tour
        const plain = !mod && !e.altKey && !e.shiftKey;
        if (e.key === 'Escape') { e.preventDefault(); close({ skipped: index < STEPS.length - 1 }); }
        else if (e.key === 'Tab') trapFocus(e);
        else if (plain && e.key === 'ArrowRight') { e.preventDefault(); next(); }
        else if (plain && e.key === 'ArrowLeft') { e.preventDefault(); if (index > 0) go(index - 1); }
        else if (plain && e.key === 'Enter' && e.target === $card[0]) { e.preventDefault(); next(); }
    }

    // ------------------------------------------------------------------ Start / close
    function bindWhileOpen() {
        $(window).on('resize.sntour orientationchange.sntour', schedulePosition);
        document.addEventListener('scroll', schedulePosition, true);
        document.addEventListener('keydown', onKeyDown, true);
        $(document).on('show.bs.modal.sntour show.bs.offcanvas.sntour show.bs.dropdown.sntour', onOverlayShow)
            .on('hidden.bs.modal.sntour hidden.bs.offcanvas.sntour hidden.bs.dropdown.sntour', onOverlayHidden);
        if (window.ResizeObserver) resizeObserver = new ResizeObserver(schedulePosition);
    }

    function unbind() {
        $(window).off('.sntour');
        $(document).off('.sntour');
        document.removeEventListener('scroll', schedulePosition, true);
        document.removeEventListener('keydown', onKeyDown, true);
        if (resizeObserver) { resizeObserver.disconnect(); resizeObserver = null; }
        cancelAnimationFrame(frame);
        frame = 0;
    }

    /** Shows the parts of the app the tour points at. */
    function prepareLayout() {
        document.body.classList.remove('focus-mode');
        if (!narrow()) document.body.classList.remove('sidebar-hidden');
    }

    function start() {
        if (isLocked()) return;
        if (active) { if (!paused) go(0); return; }
        ensureDom();
        clearTimeout(autoTimer);
        active = true;
        index = 0;
        returnFocus = document.activeElement;
        ui.closeContextMenu();
        prepareLayout();
        bindWhileOpen();
        $root.prop('hidden', false);
        if (overlayOpen()) {
            // Started from a dialog that is still closing: show the tour once it has.
            paused = true;
            pausedBy = null;
            $root.prop('hidden', true);
            return;
        }
        paused = false;
        render();
    }

    async function markDone() {
        doneHere = true;
        try { await db.setMeta('tourDone', true); } catch { /* ignore */ }
        if (store.state.prefs.tour !== 'done') await store.setPrefs({ tour: 'done' });
    }

    function close(opts) {
        if (!active) return;
        active = false;
        paused = false;
        pausedBy = null;
        target = null;
        unbind();
        $root.prop('hidden', true);
        $card.empty();
        markDone().catch(() => { /* storage failed: at worst the tour shows again next time */ });
        const focusBack = returnFocus;
        returnFocus = null;
        if (focusBack && focusBack !== document.body && focusBack.isConnected && $(focusBack).is(':visible')) focusBack.focus({ preventScroll: true });
        if (opts && opts.skipped) {
            ui.toast('You can take the tour any time from the account menu or the command palette.', { icon: 'signpost-split', timeout: 6000 });
        }
    }

    // ------------------------------------------------------------------ Starting automatically
    const blocked = () => isLocked() || overlayOpen() || ui.isTyping() || document.getElementById('app').hidden;

    function maybeAutoStart() {
        if (active || store.state.prefs.tour !== 'pending') return;
        if (doneHere) {
            // Finished on this device, but older preferences from another device won the sync: put it back.
            store.setPrefs({ tour: 'done' });
            return;
        }
        if (autoStarted || blocked()) return;
        clearTimeout(autoTimer);
        autoTimer = setTimeout(() => {
            if (active || autoStarted || doneHere || store.state.prefs.tour !== 'pending' || blocked()) return;
            autoStarted = true;
            start();
        }, AUTO_START_DELAY);
    }

    async function init() {
        try { doneHere = !!(await db.getMeta('tourDone')); } catch { /* ignore */ }
        // The preference usually arrives with the first sync; until then, check again as things change.
        store.on('prefs', maybeAutoStart);
        store.on('sync', maybeAutoStart);
        $(document).on('hidden.bs.modal hidden.bs.offcanvas', maybeAutoStart)
            .on('focusout', util.debounce(maybeAutoStart, 300));
        maybeAutoStart();
    }

    SN.tour = {
        init,
        start,
        /** Ends the tour as finished (no "you can take it later" toast). */
        finish: () => close({ skipped: false }),
        isOpen: () => active,
        step: () => (active ? STEPS[index].id : null),
    };
})(jQuery);
