/* global SN_VERSION, SN_PRECACHE, SN_DEV, SN */
'use strict';

// Shared with the page: IndexedDB access and the sync engine (used for Background Sync).
importScripts('/js/core/util.js', '/js/core/db.js', '/js/core/sync.js');

const CACHE_STATIC = `sn-static-${SN_VERSION}`;
const CACHE_PAGES = 'sn-pages-v1';
const CACHE_ATTACHMENTS = 'sn-attachments-v1';
const SHELL_URL = '/';
const OFFLINE_URL = '/offline';
// Routes rendered by the client-side app (see AddPageRoute in Program.cs).
const APP_PATHS = new Set(['/', '/index', '/new', '/share', '/open-file']);
const NETWORK_TIMEOUT_MS = 4000;

const PLACEHOLDER_IMAGE =
    '<svg xmlns="http://www.w3.org/2000/svg" width="320" height="180" viewBox="0 0 320 180">' +
    '<rect width="320" height="180" rx="12" fill="#8882"/>' +
    '<text x="160" y="96" font-family="system-ui,sans-serif" font-size="14" fill="#888" text-anchor="middle">' +
    'Image available when online</text></svg>';

self.addEventListener('install', (event) => {
    event.waitUntil((async () => {
        const cache = await caches.open(CACHE_STATIC);
        await Promise.all(SN_PRECACHE.map(async (url) => {
            try {
                // cache: 'reload' bypasses the HTTP cache so a new version never precaches stale files.
                const res = await fetch(new Request(url, { cache: 'reload', credentials: 'same-origin' }));
                if (res.ok) await cache.put(url, res);
            } catch { /* fetched again at runtime */ }
        }));
        // The app shell requires the sign-in cookie, so only cache a real page (never a login redirect).
        try {
            const res = await fetch(SHELL_URL, { credentials: 'same-origin', redirect: 'manual', cache: 'reload' });
            if (res.ok && res.type === 'basic') await (await caches.open(CACHE_PAGES)).put(SHELL_URL, res);
        } catch { /* cached on the next visit */ }
        if (SN_DEV) await self.skipWaiting();
    })());
});

self.addEventListener('activate', (event) => {
    event.waitUntil((async () => {
        const keep = new Set([CACHE_STATIC, CACHE_PAGES, CACHE_ATTACHMENTS]);
        for (const key of await caches.keys()) {
            if (key.startsWith('sn-') && !keep.has(key)) await caches.delete(key);
        }
        if (self.registration.navigationPreload) {
            try { await self.registration.navigationPreload.enable(); } catch { /* unsupported */ }
        }
        await self.clients.claim();
    })());
});

self.addEventListener('fetch', (event) => {
    const request = event.request;
    if (request.method !== 'GET') return;
    const url = new URL(request.url);
    if (url.origin !== self.location.origin) return;
    if (url.pathname.startsWith('/api/') || url.pathname === '/sw.js' || url.pathname === '/healthz') return;
    // Public links (/s/…) always come from the server, so turning one off takes effect at once, even for the owner.
    if (url.pathname.startsWith('/s/')) return;

    // Before navigations: downloading or opening an attachment is a navigation too, and should work offline.
    if (url.pathname.startsWith('/attachments/')) {
        event.respondWith(attachment(event, url));
        return;
    }
    if (request.mode === 'navigate') {
        event.respondWith(APP_PATHS.has(url.pathname.toLowerCase()) ? appShell(event) : page(event));
        return;
    }
    event.respondWith(staticAsset(request));
});

/** Network first (so sign-in redirects keep working), falling back to the cached shell when offline or slow. */
async function appShell(event) {
    const url = new URL(event.request.url);
    const quickAdd = /^\/(new|share)$/i.test(url.pathname);
    if (quickAdd) return quickAddPage(event, url);
    const cachedShell = caches.open(CACHE_PAGES).then((c) => c.match(SHELL_URL, { ignoreVary: true }));
    const network = (async () => {
        const preloaded = await event.preloadResponse;
        const res = preloaded || await fetch(event.request);
        if (res.ok && res.type === 'basic' && !res.redirected) {
            const copy = res.clone();
            caches.open(CACHE_PAGES).then((c) => c.put(SHELL_URL, copy));
        }
        return res;
    })();
    network.catch(() => { /* handled below */ });

    try {
        const winner = await Promise.race([network, new Promise((r) => setTimeout(r, NETWORK_TIMEOUT_MS, null))]);
        if (winner) return winner;
        return (await cachedShell) || await network;
    } catch {
        return (await cachedShell) || (await caches.match(OFFLINE_URL, { ignoreVary: true })) || Response.error();
    }
}

/**
 * Quick-add links are checked by the server (Fetch Metadata), so always ask the network. When offline we can't tell
 * where the link came from, so the cached shell is served with confirm=1 and the app asks before saving.
 */
async function quickAddPage(event, url) {
    try {
        const preloaded = await event.preloadResponse;
        return preloaded || await fetch(event.request);
    } catch {
        if (url.searchParams.get('confirm') !== '1') {
            url.searchParams.set('confirm', '1');
            return Response.redirect(url.href, 302);
        }
        return (await caches.open(CACHE_PAGES).then((c) => c.match(SHELL_URL, { ignoreVary: true }))) || (await caches.match(OFFLINE_URL, { ignoreVary: true })) || Response.error();
    }
}

async function page(event) {
    try {
        const preloaded = await event.preloadResponse;
        return preloaded || await fetch(event.request);
    } catch {
        return (await caches.match(OFFLINE_URL, { ignoreVary: true })) || Response.error();
    }
}

// ASP.NET Core's MapStaticAssets serves fingerprinted URLs such as /js/app/main.y3nuw7yc40.js (immutable).
const FINGERPRINT = /\.[a-z0-9]{10}(\.[a-z0-9]+)$/;

/**
 * Static files are precached per version under their plain paths. Fingerprinted URLs are immutable, so an exact
 * cached copy is always right; otherwise they come from the network (and are cached), and only when offline do we
 * fall back to the precached plain file. Vary is ignored because the server varies on Accept-Encoding but entries
 * were stored under plain URLs.
 */
async function staticAsset(request) {
    const cache = await caches.open(CACHE_STATIC);
    const url = new URL(request.url);
    const fingerprinted = FINGERPRINT.test(url.pathname);
    const cached = await cache.match(request, { ignoreSearch: !fingerprinted, ignoreVary: true });
    if (cached) return cached;
    try {
        const res = await fetch(request);
        if (res.ok && res.type === 'basic' && /\.(css|js|woff2?|png|svg|ico|webmanifest|jpe?g|webp)$/i.test(url.pathname)) {
            cache.put(request, res.clone());
        }
        return res;
    } catch {
        if (fingerprinted) {
            const plain = await cache.match(url.origin + url.pathname.replace(FINGERPRINT, '$1'), { ignoreSearch: true, ignoreVary: true });
            if (plain) return plain;
        }
        return Response.error();
    }
}

/**
 * Attachments (images and other files) never change once uploaded: cache first, then ones still waiting to upload,
 * then the network. Local copies get the same headers as the server's, so a file is always a download.
 */
async function attachment(event, url) {
    const request = event.request;
    // A navigation (a download) may have a preload request in flight; let it settle whichever answer is used.
    const preload = request.mode === 'navigate' ? Promise.resolve(event.preloadResponse).catch(() => undefined) : Promise.resolve();
    event.waitUntil(preload);

    const cache = await caches.open(CACHE_ATTACHMENTS);
    const key = url.pathname;
    const cached = await cache.match(key, { ignoreVary: true });
    if (cached) return cached;

    try {
        const id = key.split('/').pop();
        const local = await SN.db.get('attachments', id);
        if (local && local.blob) return new Response(local.blob, { headers: SN.util.attachmentHeaders(local) });
    } catch { /* not available locally */ }

    try {
        const res = (await preload) || await fetch(request);
        if (res.ok) await cache.put(key, res.clone());
        return res;
    } catch {
        if (request.mode === 'navigate') return (await caches.match(OFFLINE_URL, { ignoreVary: true })) || Response.error();
        return new Response(PLACEHOLDER_IMAGE, { headers: { 'Content-Type': 'image/svg+xml' } });
    }
}

// ------------------------------------------------------------------ Background Sync
self.addEventListener('sync', (event) => {
    if (event.tag === 'sn-sync') event.waitUntil(backgroundSync());
});

self.addEventListener('periodicsync', (event) => {
    if (event.tag === 'sn-periodic-sync') event.waitUntil(backgroundSync());
});

async function backgroundSync() {
    const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    if (windows.length) {
        // An open window syncs itself (it also refreshes its UI).
        windows.forEach((w) => w.postMessage({ type: 'sync-requested' }));
        return;
    }
    try {
        await SN.sync.run();
    } catch (e) {
        // Re-throwing tells the browser to retry later; only worth it when we were offline.
        if (e && e.code === 'offline') throw e;
    }
}

// ------------------------------------------------------------------ Reminders (Web Push)
const HOUR_MS = 60 * 60 * 1000;
const NOTIFICATION_ICON = '/icons/icon-192.png';

self.addEventListener('push', (event) => {
    event.waitUntil(showPush(event.data));
});

async function showPush(message) {
    let data = {};
    try { data = message ? message.json() : {}; } catch { /* not JSON: show a generic notification */ }
    let userId = null;
    try { userId = await SN.db.getMeta('userId'); } catch { /* storage unavailable */ }
    // Messages for another account that used this browser never show its notes.
    const isPrivate = !!data.private || !data.userId || data.userId !== userId;

    if (data.type === 'test') {
        await self.registration.showNotification(data.title || 'SyncedNotes', {
            body: data.body || 'Notifications are working.', icon: NOTIFICATION_ICON, badge: NOTIFICATION_ICON, tag: 'sn-test',
        });
        return;
    }

    const noteId = typeof data.noteId === 'string' ? data.noteId : null;
    const remindAt = typeof data.remindAt === 'number' ? data.remindAt : Date.now();
    const title = isPrivate ? 'Reminder' : (data.title || 'Untitled note');
    const when = SN.util.formatReminder(remindAt);
    const body = isPrivate
        ? `You have a reminder (${when}). Open SyncedNotes to see it.`
        : (data.body ? `${when} · ${data.body}` : when);
    await self.registration.showNotification(title, {
        body,
        icon: NOTIFICATION_ICON,
        badge: NOTIFICATION_ICON,
        // One notification per note: a later reminder for the same note replaces it.
        tag: noteId ? `sn-reminder-${noteId}` : 'sn-reminder',
        renotify: true,
        requireInteraction: true,
        timestamp: remindAt,
        data: { noteId: isPrivate && data.userId !== userId ? null : noteId, remindAt, userId: data.userId || null },
        // Acting on a note from the notification would bypass the app lock, so private reminders only open the app.
        actions: isPrivate || !noteId ? [] : [
            { action: 'snooze', title: 'Snooze 1 hour' },
            { action: 'done', title: 'Done' },
        ],
    });

    // Bring this device up to date so the note is there when the notification is opened.
    try { await backgroundSync(); } catch { /* retried by the app */ }
}

self.addEventListener('notificationclick', (event) => {
    const notification = event.notification;
    const data = notification.data || {};
    notification.close();
    if (event.action === 'snooze' && data.noteId) {
        event.waitUntil(changeReminder(data.noteId, data.remindAt, Date.now() + HOUR_MS));
    } else if (event.action === 'done' && data.noteId) {
        event.waitUntil(changeReminder(data.noteId, data.remindAt, null));
    } else {
        event.waitUntil(openApp(data.noteId ? `/#/note/${encodeURIComponent(data.noteId)}` : '/'));
    }
});

/** Focuses an open window (asking it to show the note) or opens a new one. */
async function openApp(url) {
    const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
    const target = windows.find((w) => new URL(w.url).origin === self.location.origin);
    if (target) {
        const match = /#\/note\/([^/?#]+)/.exec(url);
        if (match) target.postMessage({ type: 'open-note', id: decodeURIComponent(match[1]) });
        try { await target.focus(); } catch { /* focus needs a user gesture on some browsers */ }
        return;
    }
    await self.clients.openWindow(url);
}

/**
 * Snooze or Done from a notification: changes the reminder in the local store, the way the app does, and syncs.
 * Nothing changes if the reminder was moved or cleared elsewhere since the notification was shown.
 */
async function changeReminder(noteId, shownRemindAt, remindAt) {
    const current = async () => {
        const note = await SN.db.get('notes', noteId);
        return note && !note.deleted && note.remindAt === shownRemindAt ? note : null;
    };
    if (!await current()) {
        // This device may not have the note, or the reminder, yet.
        try { await SN.sync.run(); } catch { /* offline or locked */ }
        if (!await current()) return;
    }
    let changed = false;
    await SN.db.tx('notes', 'readwrite', (s) => {
        const req = s.notes.get(noteId);
        req.onsuccess = () => {
            const rec = req.result;
            if (!rec || rec.deleted || rec.remindAt !== shownRemindAt) return;
            rec.remindAt = remindAt;
            rec.dirty = Array.from(new Set([...(rec.dirty || []), 'remindAt']));
            rec.lv = (rec.lv || 0) + 1;
            s.notes.put(rec);
            changed = true;
        };
    });
    if (!changed) return;
    try { new BroadcastChannel('syncednotes').postMessage({ type: 'changed' }); } catch { /* no open windows */ }
    try {
        await backgroundSync();
    } catch {
        // Offline: the browser syncs once a connection is back.
        try { if (self.registration.sync) await self.registration.sync.register('sn-sync'); } catch { /* unsupported */ }
    }
}

// The push service replaced or expired this browser's subscription: register the new one.
self.addEventListener('pushsubscriptionchange', (event) => {
    event.waitUntil((async () => {
        const previousId = await SN.db.getMeta('pushSubscriptionId');
        if (!previousId) return; // notifications weren't turned on for this account
        let subscription = event.newSubscription;
        if (!subscription) {
            const key = event.oldSubscription && event.oldSubscription.options && event.oldSubscription.options.applicationServerKey;
            if (!key) return;
            subscription = await self.registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
        }
        const name = (await SN.db.getMeta('pushDeviceName')) || 'Browser';
        try {
            const saved = await SN.sync.request('POST', '/api/push/subscriptions', { ...subscription.toJSON(), name });
            await SN.db.setMeta('pushSubscriptionId', saved.id);
            if (saved.id !== previousId) await SN.sync.request('DELETE', `/api/push/subscriptions/${previousId}`).catch(() => { });
        } catch { /* the app registers it again when it next starts */ }
    })());
});

// ------------------------------------------------------------------ Messages from the page
self.addEventListener('message', (event) => {
    const data = event.data || {};
    if (data.type === 'SKIP_WAITING') {
        self.skipWaiting();
    } else if (data.type === 'CLEAR_USER_DATA') {
        event.waitUntil(Promise.all([caches.delete(CACHE_PAGES), caches.delete(CACHE_ATTACHMENTS)]));
    } else if (data.type === 'GET_VERSION' && event.source) {
        event.source.postMessage({ type: 'VERSION', version: SN_VERSION });
    }
});
