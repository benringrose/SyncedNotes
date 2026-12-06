/* SyncedNotes – a note shared through a read-only public link (Pages/PublicNote.cshtml).
   Renders the note with the app's own Markdown pipeline (marked + DOMPurify + highlight.js), then adapts it for
   visitors: images and files load through the link, links to the owner's other notes become plain text and tasks can't
   be ticked. */
(function ($) {
    'use strict';

    function render() {
        const article = document.getElementById('publicNote');
        const source = document.getElementById('noteSource');
        if (!article || !source || !window.SN || !SN.markdown) return;
        const base = `/s/${encodeURIComponent(article.getAttribute('data-token') || '')}`;

        // Build the content in an inert template first, so images never request the app's own URLs
        // (/attachments/… needs the owner's session) before they are pointed at the link.
        const tpl = document.createElement('template');
        tpl.innerHTML = SN.markdown.render(source.textContent);
        const content = tpl.content;

        const throughLink = (url) => `${base}/attachments/${encodeURIComponent(url.slice('/attachments/'.length).split(/[?#]/)[0])}`;
        content.querySelectorAll('img[src^="/attachments/"]').forEach((img) => img.setAttribute('src', throughLink(img.getAttribute('src'))));
        content.querySelectorAll('a[href^="/attachments/"]').forEach((a) => {
            a.setAttribute('href', throughLink(a.getAttribute('href')));
            SN.markdown.enhanceFileLink(a); // a download chip, as in the app
        });
        content.querySelectorAll('a[data-wikilink]').forEach((a) => {
            const span = document.createElement('span');
            span.className = 'wikilink';
            span.textContent = a.textContent;
            a.replaceWith(span);
        });
        content.querySelectorAll('input[data-task]').forEach((box) => { box.disabled = true; });
        content.querySelectorAll('table').forEach((table) => {
            const wrap = document.createElement('div');
            wrap.className = 'table-wrap';
            table.replaceWith(wrap);
            wrap.appendChild(table);
        });

        const body = document.getElementById('noteBody');
        body.replaceChildren(content);
        body.hidden = false;
        source.hidden = true;

        const time = document.getElementById('publicUpdated');
        const ms = time && Date.parse(time.getAttribute('datetime'));
        if (ms) time.textContent = SN.util.formatDateTime(ms);
    }

    async function copyText(text) {
        try {
            await navigator.clipboard.writeText(text);
            return true;
        } catch {
            return false;
        }
    }

    $(function () {
        try {
            render();
        } catch (e) {
            // The plain-text Markdown stays visible.
            console.error(e);
        }

        $('#noteBody').on('click', '[data-copy-code]', async function () {
            const $btn = $(this);
            if (await copyText($btn.closest('.code-block').find('pre code').text())) {
                $btn.html('<i class="bi bi-check2"></i> Copied');
                setTimeout(() => $btn.html('<i class="bi bi-clipboard"></i> Copy'), 1500);
            }
        });

        const $theme = $('#btnPublicTheme');
        const themeTitle = () => $theme.attr('title', `Theme: ${window.SNTheme.label()}`);
        themeTitle();
        $theme.prop('hidden', false).on('click', () => { window.SNTheme.cycle(); themeTitle(); });
    });
})(jQuery);
