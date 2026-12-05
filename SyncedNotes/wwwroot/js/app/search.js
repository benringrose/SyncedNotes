/*
 * SyncedNotes – the search box's query language.
 *
 *   words              every word appears in the title, content or tags
 *   "exact phrase"     the words appear together, in this order
 *   #tag               tagged with a tag that starts with "tag"
 *   binder:Work        in the binder called Work, or else in binders whose name starts with it
 *                      (quote names with spaces: binder:"Side projects")
 *   is:pinned          pinned notes
 *   has:image          notes that contain an image
 *   created:…          created on a date, between dates, or before or after one (see parseDateRange)
 *   updated:…          last edited on a date, between dates, or before or after one
 *
 * All terms must match. Operator names and values are case-insensitive. A filter that can't be read
 * (an unknown binder, is:something, a bad date) matches nothing and explains why in `errors`.
 * The integration API implements the same language on the server (Services/SearchQuery.cs).
 */
(function () {
    'use strict';
    const SN = window.SN;

    const KEYS = new Set(['binder', 'is', 'has', 'created', 'updated']);
    const KEY = /([a-z]+):/iy;
    const SPACE = /\s/;
    // A Markdown image with a destination, or an HTML <img>.
    const IMAGE = /!\[[^\]]*\]\(\s*[^\s)]|<img\b/i;
    const DATE = /^(\d{4})(?:-(\d{1,2})(?:-(\d{1,2}))?)?$/;
    const RELATIVE = /^(\d{1,3})([hdwmy])$/;
    // A comparison or range that is still being typed, such as "created:>" or "created:2026-01-01..".
    const INCOMPLETE = /^(?:[<>]=?|\.\.?|\*)$/;

    /** Splits a query into tokens: { key, value, quoted, raw }. Only the known operator names are split off. */
    function tokenize(q) {
        const s = String(q || '');
        const tokens = [];
        let i = 0;
        while (i < s.length) {
            if (SPACE.test(s[i])) { i++; continue; }
            const start = i;
            let key = null;
            KEY.lastIndex = i;
            const m = KEY.exec(s);
            if (m && KEYS.has(m[1].toLowerCase())) { key = m[1].toLowerCase(); i = KEY.lastIndex; }
            let value, quoted = false;
            if (s[i] === '"') {
                // An unclosed quote runs to the end, so a phrase matches while it's being typed.
                const end = s.indexOf('"', i + 1);
                value = s.slice(i + 1, end < 0 ? s.length : end);
                i = end < 0 ? s.length : end + 1;
                quoted = true;
            } else {
                let j = i;
                while (j < s.length && !SPACE.test(s[j])) j++;
                value = s.slice(i, j);
                i = j;
            }
            tokens.push({ key, value, quoted, raw: s.slice(start, i) });
        }
        return tokens;
    }

    /** Binders named `name` (lower-case), or if there are none, binders whose name starts with it. */
    function matchBinders(name, binders) {
        const exact = binders.filter((b) => b.name.toLowerCase() === name);
        const found = exact.length ? exact : binders.filter((b) => b.name.toLowerCase().startsWith(name));
        return new Set(found.map((b) => b.id));
    }

    /** Moves a time by whole months in local time, keeping the day where the month has it (Mar 31 − 1 month = Feb 28). */
    function addMonths(ms, months) {
        const d = new Date(ms);
        const day = d.getDate();
        d.setDate(1);
        d.setMonth(d.getMonth() + months);
        d.setDate(Math.min(day, new Date(d.getFullYear(), d.getMonth() + 1, 0).getDate()));
        return d.getTime();
    }

    /**
     * A date as the span of local time it covers, { start, end } in ms with `end` exclusive:
     * YYYY-MM-DD, YYYY-MM or YYYY, today or yesterday. A relative date such as 7d is an instant (that long ago):
     * h hours, d days, w weeks, m months, y years.
     */
    function parseDate(text, now) {
        const n = new Date(now);
        const day = (offset) => new Date(n.getFullYear(), n.getMonth(), n.getDate() + offset).getTime();
        if (text === 'today') return { start: day(0), end: day(1) };
        if (text === 'yesterday') return { start: day(-1), end: day(0) };

        let m = RELATIVE.exec(text);
        if (m) {
            const k = Number(m[1]);
            const hour = 3600e3;
            const at = { h: now - k * hour, d: now - k * 24 * hour, w: now - k * 7 * 24 * hour, m: addMonths(now, -k), y: addMonths(now, -12 * k) }[m[2]];
            return { start: at, end: at, instant: true };
        }

        m = DATE.exec(text);
        if (!m) return null;
        const y = Number(m[1]);
        const mo = m[2] ? Number(m[2]) : null;
        const d = m[3] ? Number(m[3]) : null;
        if (y < 1000 || (mo !== null && (mo < 1 || mo > 12))) return null;
        if (d !== null) {
            if (d < 1 || d > new Date(y, mo, 0).getDate()) return null;
            return { start: new Date(y, mo - 1, d).getTime(), end: new Date(y, mo - 1, d + 1).getTime() };
        }
        if (mo !== null) return { start: new Date(y, mo - 1, 1).getTime(), end: new Date(y, mo, 1).getTime() };
        return { start: new Date(y, 0, 1).getTime(), end: new Date(y + 1, 0, 1).getTime() };
    }

    /**
     * The value of created: or updated:, as { from, to } in ms (from inclusive, to exclusive), or null if it can't be read.
     *   DATE                          during that day, month or year; for a relative date, since then (updated:7d)
     *   >DATE  >=DATE  <DATE  <=DATE  after, on or after, before, on or before (created:<1y: more than a year ago)
     *   A..B   A..   ..B              from A to B inclusive, with an open end left empty or written as *
     */
    function parseDateRange(value, now) {
        const cmp = /^([<>]=?)(.+)$/.exec(value);
        if (cmp) {
            const d = parseDate(cmp[2], now);
            if (!d) return null;
            switch (cmp[1]) {
                case '>': return { from: d.end, to: Infinity };
                case '>=': return { from: d.start, to: Infinity };
                case '<': return { from: -Infinity, to: d.start };
                default: return { from: -Infinity, to: d.end };
            }
        }
        const dots = value.indexOf('..');
        if (dots >= 0) {
            const open = (s) => s === '' || s === '*';
            const a = value.slice(0, dots), b = value.slice(dots + 2);
            const from = open(a) ? null : parseDate(a, now);
            const to = open(b) ? null : parseDate(b, now);
            if ((!open(a) && !from) || (!open(b) && !to)) return null;
            return { from: from ? from.start : -Infinity, to: to ? to.end : Infinity };
        }
        const d = parseDate(value, now);
        if (!d) return null;
        return d.instant ? { from: d.start, to: Infinity } : { from: d.start, to: d.end };
    }

    /**
     * Parses a query. ctx.binders (the live binders) resolves binder: names and ctx.now anchors relative dates.
     * `terms` holds the lower-case words and phrases (also used to highlight matches); `active` says whether
     * the query filters anything at all.
     */
    function parse(q, ctx) {
        ctx = ctx || {};
        const now = ctx.now || Date.now();
        const out = { terms: [], tags: [], binders: [], pinned: false, image: false, dates: [], errors: [] };
        for (const t of tokenize(q)) {
            if (!t.key) {
                const v = t.value.toLowerCase();
                if (!t.quoted && v.startsWith('#')) { if (v.length > 1) out.tags.push(v.slice(1)); }
                else if (v.trim()) out.terms.push(v);
                continue;
            }
            const value = t.value.trim().toLowerCase();
            if (!value) continue; // still being typed, e.g. "binder:"
            switch (t.key) {
                case 'binder': {
                    const ids = matchBinders(value, ctx.binders || []);
                    if (ids.size) out.binders.push(ids);
                    else out.errors.push(`There's no binder called “${t.value.trim()}”.`);
                    break;
                }
                case 'is':
                    if (value === 'pinned') out.pinned = true;
                    else out.errors.push(`“${t.raw}” isn't a search filter. Try is:pinned.`);
                    break;
                case 'has':
                    if (value === 'image') out.image = true;
                    else out.errors.push(`“${t.raw}” isn't a search filter. Try has:image.`);
                    break;
                default: { // created, updated
                    if (INCOMPLETE.test(value)) break;
                    const range = parseDateRange(value, now);
                    if (range) { out.dates.push({ field: t.key === 'created' ? 'createdAt' : 'updatedAt', ...range }); break; }
                    const y = new Date(now).getFullYear();
                    out.errors.push(`Can't read the date in “${t.raw}”. Try ${t.key}:${y}-01-31, `
                        + `${t.key}:>=${y}-01-01, ${t.key}:${y}-01-01..${y}-03-31 or ${t.key}:7d.`);
                }
            }
        }
        out.active = !!(out.terms.length || out.tags.length || out.binders.length || out.pinned || out.image || out.dates.length || out.errors.length);
        return out;
    }

    // Whether a note has an image, remembered per note record (records are replaced when they change).
    const imageMemo = new WeakMap();
    function hasImage(n) {
        const content = n.content || '';
        const hit = imageMemo.get(n);
        if (hit && hit.content === content) return hit.value;
        const value = IMAGE.test(content);
        imageMemo.set(n, { content, value });
        return value;
    }

    /** Whether a note matches a parsed query. */
    function matches(n, p) {
        if (!p.active) return true;
        if (p.errors.length) return false;
        if (p.pinned && !n.pinned) return false;
        for (const ids of p.binders) if (!ids.has(n.binderId)) return false;
        for (const r of p.dates) {
            const v = n[r.field];
            if (!(v >= r.from && v < r.to)) return false;
        }
        if (p.tags.length || p.terms.length) {
            const noteTags = (n.tags || []).map((t) => t.toLowerCase());
            if (!p.tags.every((t) => noteTags.some((nt) => nt.startsWith(t)))) return false;
            if (p.terms.length) {
                const hay = `${n.title || ''}\n${n.content || ''}\n${noteTags.join(' ')}`.toLowerCase();
                if (!p.terms.every((w) => hay.includes(w))) return false;
            }
        }
        if (p.image && !hasImage(n)) return false;
        return true;
    }

    SN.search = { parse, matches, tokenize, parseDateRange };
})();
