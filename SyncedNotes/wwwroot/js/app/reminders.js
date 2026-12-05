/* SyncedNotes – note reminders: the reminder dialog, and Web Push notifications for this device. */
(function ($) {
    'use strict';
    const { util, store, ui, db } = SN;
    const esc = util.escapeHtml;

    const HOUR = 3600e3;
    // IndexedDB meta keys (wiped with everything else on sign-out).
    const META_SUBSCRIPTION_ID = 'pushSubscriptionId';
    const META_DEVICE_NAME = 'pushDeviceName';

    let serverInfo = null; // GET /api/push: { enabled, publicKey, subscriptions }
    let lastRegistration = 0;

    // ------------------------------------------------------------------ Times
    const isOverdue = (note, now) => !!(note && note.remindAt && note.remindAt <= (now || Date.now()));

    /** Quick choices for the dialog, each in the future. */
    function presets(now) {
        now = now || Date.now();
        const at = (days, hours) => { const d = new Date(now); d.setDate(d.getDate() + days); d.setHours(hours, 0, 0, 0); return d.getTime(); };
        const list = [{ id: 'hour', label: 'In 1 hour', ms: now + HOUR }];
        const hour = new Date(now).getHours();
        if (hour < 17) list.push({ id: 'evening', label: 'This evening', ms: at(0, 18) });
        list.push({ id: 'tomorrow', label: 'Tomorrow morning', ms: at(1, 9) });
        const day = new Date(now).getDay(); // 0 = Sunday
        list.push({ id: 'week', label: 'Next week', ms: at(((8 - day) % 7) || 7, 9) }); // next Monday
        return list;
    }

    const pad = (n) => String(n).padStart(2, '0');
    const dateValue = (ms) => { const d = new Date(ms); return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`; };
    const timeValue = (ms) => { const d = new Date(ms); return `${pad(d.getHours())}:${pad(d.getMinutes())}`; };

    function parseInputs() {
        const date = String($('#reminderDate').val() || '');
        const time = String($('#reminderTime').val() || '');
        const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(date);
        const t = /^(\d{2}):(\d{2})$/.exec(time);
        if (!m || !t) return null;
        return new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]), Number(t[1]), Number(t[2])).getTime();
    }

    // ------------------------------------------------------------------ Setting reminders
    /** Sets (or with null, removes) the reminder of one or more notes, as an undoable action. */
    async function set(ids, remindAt, label) {
        ids = (Array.isArray(ids) ? ids : [ids]).filter((id) => store.getNote(id));
        if (!ids.length) return;
        await SN.commands.actions.remind(ids, remindAt || null, label);
        if (remindAt) suggestPush();
    }

    const snooze = (id, ms) => set(id, Date.now() + (ms || HOUR), `Snoozed until ${util.formatReminder(Date.now() + (ms || HOUR))}`);
    const done = (id) => set(id, null, 'Reminder done');

    /** Opens the reminder dialog for one or more notes. */
    function openDialog(ids) {
        ids = (Array.isArray(ids) ? ids : [ids]).filter((id) => store.getNote(id));
        if (!ids.length) return;
        const note = store.getNote(ids[0]);
        const current = ids.length === 1 ? note.remindAt : null;
        const initial = current || presets()[2].ms;
        const $m = $('#reminderModal');
        $('#reminderTitle').text(current ? 'Edit reminder' : 'Remind me');
        $('#reminderNoteName').text(ids.length === 1 ? (note.title || util.deriveTitle(note.content) || 'Untitled') : `${ids.length} notes`);
        $('#reminderPresets').html(presets().map((p) =>
            `<button type="button" class="btn btn-outline-secondary btn-sm reminder-preset" data-ms="${p.ms}">
                <span>${esc(p.label)}</span><small>${esc(util.formatReminder(p.ms))}</small></button>`).join(''));
        $('#reminderDate').val(dateValue(initial)).attr('min', dateValue(Date.now()));
        $('#reminderTime').val(timeValue(initial));
        $('#reminderError').prop('hidden', true).text('');
        $('#reminderRemove').prop('hidden', !ids.some((id) => store.getNote(id).remindAt));
        renderDialogPushHint();

        const save = async (ms) => {
            if (!ms || !Number.isFinite(ms)) { showError('Choose a date and time.'); return; }
            if (ms <= Date.now() && ms !== current) { showError('Choose a time in the future.'); return; }
            ui.modal('reminderModal').hide();
            await set(ids, ms);
        };
        const showError = (text) => $('#reminderError').prop('hidden', false).text(text);

        $m.off('.reminder')
            .on('click.reminder', '.reminder-preset', function () { save(Number(this.dataset.ms)); })
            .on('click.reminder', '#reminderRemove', async () => { ui.modal('reminderModal').hide(); await set(ids, null); })
            .on('click.reminder', '#reminderEnablePush', async () => { await enablePush(); renderDialogPushHint(); })
            .on('submit.reminder', '#reminderForm', (e) => { e.preventDefault(); save(parseInputs()); })
            .one('shown.bs.modal', () => $('#reminderDate').trigger('focus'));
        ui.modal('reminderModal').show();
    }

    async function renderDialogPushHint() {
        const $hint = $('#reminderPushHint').prop('hidden', true);
        const status = await pushStatus();
        if (status.state === 'on') return;
        const messages = {
            'server-off': 'Notifications are turned off on this server. Reminders show in the app.',
            unsupported: status.detail,
            denied: 'Notifications are blocked for this site. Allow them in your browser\'s site settings to be alerted on this device.',
            off: 'Turn on notifications to be alerted on this device, even when SyncedNotes is closed.',
            offline: 'Reminders show in the app. Connect to the internet to turn on notifications.',
        };
        $hint.prop('hidden', false).html(`<i class="bi bi-bell-slash"></i><span>${esc(messages[status.state] || '')}</span>
            ${status.state === 'off' ? '<button type="button" class="btn btn-sm btn-outline-primary ms-auto text-nowrap" id="reminderEnablePush">Turn on</button>' : ''}`);
    }

    // ------------------------------------------------------------------ Push on this device
    const pushSupported = () => 'serviceWorker' in navigator && 'PushManager' in window && 'Notification' in window;

    function unsupportedReason() {
        const ua = navigator.userAgent || '';
        const ios = /iPhone|iPad|iPod/.test(ua) || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
        const standalone = window.matchMedia('(display-mode: standalone)').matches || navigator.standalone === true;
        if (ios && !standalone) return 'On iPhone and iPad, add SyncedNotes to your Home Screen (Share → Add to Home Screen) and open it from there to get notifications.';
        if (!window.isSecureContext) return 'Notifications need a secure (HTTPS) connection.';
        return 'This browser doesn\'t support notifications from websites. Reminders show in the app.';
    }

    async function loadServerInfo(force) {
        if (serverInfo && !force) return serverInfo;
        serverInfo = await ui.api('GET', '/api/push');
        return serverInfo;
    }

    async function currentSubscription() {
        if (!pushSupported()) return null;
        const reg = await navigator.serviceWorker.ready;
        return reg.pushManager.getSubscription();
    }

    function keyBytes(base64url) {
        const b64 = base64url.replace(/-/g, '+').replace(/_/g, '/');
        const raw = atob(b64 + '='.repeat((4 - (b64.length % 4)) % 4));
        return Uint8Array.from(raw, (c) => c.charCodeAt(0));
    }

    function sameKey(subscription, publicKey) {
        const key = subscription && subscription.options && subscription.options.applicationServerKey;
        if (!key || !publicKey) return true; // can't tell: keep it
        const a = new Uint8Array(key), b = keyBytes(publicKey);
        return a.length === b.length && a.every((v, i) => v === b[i]);
    }

    /** { state: 'on' | 'off' | 'denied' | 'unsupported' | 'server-off' | 'offline', detail } */
    async function pushStatus() {
        if (!pushSupported()) return { state: 'unsupported', detail: unsupportedReason() };
        let info;
        try { info = await loadServerInfo(); } catch { return { state: 'offline' }; }
        if (!info.enabled) return { state: 'server-off' };
        if (Notification.permission === 'denied') return { state: 'denied' };
        const sub = Notification.permission === 'granted' ? await currentSubscription() : null;
        // A subscription without a saved id was made for another account that used this browser.
        return { state: sub && await db.getMeta(META_SUBSCRIPTION_ID) ? 'on' : 'off' };
    }

    /** Sends this browser's subscription to the server (it is idempotent) and remembers its id. */
    async function register(subscription) {
        const name = (await db.getMeta(META_DEVICE_NAME)) || (SN.passkeys && SN.passkeys.defaultName()) || 'Browser';
        const saved = await ui.api('POST', '/api/push/subscriptions', { ...subscription.toJSON(), name });
        await db.setMeta(META_SUBSCRIPTION_ID, saved.id);
        await db.setMeta(META_DEVICE_NAME, name);
        lastRegistration = Date.now();
        return saved;
    }

    async function enablePush() {
        if (!pushSupported()) { ui.toast(unsupportedReason(), { type: 'warning', timeout: 9000 }); return false; }
        try {
            const info = await loadServerInfo(true);
            if (!info.enabled) { ui.toast('Notifications are turned off on this server.', { type: 'warning' }); return false; }
            const permission = await Notification.requestPermission();
            if (permission !== 'granted') {
                ui.toast(permission === 'denied'
                    ? 'Notifications are blocked. Allow them for this site in your browser\'s settings.'
                    : 'Notifications weren\'t turned on.', { type: 'warning', timeout: 7000 });
                return false;
            }
            const reg = await navigator.serviceWorker.ready;
            let sub = await reg.pushManager.getSubscription();
            if (sub && !sameKey(sub, info.publicKey)) { await sub.unsubscribe(); sub = null; }
            if (!sub) sub = await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: keyBytes(info.publicKey) });
            await register(sub);
            ui.toast('Notifications are on for this device.', { type: 'success', icon: 'bell-fill' });
            return true;
        } catch (e) {
            ui.toast(e.status || e.offline ? e.message : `Notifications couldn't be turned on: ${e.message || e.name}`, { type: 'danger' });
            return false;
        }
    }

    /** Stops notifications on this device: removes it from the account and unsubscribes the browser. */
    async function disablePush(opts) {
        const id = await db.getMeta(META_SUBSCRIPTION_ID);
        if (id) {
            try { await ui.api('DELETE', `/api/push/subscriptions/${id}`); } catch (e) { if (e.status !== 404 && !(opts && opts.quiet)) throw e; }
        }
        try {
            const sub = await currentSubscription();
            if (sub) await sub.unsubscribe();
        } catch { /* nothing to unsubscribe */ }
        await db.deleteMeta(META_SUBSCRIPTION_ID);
    }

    /**
     * Keeps the server's copy of this device's subscription current (run on start-up and after unlocking): browsers
     * can replace a subscription at any time, the server may have dropped it, or another account may have used it.
     */
    async function ensureRegistered() {
        if (!pushSupported() || Date.now() - lastRegistration < 10 * 60e3 || !navigator.onLine) return;
        if (SN.lock && SN.lock.isLocked()) return;
        try {
            // Only devices where notifications were turned on for this account.
            if (!await db.getMeta(META_SUBSCRIPTION_ID)) return;
            const sub = Notification.permission === 'granted' ? await currentSubscription() : null;
            if (!sub) {
                // Permission was withdrawn or the browser dropped the subscription.
                await disablePush({ quiet: true });
                return;
            }
            const info = await loadServerInfo(true);
            if (!info.enabled) return;
            if (!sameKey(sub, info.publicKey)) {
                // The server's key changed (new VAPID keys): subscribe again with the new one.
                await sub.unsubscribe();
                const reg = await navigator.serviceWorker.ready;
                await register(await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: keyBytes(info.publicKey) }));
                return;
            }
            await register(sub);
        } catch { /* offline or locked: tried again next time */ }
    }

    /** After the first reminder is set, offer to turn notifications on (once per device). */
    async function suggestPush() {
        try {
            if (localStorage.getItem('sn.pushSuggested') === '1') return;
            const status = await pushStatus();
            if (status.state !== 'off') return;
            localStorage.setItem('sn.pushSuggested', '1');
            ui.toast('Get notified on this device when a reminder is due?', {
                icon: 'bell', action: 'Turn on', timeout: 12000, onAction: enablePush,
            });
        } catch { /* ignore */ }
    }

    async function sendTest() {
        const id = await db.getMeta(META_SUBSCRIPTION_ID);
        const result = await ui.api('POST', '/api/push/test', id ? { subscriptionId: id } : {});
        const failed = (result.results || []).filter((r) => r.outcome !== 'delivered');
        if (failed.length) throw new Error(failed.map((r) => `${r.name}: ${r.error || r.outcome}`).join('; '));
    }

    // ------------------------------------------------------------------ In-app alerts
    // Without notifications on this device, an open app still says when a reminder comes due.
    const announced = new Set();
    let lastCheck = Date.now();

    async function checkDue() {
        const now = Date.now();
        const from = lastCheck;
        lastCheck = now;
        const crossed = Array.from(store.state.notes.values()).filter((n) =>
            !n.deleted && !n.trashedAt && n.remindAt && n.remindAt > from && n.remindAt <= now);
        if (!crossed.length) return;
        // They now show as due in the list, the sidebar and the editor.
        store.emit('notes', { ids: crossed.map((n) => n.id), source: 'clock' });

        if (document.visibilityState !== 'visible' || (SN.lock && SN.lock.isLocked())) return;
        const due = crossed.filter((n) => !announced.has(`${n.id}:${n.remindAt}`));
        if (!due.length || (await pushStatus()).state === 'on') return; // a notification is already on its way
        for (const n of due) {
            announced.add(`${n.id}:${n.remindAt}`);
            ui.toast(`Reminder: ${n.title || util.deriveTitle(n.content) || 'Untitled'}`, {
                icon: 'bell-fill', timeout: 0, action: 'Open', onAction: () => SN.app.openNote(n.id),
            });
        }
    }

    function init() {
        setInterval(checkDue, 15e3);
        // Opened from a notification while the app was already running.
        if (navigator.serviceWorker) {
            navigator.serviceWorker.addEventListener('message', (e) => {
                const data = e.data || {};
                if (data.type === 'open-note' && data.id) SN.app.openNote(data.id);
            });
        }
        ensureRegistered();
        document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') ensureRegistered(); });
        // Unlocking in this tab or another (this channel also hears this tab's own store).
        if ('BroadcastChannel' in window) {
            new BroadcastChannel('syncednotes').addEventListener('message', (e) => { if (e.data && e.data.type === 'unlock') ensureRegistered(); });
        }
    }

    /** Before signing out: notifications for this account stop on this device. */
    async function signOut() {
        try { await Promise.race([disablePush({ quiet: true }), util.sleep(4000)]); } catch { /* best effort */ }
    }

    /** Another account used this browser before: drop its subscription (the server then removes it). */
    async function forgetBrowserSubscription() {
        try {
            const sub = await Promise.race([currentSubscription(), util.sleep(2000).then(() => null)]);
            if (sub) await sub.unsubscribe();
        } catch { /* nothing to forget */ }
    }

    SN.reminders = {
        init, presets, isOverdue, set, snooze, done, openDialog,
        pushStatus, enablePush, disablePush, ensureRegistered, sendTest, loadServerInfo, signOut, forgetBrowserSubscription,
        subscriptionId: () => db.getMeta(META_SUBSCRIPTION_ID),
    };
})(jQuery);
