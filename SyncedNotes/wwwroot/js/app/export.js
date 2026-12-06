/* SyncedNotes – exports a note or a binder as a self-contained HTML file, or as a PDF through the print dialog.
   Notes are rendered by the same Markdown pipeline as the preview (marked + DOMPurify + highlight.js), so code
   keeps its highlighting, and styled by css/export.css. Everything happens on the device, so it works offline. */
(function () {
    'use strict';
    const { util, store, ui } = SN;
    const esc = util.escapeHtml;

    // The HTML file needs no scripts and nothing from the network except images that were already external.
    const FILE_CSP = "default-src 'none'; img-src data: https: http:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'";
    const ATTACHMENT_SRC = /^\/attachments\/([0-9a-f-]{36})(?:[?#].*)?$/i;
    const ROOT_RELATIVE = /^\/(?!\/)/;

    const titleOf = (n) => n.title || util.deriveTitle(n.content) || 'Untitled';
    const fileBase = (title) => util.safeFileName(title, 'Untitled');
    const plural = (n, word) => `${n} ${word}${n === 1 ? '' : 's'}`;
    const isoDate = (ms) => new Date(ms).toISOString();
    const shortDate = (ms) => new Date(ms).toLocaleDateString(undefined, { dateStyle: 'medium' });
    const emoji = (icon) => (icon && !icon.startsWith('bi-') ? `<span class="sn-emoji" aria-hidden="true">${esc(icon)}</span>` : '');

    /** An error whose message is meant for the user (shown as a warning instead of a generic failure). */
    function notice(message) {
        const e = new Error(message);
        e.userFacing = true;
        return e;
    }

    // ------------------------------------------------------------------ What to export
    /** target: { noteId } or { binderId }. A binder exports the notes its list shows, in the same order. */
    function collect(target) {
        if (target.noteId) {
            const note = store.getNote(target.noteId);
            if (!note) throw notice('That note no longer exists.');
            return { title: titleOf(note), notes: [note], binder: null };
        }
        const binder = store.getBinder(target.binderId);
        if (!binder) throw notice('That binder no longer exists.');
        const notes = store.notesInView({ type: 'binder', id: binder.id });
        if (!notes.length) throw notice(`“${binder.name}” has no notes to export.`);
        return { title: binder.name, notes, binder };
    }

    // ------------------------------------------------------------------ Images
    const toDataUrl = (blob) => new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve(reader.result);
        reader.onerror = () => reject(reader.error);
        reader.readAsDataURL(blob);
    });

    /** An image from this device (it may not be uploaded yet), or else through the service worker's cache. */
    async function attachmentBlob(id) {
        try {
            const local = await SN.db.get('attachments', id);
            if (local && local.blob) return local.blob;
        } catch { /* not stored locally */ }
        try {
            const res = await fetch(`/attachments/${encodeURIComponent(id)}`, { credentials: 'same-origin' });
            if (res.ok) return await res.blob();
        } catch { /* offline and not cached */ }
        return null;
    }

    /** Resolves each image once per export: as a data: URL (HTML files) or an object URL (printing). */
    function imageResolver(mode) {
        const cache = new Map();
        const objectUrls = [];
        const resolve = (id) => {
            if (!cache.has(id)) {
                cache.set(id, attachmentBlob(id).then(async (blob) => {
                    if (!blob) return null;
                    if (mode === 'inline') return toDataUrl(blob);
                    const url = URL.createObjectURL(blob);
                    objectUrls.push(url);
                    return url;
                }).catch(() => null));
            }
            return cache.get(id);
        };
        return { resolve, objectUrls };
    }

    // ------------------------------------------------------------------ Rendering
    /** The note id an in-app link points to (#/note/<id>, with or without this server's address), or null. */
    function appNoteId(href) {
        let path = href;
        if (path.startsWith(location.origin)) path = path.slice(location.origin.length);
        const m = /^\/?#\/note\/([0-9a-f-]{36})$/i.exec(path);
        return m ? m[1].toLowerCase() : null;
    }

    /** Adapts rendered Markdown for a document that lives outside the app. */
    async function prepareContent(root, ctx) {
        const doc = root.ownerDocument;
        root.querySelectorAll('.code-copy').forEach((button) => button.remove());

        root.querySelectorAll('input[data-task]').forEach((box) => {
            box.removeAttribute('data-task');
            box.setAttribute('disabled', '');
            box.setAttribute('aria-label', box.hasAttribute('checked') ? 'Done' : 'Not done');
        });

        // Wiki links jump to the note when it's in this export, and are plain text otherwise.
        root.querySelectorAll('a[data-wikilink]').forEach((a) => {
            const linked = store.findNoteByTitle(a.getAttribute('data-wikilink'));
            const anchor = linked && ctx.anchors.get(linked.id.toLowerCase());
            if (anchor) {
                a.setAttribute('href', `#${anchor}`);
                a.removeAttribute('data-wikilink');
            } else {
                const span = doc.createElement('span');
                span.className = 'wikilink missing';
                span.textContent = a.textContent;
                a.replaceWith(span);
            }
        });

        root.querySelectorAll('a[href]').forEach((a) => {
            const href = a.getAttribute('href');
            const anchor = ctx.anchors.get(appNoteId(href));
            if (anchor) {
                a.setAttribute('href', `#${anchor}`);
                a.removeAttribute('target');
                a.removeAttribute('rel');
            } else if (href.startsWith('#/')) {
                a.setAttribute('href', `${location.origin}/${href}`);
            } else if (ROOT_RELATIVE.test(href)) {
                a.setAttribute('href', location.origin + href);
            }
        });

        const pending = [];
        root.querySelectorAll('img').forEach((img) => {
            // Lazy images in a hidden print container might never load.
            img.removeAttribute('loading');
            img.removeAttribute('decoding');
            const src = img.getAttribute('src') || '';
            const m = ATTACHMENT_SRC.exec(src);
            if (m) {
                pending.push(ctx.images.resolve(m[1]).then((url) => img.setAttribute('src', url || location.origin + src)));
            } else if (ROOT_RELATIVE.test(src)) {
                img.setAttribute('src', location.origin + src);
            }
        });

        root.querySelectorAll('table').forEach((table) => {
            const wrap = doc.createElement('div');
            wrap.className = 'table-wrap';
            table.replaceWith(wrap);
            wrap.appendChild(table);
        });

        await Promise.all(pending);
    }

    function noteMeta(note, inBinder) {
        const parts = [];
        const binder = !inBinder && note.binderId ? store.getBinder(note.binderId) : null;
        if (binder) parts.push(`<span class="sn-binder">${esc(binder.name)}</span>`);
        if (note.tags && note.tags.length) {
            parts.push(`<span class="sn-tags">${note.tags.map((t) => `<span class="sn-tag">#${esc(t)}</span>`).join('')}</span>`);
        }
        if (note.updatedAt) parts.push(`<span>Edited <time datetime="${isoDate(note.updatedAt)}">${esc(util.formatDateTime(note.updatedAt))}</time></span>`);
        return parts.length ? `<div class="sn-meta">${parts.join('')}</div>` : '';
    }

    function coverHtml(subject, anchors) {
        const b = subject.binder;
        const now = Date.now();
        const toc = subject.notes.map((n) =>
            `<li><a href="#${anchors.get(n.id.toLowerCase())}">${esc(titleOf(n))}</a>` +
            `<span class="sn-toc-date">${esc(shortDate(n.updatedAt || n.createdAt || now))}</span></li>`).join('\n');
        return `<header class="sn-cover">
<h1 class="sn-doc-title">${emoji(b.icon)}${esc(b.name)}</h1>
<div class="sn-meta"><span>${plural(subject.notes.length, 'note')}</span><span>Exported <time datetime="${isoDate(now)}">${esc(shortDate(now))}</time></span></div>
<nav class="sn-toc" aria-labelledby="sn-toc-heading"><h2 id="sn-toc-heading">Contents</h2>
<ol>
${toc}
</ol></nav>
</header>`;
    }

    /** Renders the notes into the body of an export document. mode: 'inline' (HTML file) or 'object' (printing). */
    async function build(target, mode) {
        const subject = collect(target);
        const inBinder = !!subject.binder;
        const anchors = new Map(subject.notes.map((n) => [n.id.toLowerCase(), `note-${n.id}`]));
        const images = imageResolver(mode);
        const ctx = { anchors, images };

        const articles = [];
        for (const note of subject.notes) {
            // A template's content is inert: nothing loads while the HTML is being adapted.
            const tpl = document.createElement('template');
            tpl.innerHTML = SN.markdown.render(note.content || '');
            await prepareContent(tpl.content, ctx);
            const heading = inBinder ? 'h2' : 'h1';
            articles.push(`<article class="sn-note" id="${anchors.get(note.id.toLowerCase())}">
<header class="sn-note-header">
<${heading} class="sn-note-title">${emoji(note.icon)}${esc(titleOf(note))}</${heading}>
${noteMeta(note, inBinder)}
</header>
<div class="sn-content">
${tpl.innerHTML}
</div>
</article>`);
        }

        const body = `<main class="sn-doc">
${inBinder ? coverHtml(subject, anchors) + '\n' : ''}${articles.join('\n')}
</main>`;
        return { title: subject.title, body, objectUrls: images.objectUrls };
    }

    // ------------------------------------------------------------------ HTML file
    let stylesheetText = null;

    /** The text of css/export.css (cached by the service worker), or the rules the page already loaded. */
    async function stylesheet() {
        if (stylesheetText) return stylesheetText;
        const link = document.getElementById('exportCss');
        try {
            const res = await fetch(link ? link.href : '/css/export.css', { credentials: 'same-origin' });
            if (res.ok) return (stylesheetText = await res.text());
        } catch { /* offline without a service worker */ }
        try {
            if (link && link.sheet) return (stylesheetText = Array.from(link.sheet.cssRules, (r) => r.cssText).join('\n'));
        } catch { /* rules not readable */ }
        throw new Error('The export styles could not be loaded.');
    }

    function htmlFile(doc, css) {
        return `<!DOCTYPE html>
<html lang="${esc(document.documentElement.lang || 'en')}">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="color-scheme" content="light dark">
<meta http-equiv="Content-Security-Policy" content="${FILE_CSP}">
<meta name="generator" content="SyncedNotes">
<title>${esc(doc.title)}</title>
<style>
${css.replace(/<\/style/gi, '<\\/style')}
</style>
</head>
<body class="sn-export">
${doc.body}
</body>
</html>
`;
    }

    // ------------------------------------------------------------------ Printing (and so PDF)
    // The export is printed from #snPrintRoot in this page; app.css hides everything else on paper. Printing the
    // page itself, rather than an iframe, works in every browser, including iOS where frames can't be printed alone.
    const printing = { root: null, urls: [], title: null, active: false, listeners: null };

    function cleanUpPrint() {
        if (printing.listeners) printing.listeners.abort();
        if (printing.root) printing.root.remove();
        document.body.classList.remove('sn-printing');
        printing.urls.forEach((url) => URL.revokeObjectURL(url));
        if (printing.title !== null) document.title = printing.title;
        Object.assign(printing, { root: null, urls: [], title: null, active: false, listeners: null });
    }

    // Printing from the browser's own menu prints the open note as before, without a leftover export.
    window.addEventListener('beforeprint', () => { if (!printing.active) cleanUpPrint(); });
    window.addEventListener('afterprint', () => { if (printing.active) cleanUpPrint(); });

    function mount(doc) {
        cleanUpPrint();
        const root = document.createElement('div');
        root.id = 'snPrintRoot';
        root.className = 'sn-export';
        root.innerHTML = doc.body;
        document.body.appendChild(root);
        document.body.classList.add('sn-printing');
        printing.root = root;
        printing.urls = doc.objectUrls;
        return root;
    }

    function imagesLoaded(root, timeout) {
        const waits = Array.from(root.querySelectorAll('img')).filter((img) => !img.complete).map((img) => new Promise((resolve) => {
            img.addEventListener('load', resolve, { once: true });
            img.addEventListener('error', resolve, { once: true });
        }));
        return Promise.race([Promise.all(waits), util.sleep(timeout)]);
    }

    const nextFrame = () => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));

    async function startPrint(doc) {
        // Browsers suggest the page title as the PDF's file name.
        printing.title = document.title;
        document.title = fileBase(doc.title);
        printing.active = true;
        await nextFrame();
        window.print();
        // Most browsers block in print() and have already cleaned up through afterprint. If one returns early and
        // never reports the end, clean up once the user is back in the app.
        if (printing.active) {
            printing.listeners = new AbortController();
            const opts = { capture: true, once: true, signal: printing.listeners.signal };
            window.addEventListener('pointerdown', cleanUpPrint, opts);
            window.addEventListener('keydown', cleanUpPrint, opts);
        }
    }

    // ------------------------------------------------------------------ Running an export
    let busy = false;

    /** Runs prepare() with a progress toast if it's slow, then the function it returns (download or print). */
    async function task(prepare) {
        if (busy) return;
        busy = true;
        let progress = null;
        const timer = setTimeout(() => { progress = ui.toast('Preparing the export…', { icon: 'hourglass-split', timeout: 0 }); }, 400);
        let finish = null;
        try {
            if (SN.editor) await SN.editor.flush();
            finish = await prepare();
        } catch (e) {
            cleanUpPrint();
            if (!e.userFacing) console.error(e);
            ui.toast(e.userFacing ? e.message : `The export failed. ${e.message || ''}`.trim(), { type: e.userFacing ? 'warning' : 'danger' });
        } finally {
            clearTimeout(timer);
            if (progress) progress.close();
            busy = false;
        }
        if (finish) await finish();
    }

    /** Downloads a self-contained .html file: styles and images included, no scripts. */
    function html(target) {
        return task(async () => {
            const [doc, css] = await Promise.all([build(target, 'inline'), stylesheet()]);
            return () => ui.download(`${fileBase(doc.title)}.html`, htmlFile(doc, css), 'text/html;charset=utf-8');
        });
    }

    /** Opens the print dialog for the export. With pdf, a hint says to choose "Save as PDF". */
    function print(target, opts) {
        return task(async () => {
            const doc = await build(target, 'object');
            await imagesLoaded(mount(doc), 10000);
            return () => {
                if (opts && opts.pdf) ui.toast('Choose “Save as PDF” in the print dialog to save the file.', { icon: 'filetype-pdf', timeout: 8000 });
                return startPrint(doc);
            };
        });
    }

    SN.exporter = {
        html,
        pdf: (target) => print(target, { pdf: true }),
        print: (target) => print(target),
    };
})();
