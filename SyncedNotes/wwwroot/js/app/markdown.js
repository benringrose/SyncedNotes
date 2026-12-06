/* SyncedNotes – Markdown rendering (marked + DOMPurify + highlight.js). */
(function () {
    'use strict';
    const esc = SN.util.escapeHtml;

    const LANGUAGE_ALIASES = {
        cs: 'csharp', 'c#': 'csharp', razor: 'xml', cshtml: 'xml', html: 'xml', vue: 'xml', svg: 'xml',
        js: 'javascript', jsx: 'javascript', mjs: 'javascript', ts: 'typescript', tsx: 'typescript',
        py: 'python', rb: 'ruby', sh: 'bash', zsh: 'bash', shell: 'bash', console: 'bash',
        ps: 'powershell', ps1: 'powershell', pwsh: 'powershell', yml: 'yaml', md: 'markdown',
        docker: 'dockerfile', 'c++': 'cpp', kt: 'kotlin', rs: 'rust', golang: 'go', tsql: 'sql', mssql: 'sql',
        jsonc: 'json', toml: 'ini', conf: 'ini', text: 'plaintext', txt: 'plaintext', proto: 'protobuf',
    };

    /** Languages offered in the toolbar's code block menu. */
    const LANGUAGE_MENU = [
        ['csharp', 'C#'], ['javascript', 'JavaScript'], ['typescript', 'TypeScript'], ['sql', 'SQL'],
        ['json', 'JSON'], ['xml', 'HTML / XML'], ['css', 'CSS'], ['bash', 'Bash'], ['powershell', 'PowerShell'],
        ['python', 'Python'], ['java', 'Java'], ['go', 'Go'], ['rust', 'Rust'], ['cpp', 'C++'],
        ['yaml', 'YAML'], ['markdown', 'Markdown'], ['dockerfile', 'Dockerfile'], ['diff', 'Diff'], ['plaintext', 'Plain text'],
    ];

    const highlightCache = new Map();

    function resolveLanguage(lang) {
        const l = String(lang || '').trim().toLowerCase().split(/[\s{]/)[0];
        if (!l) return null;
        const name = LANGUAGE_ALIASES[l] || l;
        return window.hljs && hljs.getLanguage(name) ? name : null;
    }

    function highlight(code, language) {
        const key = `${language}\u0000${code}`;
        const cached = highlightCache.get(key);
        if (cached !== undefined) return cached;
        let html;
        try {
            html = language && language !== 'plaintext' ? hljs.highlight(code, { language, ignoreIllegals: true }).value : esc(code);
        } catch {
            html = esc(code);
        }
        if (highlightCache.size > 400) highlightCache.clear();
        highlightCache.set(key, html);
        return html;
    }

    const wikilink = {
        name: 'wikilink',
        level: 'inline',
        start(src) { const i = src.indexOf('[['); return i < 0 ? undefined : i; },
        tokenizer(src) {
            const m = /^\[\[([^\]\n|]{1,200})(?:\|([^\]\n]{1,200}))?\]\]/.exec(src);
            if (m) return { type: 'wikilink', raw: m[0], target: m[1].trim(), text: (m[2] || m[1]).trim() };
            return undefined;
        },
        renderer(token) {
            return `<a href="#" class="wikilink" data-wikilink="${esc(token.target)}">${esc(token.text)}</a>`;
        },
    };

    const md = new marked.Marked({ gfm: true, breaks: false });
    md.use({
        extensions: [wikilink],
        renderer: {
            checkbox(token) {
                return `<input type="checkbox" data-task="1"${token.checked ? ' checked' : ''} aria-label="Toggle task">`;
            },
            listitem(item) {
                if (!item.task) return false;
                return `<li class="task-list-item${item.checked ? ' done' : ''}">${this.parser.parse(item.tokens)}</li>\n`;
            },
            code(token) {
                const language = resolveLanguage(token.lang);
                const label = (token.lang || '').trim().split(/\s/)[0] || 'text';
                const body = highlight(token.text, language);
                return `<div class="code-block"><div class="code-head"><span>${esc(label)}</span>` +
                    `<button type="button" class="code-copy" data-copy-code><i class="bi bi-clipboard"></i> Copy</button></div>` +
                    `<pre><code class="hljs${language ? ' language-' + esc(language) : ''}">${body}</code></pre></div>\n`;
            },
        },
    });

    const PURIFY_CONFIG = {
        USE_PROFILES: { html: true },
        ADD_ATTR: ['target', 'data-task', 'data-wikilink', 'data-copy-code'],
        FORBID_TAGS: ['style', 'form', 'textarea', 'select', 'option', 'iframe', 'object', 'embed', 'base', 'meta', 'link'],
        FORBID_ATTR: ['style'],
        ALLOW_DATA_ATTR: false,
    };

    if (window.DOMPurify && !DOMPurify._snHooked) {
        DOMPurify._snHooked = true;
        DOMPurify.addHook('uponSanitizeElement', (node, data) => {
            // Only our own task-list checkboxes may survive as inputs.
            if (data.tagName === 'input' && (node.getAttribute('type') !== 'checkbox' || !node.hasAttribute('data-task'))) {
                node.parentNode && node.parentNode.removeChild(node);
            }
        });
        DOMPurify.addHook('afterSanitizeAttributes', (node) => {
            if (node.tagName === 'A' && node.getAttribute('href')) {
                const href = node.getAttribute('href');
                if (/^https?:\/\//i.test(href) && !href.startsWith(location.origin)) {
                    node.setAttribute('target', '_blank');
                    node.setAttribute('rel', 'noopener noreferrer');
                }
            }
            if (node.tagName === 'IMG') {
                node.setAttribute('loading', 'lazy');
                node.setAttribute('decoding', 'async');
            }
        });
    }

    function render(src) {
        if (!src) return '';
        let html;
        try {
            html = md.parse(String(src));
        } catch (e) {
            console.error(e);
            html = `<pre>${esc(src)}</pre>`;
        }
        return DOMPurify.sanitize(html, PURIFY_CONFIG);
    }

    const FILE_ICONS = [
        [/^pdf$/, 'pdf'],
        [/^(docx?|odt|rtf|pages)$/, 'word'],
        [/^(xlsx?|xlsm|ods|csv|tsv|numbers)$/, 'excel'],
        [/^(pptx?|odp|key)$/, 'ppt'],
        [/^(zip|7z|rar|gz|tgz|bz2|xz|tar)$/, 'zip'],
        [/^(mp3|wav|flac|m4a|aac|ogg|oga|opus|wma)$/, 'music'],
        [/^(mp4|m4v|mov|mkv|webm|avi|wmv)$/, 'play'],
        [/^(png|jpe?g|gif|webp|bmp|avif|heic|heif|tiff?|svg|ico)$/, 'image'],
        [/^(txt|md|markdown|log|ini|cfg)$/, 'text'],
        [/^(json|xml|html?|css|js|ts|cs|sql|ps1|sh|py|java|go|rs|ya?ml)$/, 'code'],
    ];

    /** The Bootstrap Icons class for a file, chosen by its extension. */
    function fileIcon(name) {
        const m = /\.([a-z0-9]{1,8})$/i.exec(String(name || '').trim());
        const ext = m ? m[1].toLowerCase() : '';
        const hit = FILE_ICONS.find(([re]) => re.test(ext));
        return hit ? `bi-file-earmark-${hit[1]}` : 'bi-file-earmark';
    }

    const attachmentId = (url) => url.split('/').pop().split(/[?#]/)[0];
    const SIZE_TITLE = /^\d[\d.,]*\s?(B|KB|MB|GB)$/;

    /**
     * Links to attachments are files other than images (PDFs, documents and so on): they become download chips with an
     * icon and the size from the link's title. Files not uploaded yet download from this device. Also used by the
     * shared-note page, which has no copies on the device.
     */
    function enhanceFileLink(a) {
        if (a.classList.contains('attachment-link') || a.querySelector('img')) return;
        const local = SN.attachments ? SN.attachments.local(attachmentId(a.getAttribute('href'))) : null;
        const name = a.textContent.trim() || (local && local.name) || 'file';
        const size = SIZE_TITLE.test(a.title || '') ? a.title : '';
        if (local) {
            a.href = local.url;
            a.setAttribute('download', local.name);
        } else {
            // An empty download attribute keeps the name the server sends.
            a.setAttribute('download', '');
        }
        a.classList.add('attachment-link');
        a.title = size ? `Download ${name} (${size})` : `Download ${name}`;
        if (!a.textContent.trim()) a.append(name);
        const icon = document.createElement('i');
        icon.className = `bi ${fileIcon(name)}`;
        icon.setAttribute('aria-hidden', 'true');
        a.prepend(icon);
        if (size) {
            const meta = document.createElement('span');
            meta.className = 'attachment-size';
            meta.textContent = size;
            a.append(meta);
        }
    }

    /** Post-render touches that need the live DOM (local images, attachment links, wiki links, tables). */
    function enhance(container) {
        container.querySelectorAll('img[src^="/attachments/"]').forEach((img) => {
            const local = SN.attachments.localUrl(attachmentId(img.getAttribute('src')));
            if (local) img.src = local;
        });
        container.querySelectorAll('a[href^="/attachments/"]').forEach(enhanceFileLink);
        container.querySelectorAll('a[data-wikilink]').forEach((a) => {
            const note = SN.store.findNoteByTitle(a.getAttribute('data-wikilink'));
            if (note) {
                a.setAttribute('href', `#/note/${note.id}`);
                a.title = note.title;
            } else {
                a.classList.add('missing');
                a.title = 'Create this note';
            }
        });
        container.querySelectorAll('table').forEach((t) => {
            if (t.parentElement && t.parentElement.classList.contains('table-wrap')) return;
            const wrap = document.createElement('div');
            wrap.className = 'table-wrap';
            t.parentNode.insertBefore(wrap, t);
            wrap.appendChild(t);
        });
        let i = 0;
        container.querySelectorAll('input[data-task]').forEach((box) => { box.dataset.index = String(i++); });
    }

    const TASK_LINE = /^(\s*(?:>\s*)*(?:[-*+]|\d+[.)])\s+\[)([ xX])(\].*)$/;

    /** Toggles the n-th task checkbox in the Markdown source (skipping fenced code blocks). */
    function toggleTask(src, index) {
        const lines = String(src).split('\n');
        let fence = null, n = 0;
        for (let i = 0; i < lines.length; i++) {
            const fm = /^\s*(```+|~~~+)/.exec(lines[i]);
            if (fm) {
                if (!fence) fence = fm[1][0];
                else if (fm[1][0] === fence) fence = null;
                continue;
            }
            if (fence) continue;
            const m = TASK_LINE.exec(lines[i]);
            if (!m) continue;
            if (n === index) {
                lines[i] = m[1] + (m[2] === ' ' ? 'x' : ' ') + m[3];
                return lines.join('\n');
            }
            n++;
        }
        return src;
    }

    /** True when pos is inside a fenced code block (``` or ~~~), judged by the lines before pos. */
    function inFence(src, pos) {
        let fence = null;
        const lines = String(src).slice(0, pos).split('\n');
        lines.pop();
        for (const line of lines) {
            const m = /^\s*(```+|~~~+)/.exec(line);
            if (!m) continue;
            if (!fence) fence = m[1][0]; else if (m[1][0] === fence) fence = null;
        }
        return !!fence;
    }

    SN.markdown = { render, enhance, enhanceFileLink, toggleTask, resolveLanguage, inFence, LANGUAGE_MENU, LANGUAGE_ALIASES };
})();
