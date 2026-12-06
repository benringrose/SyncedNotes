/*
 * SyncedNotes – typo-tolerant word matching, used by the search (search.js).
 *
 * A search word matches a note exactly when it appears anywhere in the title, content or tags. Otherwise it can still
 * match a word in the note that differs by a typo: a wrong, missing or extra letter, or two letters swapped. Words of
 * 4–7 letters allow one typo and longer words two; shorter words and words with digits must be exact. Accents never
 * count as typos, so "cafe" finds "café".
 */
(function (root) {
    'use strict';
    const SN = (root.SN = root.SN || {});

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

    /**
     * A lower-case search word, ready to match. An exact one (such as a quoted phrase) only matches as typed: no
     * typos, and accents count.
     */
    function word(text, exact) {
        if (exact) return { text, folded: text, typos: 0, singleWord: false, exact: true };
        const folded = fold(text);
        return { text, folded, typos: typosAllowed(folded), singleWord: SINGLE_WORD_RE.test(folded), exact: false };
    }

    // What the matcher keeps per note, rebuilt when the note's text changes. Tokens are only split out when a word
    // isn't found exactly. `key` and `result` are free for the caller to remember its last answer for the note.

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

    /** The matcher's view of a note: its title, content and tags. */
    function entry(note) {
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

    /** The matcher's view of a short text on its own, such as a title. */
    const textEntry = (text) => makeEntry(String(text || ''), '', []);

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

    /**
     * How a search word matches a note's text, or null when it doesn't: `typos` is 0 for an exact match, and `terms`
     * are the words to highlight, as they appear in the note (in lower case).
     */
    function matchWord(e, w) {
        if (e.hay.includes(w.text)) return { typos: 0, terms: [w.text] };
        if (w.exact || !w.singleWord) return null;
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

    /** How a #tag filter matches a note: a tag that starts with the word, or else one with a typo or two. */
    function matchTag(e, w) {
        if (e.tags.some((t) => t.startsWith(w.text))) return { typos: 0 };
        if (w.exact) return null;
        let best = w.typos + 1;
        for (const t of e.tags) best = Math.min(best, editDistance(w.folded, fold(t), w.typos));
        return best <= w.typos ? { typos: best } : null;
    }

    /** Forgets notes that no longer exist (notes: the store's Map of id → note). */
    function prune(notes) {
        if (entries.size <= notes.size) return;
        for (const id of entries.keys()) {
            const n = notes.get(id);
            if (!n || n.deleted) entries.delete(id);
        }
    }

    SN.fuzzy = { word, entry, textEntry, matchWord, matchTag, prune, editDistance, typosAllowed, fold };
})(typeof self !== 'undefined' ? self : this);
