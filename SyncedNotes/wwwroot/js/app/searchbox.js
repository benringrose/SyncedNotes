/* SyncedNotes – the search box above the note list, and the recent searches it offers. */
(function (root) {
    'use strict';
    const SN = (root.SN = root.SN || {});

    // ------------------------------------------------------------------ Recent searches
    // Kept on this device only, in IndexedDB, so they're removed with everything else on sign-out.

    const RECENT_KEY = 'recentSearches';
    const RECENT_MAX = 8;
    let recentList = [];
    let recentWrites = Promise.resolve();

    const cleanSearch = (q) => String(q || '').trim().replace(/\s+/g, ' ').slice(0, 200);
    const validList = (v) => (Array.isArray(v) ? v.filter((s) => typeof s === 'string' && s).slice(0, RECENT_MAX) : null);

    /** Applies a change in memory straight away, then to the stored list, which another tab may have changed. */
    function updateRecent(change) {
        recentList = change(recentList).slice(0, RECENT_MAX);
        const write = async () => {
            let stored = null;
            try { stored = validList(await SN.db.getMeta(RECENT_KEY)); } catch { /* use the list in memory */ }
            recentList = change(stored || recentList).slice(0, RECENT_MAX);
            await SN.db.setMeta(RECENT_KEY, recentList);
        };
        recentWrites = recentWrites.then(write, write).catch(() => { /* storage unavailable: memory only */ });
        return recentWrites;
    }

    const recent = {
        list: () => recentList.slice(),

        /** Reads the stored list (another tab may have added to it). */
        async load() {
            await recentWrites;
            try { recentList = validList(await SN.db.getMeta(RECENT_KEY)) || []; } catch { /* keep the list in memory */ }
            return recent.list();
        },

        /** Puts a search at the top of the list. */
        add(q) {
            const text = cleanSearch(q);
            if (!text) return recentWrites;
            const key = text.toLowerCase();
            return updateRecent((list) => [text, ...list.filter((s) => s.toLowerCase() !== key)]);
        },

        remove(q) { return updateRecent((list) => list.filter((s) => s !== q)); },
        clear() { return updateRecent(() => []); },
    };

    // ------------------------------------------------------------------ Search box
    // The box filters the note list as you type. While it's focused and empty, it lists recent searches below it
    // (a combobox): arrow keys choose one, Enter runs it, Delete forgets it.

    let box = null;

    /** Sets up the search box; call once the app's markup is on the page. */
    function init() {
        const $ = root.jQuery;
        const { store, util } = SN;
        const esc = util.escapeHtml;
        const input = document.getElementById('searchInput');
        const $panel = $('#recentSearches');
        const $list = $('#recentSearchList');
        let shown = [];
        let active = -1;

        const setSearchSoon = util.debounce((q) => store.setSearch(q), 120);
        const isOpen = () => !$panel.prop('hidden');

        function renderRecent() {
            shown = recent.list();
            active = -1;
            input.removeAttribute('aria-activedescendant');
            $list.html(shown.map((q, i) => `<li class="recent-item" role="option" id="recentSearch-${i}" data-index="${i}" aria-selected="false">
                <i class="bi bi-clock-history" aria-hidden="true"></i><span class="recent-text">${esc(q)}</span>
                <button type="button" class="btn btn-icon btn-sm recent-remove" data-remove="${i}" tabindex="-1" title="Remove (Delete)" aria-hidden="true"><i class="bi bi-x-lg"></i></button>
            </li>`).join(''));
        }

        function close() {
            if (!isOpen()) return;
            $panel.prop('hidden', true);
            input.setAttribute('aria-expanded', 'false');
            input.removeAttribute('aria-activedescendant');
            active = -1;
        }

        function open() {
            const wanted = document.activeElement === input && !input.value && recent.list().length && !(SN.lock && SN.lock.isLocked());
            if (!wanted) { close(); return; }
            renderRecent();
            $panel.prop('hidden', false);
            input.setAttribute('aria-expanded', 'true');
        }

        function setActive(i) {
            if (!shown.length) return;
            active = (i + shown.length) % shown.length;
            const $items = $list.children('.recent-item').removeClass('active').attr('aria-selected', 'false');
            const el = $items.eq(active).addClass('active').attr('aria-selected', 'true')[0];
            if (el) el.scrollIntoView({ block: 'nearest' });
            input.setAttribute('aria-activedescendant', `recentSearch-${active}`);
        }

        function run(q) {
            close();
            setSearchSoon.cancel();
            input.value = q;
            store.setSearch(q);
            recent.add(q);
            input.focus();
        }

        function forget(i) {
            const q = shown[i];
            if (q === undefined) return;
            recent.remove(q);
            const keep = active;
            open();
            if (keep >= 0 && shown.length) setActive(Math.min(keep, shown.length - 1));
        }

        $(input).attr({ role: 'combobox', 'aria-autocomplete': 'list', 'aria-controls': 'recentSearchList', 'aria-expanded': 'false' })
            .on('focus', () => {
                open();
                const before = JSON.stringify(recent.list());
                recent.load().then((list) => { if (JSON.stringify(list) !== before) open(); });
            })
            .on('blur', close)
            .on('input', function () {
                setSearchSoon(this.value);
                if (this.value) close(); else open();
            })
            .on('keydown', function (e) {
                if (isOpen()) {
                    switch (e.key) {
                        case 'ArrowDown': e.preventDefault(); setActive(active + 1); return;
                        case 'ArrowUp': e.preventDefault(); setActive(active < 0 ? shown.length - 1 : active - 1); return;
                        case 'Enter': if (active >= 0) { e.preventDefault(); run(shown[active]); return; } break;
                        case 'Delete': if (active >= 0) { e.preventDefault(); forget(active); return; } break;
                        case 'Escape': e.preventDefault(); close(); return;
                        default: break;
                    }
                }
                if (e.key === 'Escape') {
                    setSearchSoon.cancel();
                    this.value = '';
                    store.setSearch('');
                    this.blur();
                } else if (e.key === 'ArrowDown' || e.key === 'Enter') {
                    e.preventDefault();
                    setSearchSoon.flush();
                    if (cleanSearch(this.value)) recent.add(this.value);
                    SN.list.focusSelected();
                }
            });

        // Keep the focus in the box while the list is used with the mouse (or by touch).
        $panel.on('mousedown', (e) => e.preventDefault())
            .on('mousemove', '.recent-item', function () {
                const i = Number(this.dataset.index);
                if (i !== active) setActive(i);
            })
            .on('click', '[data-remove]', function (e) {
                e.stopPropagation();
                forget(Number(this.dataset.remove));
            })
            .on('click', '.recent-item', function () { run(shown[Number(this.dataset.index)]); })
            .on('click', '[data-recent-clear]', () => { recent.clear(); close(); });

        recent.load();
        box = {
            cancel() { setSearchSoon.cancel(); },
            /** Sets the text without waiting for a search that's still pending from typing. */
            set(q) {
                setSearchSoon.cancel();
                close();
                input.value = q;
                store.setSearch(q);
            },
        };
    }

    /** Fills in the search box and searches, for links such as /?q=…, and remembers the search. */
    function searchFor(q) {
        if (box) box.set(q); else SN.store.setSearch(q);
        recent.add(q);
    }

    /** Empties the search box and shows every note in the view again. */
    function reset() {
        if (box) box.set(''); else SN.store.setSearch('');
    }

    /** Drops a search that's still waiting for typing to pause, before the box's text is changed some other way. */
    function cancel() {
        if (box) box.cancel();
    }

    SN.searchBox = { recent, init, searchFor, reset, cancel };
})(typeof self !== 'undefined' ? self : this);
