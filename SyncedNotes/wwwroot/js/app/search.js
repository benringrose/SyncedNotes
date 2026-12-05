/* SyncedNotes – note search: typo-tolerant matching, recent searches, and the search box. */
(function (root) {
    'use strict';
    const SN = (root.SN = root.SN || {});

    // ------------------------------------------------------------------ Matching
    //
    // A search is split into words and a note matches when every word does; "#word" filters by tag instead.
    // A word matches exactly when it appears anywhere in the title, content or tags (a "#tag" when a tag starts with
    // it). Otherwise it can still match a word in the note that differs by a typo: a wrong, missing or extra letter,
    // or two letters swapped. Words of 4–7 letters allow one typo and longer words two; shorter words and words with
    // digits must be exact. Accents never count as typos, so "cafe" finds "café".
    //
    // Exact matches are listed first; notes that only match with typos are listed after them as close matches.

    const TOKEN_RE = /[\p{L}\p{N}]+/gu;
    const SINGLE_WORD_RE = /^[\p{L}\p{N}]+$/u;
    const DIGIT_RE = /\p{N}/u;
    const MARK_RE = /\p{M}/gu;
    const NON_ASCII_RE = /[^\x00-\x7f]/;

    const foldCache = new Map();

    /** Removes accents from lower-case text: "café" → "cafe". */
    function fold(text) {
        if (!NON_ASCII_RE.test(text)) return text;
        let folded = foldCache.get(text);
        if (folded === undefined) {
            folded = text.normalize('NFD').replace(MARK_RE, '').normalize('NFC');
            if (foldCache.size >= 50000) foldCache.clear();
            foldCache.set(text, folded);
        }
        return folded;
    }

    /** How many typos a search word may contain. */
    function typosAllowed(word) {
        if (DIGIT_RE.test(word)) return 0;
        const length = Array.from(word).length;
        return length >= 8 ? 2 : length >= 4 ? 1 : 0;
    }

    /**
     * The fewest typos (Damerau–Levenshtein edits: a wrong, missing or extra letter, or two neighbours swapped) that
     * turn the search word `a` into the note's word `b`, or into the start of `b` when that is at least as long as `a`,
     * so a word still being typed can match ("meetin" → "meetings"). Returns max + 1 once more than `max` are needed.
     */
    function editDistance(a, b, max) {
        const m = a.length;
        if (b.length < m - max) return max + 1;
        const n = Math.min(b.length, m + max);
        let before = new Array(n + 1).fill(0);
        let prev = new Array(n + 1);
        let cur = new Array(n + 1);
        for (let j = 0; j <= n; j++) prev[j] = j;
        for (let i = 1; i <= m; i++) {
            const ca = a.charCodeAt(i - 1);
            cur[0] = i;
            let rowMin = i;
            for (let j = 1; j <= n; j++) {
                const cb = b.charCodeAt(j - 1);
                let v = prev[j - 1] + (ca === cb ? 0 : 1);
                if (prev[j] + 1 < v) v = prev[j] + 1;
                if (cur[j - 1] + 1 < v) v = cur[j - 1] + 1;
                if (i > 1 && j > 1 && ca === b.charCodeAt(j - 2) && a.charCodeAt(i - 2) === cb && before[j - 2] + 1 < v) v = before[j - 2] + 1;
                cur[j] = v;
                if (v < rowMin) rowMin = v;
            }
            // Every later row is at least this row's minimum, so the answer is already known to be too large.
            if (rowMin > max) return max + 1;
            const spare = before;
            before = prev;
            prev = cur;
            cur = spare;
        }
        let best = n === b.length ? prev[n] : max + 1;
        for (let j = m; j <= n; j++) if (prev[j] < best) best = prev[j];
        return Math.min(best, max + 1);
    }

    function term(text) {
        const folded = fold(text);
        return { text, folded, typos: typosAllowed(folded), singleWord: SINGLE_WORD_RE.test(folded) };
    }

    /**
     * Parses what was typed into the search box. With { tags: false } (the command palette) "#word" is an ordinary
     * word rather than a tag filter.
     */
    function parse(q, opts) {
        const text = String(q || '');
        const tagFilters = !(opts && opts.tags === false);
        const words = [], tags = [];
        for (const part of text.toLowerCase().split(/\s+/)) {
            if (!part) continue;
            if (tagFilters && part.length > 1 && part.startsWith('#')) tags.push(term(part.slice(1)));
            else words.push(term(part));
        }
        const key = `${tagFilters ? 't' : 'w'}\u0001${words.map((w) => w.text).join(' ')}\u0001${tags.map((t) => t.text).join(' ')}`;
        return { text, words, tags, key, empty: !words.length && !tags.length };
    }

    // What the matcher keeps per note, rebuilt when the note's text changes. Tokens are only split out when a word
    // isn't found exactly, and the last result is kept so the list can ask again for the words to highlight.
    const entries = new Map();

    function makeEntry(title, content, tags) {
        const tagText = tags.join(' ').toLowerCase();
        return {
            title, content, tagText,
            hay: `${title}\n${content}`.toLowerCase() + `\n${tagText}`,
            tags: tags.map((t) => String(t).toLowerCase()),
            tokens: null, ascii: null, key: null, result: null,
        };
    }

    function entryFor(note) {
        const title = note.title || '', content = note.content || '', tags = note.tags || [];
        let e = entries.get(note.id);
        if (e && e.title === title && e.content === content && e.tagText === tags.join(' ').toLowerCase()) {
            e.content = content; // adopt the current string, so the next comparison is by reference
            return e;
        }
        e = makeEntry(title, content, tags);
        entries.set(note.id, e);
        return e;
    }

    const isAscii = (e) => (e.ascii === null ? (e.ascii = !NON_ASCII_RE.test(e.hay)) : e.ascii);

    // Every word seen in the notes gets a number, so a note's words are a list of numbers and the typos between a
    // search word and each of them fit in a flat array. That keeps searching thousands of notes quick as you type.
    const VOCABULARY_LIMIT = 250000;
    const UNKNOWN = 255;
    const vocabulary = new Map();
    const wordList = [];
    let seen = new Int32Array(4096);
    let stamp = 0;

    function forgetVocabulary() {
        vocabulary.clear();
        wordList.length = 0;
        seen = new Int32Array(4096);
        for (const e of entries.values()) e.tokens = null;
        distanceCaches.clear();
    }

    /** The note's distinct words, as numbers. */
    function tokensOf(e) {
        if (e.tokens) return e.tokens;
        const found = e.hay.match(TOKEN_RE) || [];
        // Words of edited or deleted notes stay numbered; start afresh once there are far too many.
        if (wordList.length + found.length > VOCABULARY_LIMIT) forgetVocabulary();
        const ids = [];
        stamp++;
        for (const t of found) {
            let id = vocabulary.get(t);
            if (id === undefined) {
                id = wordList.length;
                wordList.push(t);
                vocabulary.set(t, id);
                if (id >= seen.length) {
                    const grown = new Int32Array(seen.length * 2);
                    grown.set(seen);
                    seen = grown;
                }
            }
            if (seen[id] !== stamp) {
                seen[id] = stamp;
                ids.push(id);
            }
        }
        return (e.tokens = Int32Array.from(ids));
    }

    // Typos between each of the last few search words and every numbered word (UNKNOWN until needed). Each keystroke
    // changes only the last search word, and most notes share most of their words.
    const distanceCaches = new Map();

    function distancesFor(w) {
        const key = `${w.folded}\u0001${w.typos}`;
        let cache = distanceCaches.get(key);
        if (cache) {
            distanceCaches.delete(key);
        } else {
            cache = { typos: new Uint8Array(0) };
            if (distanceCaches.size >= 8) distanceCaches.delete(distanceCaches.keys().next().value);
        }
        distanceCaches.set(key, cache);
        if (cache.typos.length < wordList.length) {
            const grown = new Uint8Array(Math.max(wordList.length, cache.typos.length * 2, 1024)).fill(UNKNOWN);
            grown.set(cache.typos);
            cache.typos = grown;
        }
        return cache.typos;
    }

    function matchWord(e, w) {
        if (e.hay.includes(w.text)) return { typos: 0, terms: [w.text] };
        if (!w.singleWord) return null;
        // With no typos allowed, only a difference in accents is left to forgive.
        if (!w.typos && w.folded === w.text && isAscii(e)) return null;
        const tokens = tokensOf(e);
        const typos = distancesFor(w);
        const minLength = w.folded.length - w.typos; // folding never makes a word longer
        let best = w.typos + 1;
        const terms = [];
        for (let i = 0; i < tokens.length; i++) {
            const id = tokens[i];
            let d = typos[id];
            if (d === UNKNOWN) {
                const token = wordList[id];
                d = token.length < minLength ? w.typos + 1 : editDistance(w.folded, fold(token), w.typos);
                typos[id] = d;
            }
            if (d > w.typos) continue;
            if (d < best) best = d;
            terms.push(wordList[id]);
        }
        return terms.length ? { typos: best, terms } : null;
    }

    function matchTag(e, w) {
        if (e.tags.some((t) => t.startsWith(w.text))) return { typos: 0 };
        let best = w.typos + 1;
        for (const t of e.tags) best = Math.min(best, editDistance(w.folded, fold(t), w.typos));
        return best <= w.typos ? { typos: best } : null;
    }

    function evaluate(e, query) {
        let typos = 0;
        const terms = new Set();
        for (const w of query.tags) {
            const m = matchTag(e, w);
            if (!m) return null;
            typos += m.typos;
        }
        for (const w of query.words) {
            const m = matchWord(e, w);
            if (!m) return null;
            typos += m.typos;
            m.terms.forEach((t) => terms.add(t));
        }
        return { exact: typos === 0, typos, terms: Array.from(terms) };
    }

    const EVERYTHING = Object.freeze({ exact: true, typos: 0, terms: Object.freeze([]) });

    /**
     * How a note matches a parsed search, or null when it doesn't. `exact` is false when it only matches with typos
     * (`typos` counts them), and `terms` are the words to highlight, as they appear in the note (in lower case).
     */
    function match(note, query) {
        if (query.empty) return EVERYTHING;
        const e = entryFor(note);
        if (e.key !== query.key) {
            e.key = query.key;
            e.result = evaluate(e, query);
        }
        return e.result;
    }

    /** Like match(), for a short text such as a title. */
    function matchText(text, query) {
        return query.empty ? EVERYTHING : evaluate(makeEntry(String(text || ''), '', []), query);
    }

    /** Forgets notes that no longer exist (notes: the store's Map of id → note). */
    function prune(notes) {
        if (entries.size <= notes.size) return;
        for (const id of entries.keys()) {
            const n = notes.get(id);
            if (!n || n.deleted) entries.delete(id);
        }
    }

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
    function initBox() {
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

    SN.search = {
        parse, match, matchText, prune, editDistance, typosAllowed, fold,
        recent, init: initBox, searchFor, reset,
    };
})(typeof self !== 'undefined' ? self : this);
