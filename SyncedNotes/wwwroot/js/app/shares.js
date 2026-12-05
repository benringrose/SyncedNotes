/* SyncedNotes – read-only public links to single notes: the share dialog, the "shared" markers in the list and
   editor, and Settings › Sharing. Links live on the server only (they aren't synced like notes). This device keeps
   which notes are shared, without the links themselves, so the markers still show offline. */
(function ($) {
    'use strict';
    const { util, store, ui, db } = SN;
    const esc = util.escapeHtml;

    // Matches ShareService.MaxExpiryHours (366 days) on the server.
    const EXPIRY = [
        { value: '1', label: '1 hour' },
        { value: '24', label: '1 day' },
        { value: '168', label: '7 days' },
        { value: '720', label: '30 days' },
        { value: '2160', label: '90 days' },
        { value: '8760', label: '1 year' },
        { value: 'never', label: 'Never' },
    ];
    const DEFAULT_EXPIRY = '168';
    const REFRESH_EVERY_MS = 5 * 60e3;
    const DAY_MS = 86400e3;

    let links = [];     // newest first, as GET /api/shares returns them
    let fetchedAt = 0;
    let loading = null;
    let loadError = null;
    let busy = false;
    let dialogNoteId = null;

    const plural = (n, word) => `${n} ${word}${n === 1 ? '' : 's'}`;
    const hoursFrom = (value) => (value === 'never' ? null : Number(value));

    // A link whose note was deleted forever on this device: the server drops it once the deletion has synced.
    const known = (l) => { const rec = store.state.notes.get(l.noteId); return !(rec && rec.deleted); };
    const current = () => links.filter(known);
    const isExpired = (l) => l.expiresAt != null && l.expiresAt <= Date.now();
    const isPaused = (l) => { const n = store.getNote(l.noteId); return n ? !!n.trashedAt : !!l.noteInTrash; };
    const isLive = (l) => !isExpired(l) && !isPaused(l);
    const forNote = (noteId) => current().filter((l) => l.noteId === noteId);
    const find = (id) => links.find((l) => l.id === id);

    function noteTitle(noteId, fallback) {
        const n = store.getNote(noteId);
        return (n && (n.title || util.deriveTitle(n.content))) || fallback || 'Untitled';
    }

    /** "in 3 days", "2 hours ago", "on 12 Jan" (util.formatRelative switches to a date after a week). */
    function when(ms) {
        const text = util.formatRelative(ms);
        return Math.round(Math.abs(ms - Date.now()) / DAY_MS) >= 7 ? `on ${text}` : text;
    }

    function stateOf(l) {
        if (isPaused(l)) return { key: 'paused', label: 'Paused', hint: 'The note is in the trash. Restore it to turn the link back on.' };
        if (isExpired(l)) return { key: 'expired', label: 'Expired', hint: 'Choose a new expiry to turn the link back on.' };
        return { key: 'active', label: 'Active', hint: 'Anyone with the link can read the note.' };
    }

    function expiryText(l) {
        if (l.expiresAt == null) return 'Never expires';
        return `${isExpired(l) ? 'Expired' : 'Expires'} ${when(l.expiresAt)}`;
    }

    function viewsText(l) {
        if (!l.viewCount) return 'Not opened yet';
        return `Opened ${plural(l.viewCount, 'time')}${l.lastViewedAt ? `, last ${util.formatRelative(l.lastViewedAt)}` : ''}`;
    }

    // ------------------------------------------------------------------ State
    function setLinks(list) {
        links = list;
        // Only what the markers need: the links themselves stay on the server.
        db.setMeta('shares', list.map((l) => ({
            id: l.id, noteId: l.noteId, noteTitle: l.noteTitle, createdAt: l.createdAt, expiresAt: l.expiresAt,
            noteInTrash: l.noteInTrash, viewCount: l.viewCount, lastViewedAt: l.lastViewedAt,
        }))).catch(() => { /* not critical */ });
        changed();
    }

    function changed() {
        store.emit('shares', {});
        renderDialog();
        renderSettings();
    }

    /** Fetches the links from the server (also refreshes view counts). Quietly does nothing offline or while locked. */
    function refresh() {
        if (loading) return loading;
        if (SN.lock && SN.lock.isLocked()) return Promise.resolve(false);
        fetchedAt = Date.now();
        loading = ui.api('GET', '/api/shares')
            .then((list) => { loadError = null; setLinks(list); return true; })
            .catch((e) => { loadError = e; renderDialog(); return false; })
            .finally(() => { loading = null; });
        return loading;
    }

    // ------------------------------------------------------------------ Share dialog
    function linkHtml(l) {
        const state = stateOf(l);
        const field = l.url
            ? `<div class="copy-field"><input class="form-control form-control-sm" readonly value="${esc(l.url)}" aria-label="Link" data-share-url />
                <button type="button" class="btn btn-sm ${state.key === 'active' ? 'btn-primary' : 'btn-outline-secondary'} text-nowrap" data-copy-share><i class="bi bi-clipboard"></i> Copy</button></div>`
            : '<div class="small text-body-secondary">Connect to the internet to see this link.</div>';
        const expiryTitle = l.expiresAt != null ? ` title="${esc(util.formatDateTime(l.expiresAt))}"` : '';
        const options = EXPIRY.map((o) => `<option value="${o.value}">${o.value === 'never' ? 'Never expire' : `Expire ${o.label} from now`}</option>`).join('');
        return `<div class="share-link${state.key === 'active' ? '' : ' is-off'}" data-share="${esc(l.id)}">
            ${field}
            <div class="share-link-meta">
                <span class="share-state ${state.key}" title="${esc(state.hint)}">${state.label}</span>
                <span${expiryTitle}>${esc(expiryText(l))}</span><span aria-hidden="true">·</span><span>${esc(viewsText(l))}</span>
            </div>
            <div class="share-link-actions">
                <select class="form-select form-select-sm" data-share-expiry aria-label="Change when this link expires" ${busy ? 'disabled' : ''}>
                    <option value="" selected disabled>${isExpired(l) ? 'Turn back on…' : 'Change expiry…'}</option>${options}</select>
                ${l.url && state.key === 'active' ? `<a class="btn btn-sm btn-outline-secondary" href="${esc(l.url)}" target="_blank" rel="noopener noreferrer"><i class="bi bi-box-arrow-up-right"></i> Open</a>` : ''}
                <button type="button" class="btn btn-sm btn-outline-danger ms-auto" data-revoke-share ${busy ? 'disabled' : ''}><i class="bi bi-x-circle"></i> Turn off</button>
            </div></div>`;
    }

    function renderDialog() {
        if (!dialogNoteId) return;
        const note = store.getNote(dialogNoteId);
        if (!note) { ui.modal('shareModal').hide(); return; }
        $('#shareNoteName').text(noteTitle(note.id));

        let status = '';
        if (note.trashedAt) {
            status = '<div class="share-status danger"><i class="bi bi-trash3"></i><span>This note is in the trash, so its links are paused. Restore it to share it again.</span></div>';
        } else if (!navigator.onLine) {
            status = '<div class="share-status warning"><i class="bi bi-wifi-off"></i><span>You\'re offline. Connect to the internet to create or change links.</span></div>';
        } else if (loadError && !loadError.offline) {
            status = `<div class="share-status warning"><i class="bi bi-exclamation-triangle"></i><span>${esc(loadError.message)}</span></div>`;
        }
        $('#shareStatus').html(status);

        // Keep the focused control (e.g. a link being selected) if nothing about the links changed.
        const html = forNote(note.id).map(linkHtml).join('');
        const $links = $('#shareLinks');
        if ($links.data('html') !== html) $links.html(html).data('html', html);
        $('#shareCreate, #shareExpiry').prop('disabled', busy || !!note.trashedAt || !navigator.onLine);
        $('#shareCreate').html(forNote(note.id).length
            ? '<i class="bi bi-plus-lg"></i> Create another link'
            : '<i class="bi bi-link-45deg"></i> Create link');
    }

    function open(noteId) {
        const note = store.getNote(noteId);
        if (!note) return;
        dialogNoteId = noteId;
        loadError = null;
        $('#shareExpiry').val(DEFAULT_EXPIRY);
        $('#shareLinks').html('').data('html', '');
        renderDialog();
        ui.modal('shareModal').show();
        refresh();
    }

    async function withBusy(fn) {
        if (busy) return;
        busy = true;
        renderDialog();
        renderSettings();
        try {
            await fn();
        } catch (e) {
            ui.toast(e.message, { type: 'danger' });
        } finally {
            busy = false;
            renderDialog();
            renderSettings();
        }
    }

    function create(e) {
        e.preventDefault();
        const noteId = dialogNoteId;
        if (!noteId) return undefined;
        const expiresInHours = hoursFrom(String($('#shareExpiry').val()));
        return withBusy(async () => {
            // The server can only share what it has, so save and sync this note first.
            await SN.editor.flush();
            const note = store.getNote(noteId);
            if (!note) return;
            if (!note.rev || (note.dirty && note.dirty.length)) await SN.syncer.now();

            const link = await ui.api('POST', '/api/shares', { noteId, expiresInHours });
            setLinks([link, ...links.filter((l) => l.id !== link.id)]);
            const copied = await ui.copyText(link.url);
            ui.toast(copied ? 'Link created and copied' : 'Link created', { type: 'success', timeout: 2500 });
            setTimeout(() => $(`#shareLinks [data-share="${link.id}"] [data-share-url]`).trigger('focus').trigger('select'), 0);
        });
    }

    function changeExpiry(id, value) {
        return withBusy(async () => {
            const link = await ui.api('PUT', `/api/shares/${encodeURIComponent(id)}`, { expiresInHours: hoursFrom(value) });
            setLinks(links.map((l) => (l.id === id ? link : l)));
            ui.toast(link.expiresAt == null ? 'The link no longer expires' : `The link now expires ${when(link.expiresAt)}`, { type: 'success', timeout: 2500 });
        });
    }

    async function revoke(id) {
        const ok = await ui.confirm({
            title: 'Turn off this link?',
            body: 'Anyone who has it won\'t be able to open the note any more. If you share the note again, it gets a new link.',
            okText: 'Turn off link', danger: true,
        });
        if (!ok) return;
        await withBusy(async () => {
            try {
                await ui.api('DELETE', `/api/shares/${encodeURIComponent(id)}`);
            } catch (e) {
                if (e.status !== 404) throw e; // already gone
            }
            setLinks(links.filter((l) => l.id !== id));
            ui.toast('Link turned off', { type: 'success', timeout: 2000 });
        });
    }

    async function revokeAll() {
        const count = current().length;
        if (!count) return;
        const ok = await ui.confirm({
            title: `Turn off all ${plural(count, 'link')}?`,
            body: 'Nobody will be able to open any note you\'ve shared. This can\'t be undone.',
            okText: 'Turn off all links', danger: true,
        });
        if (!ok) return;
        await withBusy(async () => {
            await ui.api('DELETE', '/api/shares');
            setLinks([]);
            ui.toast('All links turned off', { type: 'success', timeout: 2000 });
        });
    }

    async function copy(id) {
        const l = find(id);
        if (l && l.url && await ui.copyText(l.url)) {
            ui.toast(isLive(l) ? 'Link copied' : `Link copied, but it's ${stateOf(l).label.toLowerCase()}`, { type: isLive(l) ? 'success' : 'warning', timeout: 2500 });
        }
    }

    // ------------------------------------------------------------------ Settings › Sharing
    function renderSettings() {
        const $list = $('#shareList');
        if (!$list.length || !$('#set-sharing').hasClass('active')) return;
        const list = current();
        $list.html(list.map((l) => {
            const state = stateOf(l);
            return `<div class="list-card-row" data-share="${esc(l.id)}" data-note="${esc(l.noteId)}">
                <i class="bi bi-globe2 fs-5 ${state.key === 'active' ? 'text-primary' : 'text-body-secondary'}" aria-hidden="true"></i>
                <div class="grow">
                    <button type="button" class="btn btn-link p-0 text-reset text-decoration-none text-truncate mw-100 d-block text-start" data-manage-share title="Manage links to this note">${esc(noteTitle(l.noteId, l.noteTitle))}</button>
                    <div class="sub"><span class="share-state ${state.key}" title="${esc(state.hint)}">${state.label}</span> ${esc(expiryText(l))} · ${esc(viewsText(l))}</div>
                </div>
                ${l.url ? '<button type="button" class="btn btn-icon btn-sm" data-copy-share title="Copy link" aria-label="Copy link"><i class="bi bi-clipboard"></i></button>' : ''}
                <button type="button" class="btn btn-sm btn-outline-danger text-nowrap" data-revoke-share ${busy ? 'disabled' : ''}>Turn off</button>
            </div>`;
        }).join('') || `<div class="list-card-row text-body-secondary">${loadError && !links.length ? esc(loadError.message) : 'You haven\'t shared any notes.'}</div>`);
        $('#btnRevokeAllShares').prop('hidden', list.length < 2).prop('disabled', busy);
    }

    function loadSettings() {
        renderSettings();
        refresh();
    }

    // ------------------------------------------------------------------ Wiring
    function init() {
        db.getMeta('shares').then((cached) => {
            if (Array.isArray(cached) && !fetchedAt) { links = cached; changed(); }
        }).catch(() => { /* none yet */ });

        $('#shareExpiry').html(EXPIRY.map((o) => `<option value="${o.value}">${o.label}</option>`).join(''));
        $('#shareCreateForm').on('submit', create);
        $('#shareModal').on('hidden.bs.modal', () => { dialogNoteId = null; });

        const idOf = (el) => String($(el).closest('[data-share]').data('share'));
        $('#shareLinks, #shareList')
            .on('click', '[data-copy-share]', function () { copy(idOf(this)); })
            .on('click', '[data-revoke-share]', function () { revoke(idOf(this)); })
            .on('change', '[data-share-expiry]', function () { if (this.value) changeExpiry(idOf(this), this.value); })
            .on('focus', '[data-share-url]', function () { this.select(); });
        $('#shareList').on('click', '[data-manage-share]', function () { open(String($(this).closest('[data-note]').data('note'))); });
        $('#btnRevokeAllShares').on('click', revokeAll);
        window.addEventListener('online', renderDialog);
        window.addEventListener('offline', renderDialog);

        store.on('notes', ({ ids }) => {
            if (!links.some((l) => ids.includes(l.noteId))) return;
            // A note was trashed, restored or deleted: markers change, and after a deletion the server's list does too.
            if (links.some((l) => ids.includes(l.noteId) && !known(l))) fetchedAt = 0;
            changed();
        });
        // Picks up links created or turned off on other devices, and new view counts.
        store.on('sync', (s) => {
            if (s.status === 'synced' && !s.running && Date.now() - fetchedAt > REFRESH_EVERY_MS) refresh();
        });
        // Expiry is time-based: refresh the markers now and then.
        setInterval(() => { if (current().some((l) => l.expiresAt != null)) changed(); }, 60e3);
    }

    SN.shares = {
        init, open, refresh, loadSettings,
        /** Whether anyone with a link can read this note right now. */
        isShared: (noteId) => forNote(noteId).some(isLive),
        /** Whether the note has any links, working or not. */
        hasLinks: (noteId) => forNote(noteId).length > 0,
    };
})(jQuery);
