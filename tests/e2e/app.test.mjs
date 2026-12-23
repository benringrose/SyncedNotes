// End-to-end tests for SyncedNotes in Chromium, using a virtual WebAuthn authenticator (real passkey ceremonies).
//
// Start a server with registration open and an empty data folder, e.g.
//   Auth__Registration=Open DataDirectory=/tmp/sn-e2e dotnet run --project SyncedNotes --urls http://localhost:5177
// then:
//   cd tests/e2e && npm install && npx playwright install chromium && npm test
// BASE_URL overrides the server address (default http://localhost:5177).
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { chromium, request } from 'playwright';

const BASE = process.env.BASE_URL || 'http://localhost:5177';
const SHOTS = process.env.SCREENSHOT_DIR || '';
const userName = `e2e-${Date.now()}`;
let browser, context, page;
const pageErrors = [];

const shot = async (name) => {
  if (!SHOTS) return;
  // Let fades and slides (modals, toasts) finish so the picture shows the settled screen.
  await page.evaluate(() => Promise.race([
    Promise.all(document.getAnimations()
      .filter((a) => Number.isFinite(a.effect?.getComputedTiming().endTime))
      .map((a) => a.finished.catch(() => {}))),
    new Promise((resolve) => setTimeout(resolve, 2000))
  ]));
  await page.screenshot({ path: `${SHOTS}/${name}.png` });
};
const noteTitles = () => page.$$eval('#noteList [data-id]', (els) => els.map((e) => e.querySelector('.ni-title, .nc-title').textContent));
const storeNotes = () => page.evaluate(() => Array.from(SN.store.state.notes.values()).filter((n) => !n.deleted));
const serverNotes = () => page.evaluate(async () => (await (await fetch('/api/sync?since=0', { headers: { 'X-SyncedNotes': '1' } })).json()).notes);
const waitForSynced = () => page.waitForFunction(() => SN.syncer.status === 'synced' && SN.syncer.pending === 0, null, { timeout: 15000 });

async function newNote(title, body) {
  await page.keyboard.press('Alt+KeyN');
  await page.waitForFunction(() => document.activeElement && document.activeElement.id === 'noteTitle');
  await page.keyboard.type(title);
  await page.keyboard.press('Enter');
  if (body) await page.keyboard.type(body);
  await page.waitForTimeout(600);
}

async function dragTo(source, target, opts = {}) {
  await source.scrollIntoViewIfNeeded();
  await target.scrollIntoViewIfNeeded();
  const a = await source.boundingBox();
  const b = await target.boundingBox();
  await page.mouse.move(a.x + a.width / 2, a.y + a.height / 2);
  await page.mouse.down();
  await page.mouse.move(a.x + a.width / 2 + 8, a.y + a.height / 2 + 8, { steps: 4 });
  await page.mouse.move(b.x + b.width / 2, b.y + (opts.top ? 4 : b.height / 2), { steps: 20 });
  await page.waitForTimeout(250);
  await page.mouse.up();
  await page.waitForTimeout(500);
}

before(async () => {
  // The full Chromium in new headless mode: the default headless shell has no notifications (used by reminders).
  browser = await chromium.launch({ channel: 'chromium' });
  context = await browser.newContext({ viewport: { width: 1440, height: 900 } });
  page = await context.newPage();
  page.on('pageerror', (e) => pageErrors.push(e.message));
  const cdp = await context.newCDPSession(page);
  await cdp.send('WebAuthn.enable');
  await cdp.send('WebAuthn.addVirtualAuthenticator', {
    options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true },
  });
});

after(async () => { await browser?.close(); });

test('creates an account with a passkey and shows recovery codes', async () => {
  await page.goto(`${BASE}/Account/Register`);
  await page.fill('#userName', userName);
  await page.fill('#displayName', 'E2E Tester');
  await page.click('#btnRegister');
  await page.waitForSelector('#recoveryStep:not(.d-none)');
  assert.equal(await page.locator('#recoveryCodeList li').count(), 10);
  await page.check('#savedCodes');
  await page.click('#btnContinue');
  await page.waitForSelector('#app:not([hidden])');
  await waitForSynced();
  assert.ok((await noteTitles()).includes('Welcome to SyncedNotes'));
  assert.deepEqual(await page.$$eval('#navBinders .label', (e) => e.map((x) => x.textContent)), ['Work', 'Home', 'Business', 'Sport']);
});

test('shows the onboarding tour once to a new account', async () => {
  const step = (id) => page.waitForSelector(`.tour-card[data-step="${id}"]`, { timeout: 10000 });
  await step('welcome');
  assert.ok(await page.evaluate(() => document.activeElement.classList.contains('tour-card')), 'focus moves to the tour');
  await page.keyboard.press('Alt+KeyN');
  assert.equal(await page.evaluate(() => SN.editor.currentId()), null, 'app shortcuts wait while the tour shows');
  await page.keyboard.press('Enter');

  // Binders are highlighted and stay usable.
  await step('binders');
  await page.click('#navBinders a:has-text("Home")');
  assert.equal(await page.evaluate(() => SN.store.state.view.type), 'binder');
  await shot('tour-binders');
  await page.click('.tour-card [data-tour="next"]');

  // The search box is highlighted: typing goes to it, and its filters menu steps the tour aside.
  await step('search');
  await page.click('#searchInput');
  await page.keyboard.type('welcom');
  await page.keyboard.press('ArrowLeft');
  assert.equal(await page.inputValue('#searchInput'), 'welcom');
  assert.equal(await page.evaluate(() => SN.tour.step()), 'search', 'arrow keys in the search box move the caret, not the tour');
  await page.click('#btnSearchFilters');
  await page.waitForSelector('#searchFilterMenu.show');
  assert.equal(await page.isVisible('#tour'), false);
  await page.click('#searchFilterMenu [data-search-insert="is:pinned"]');
  await step('search');
  await page.waitForSelector('#tour', { state: 'visible' });
  assert.equal(await page.inputValue('#searchInput'), 'welcom is:pinned');
  assert.equal(await page.evaluate(() => document.activeElement.id), 'searchInput', 'the search box keeps the focus');
  await page.keyboard.press('Escape'); // the search box's: clears the search
  assert.equal(await page.inputValue('#searchInput'), '');
  assert.equal(await page.evaluate(() => SN.tour.step()), 'search');
  await page.click('.tour-card [data-tour="next"]');

  // Trying the palette hides the tour; closing the palette moves on.
  await step('palette');
  await page.click('.tour-card [data-tour="try"]');
  await page.waitForSelector('#paletteModal.show');
  assert.equal(await page.isVisible('#tour'), false);
  await page.keyboard.press('Escape');
  await step('offline');
  await page.keyboard.press('ArrowRight');
  await step('done');
  await page.click('.tour-card [data-tour="next"]');
  await page.waitForSelector('#tour', { state: 'hidden' });

  // Finished for every device: the preference syncs, and the tour doesn't come back.
  let tour = null;
  for (let i = 0; i < 30 && tour !== 'done'; i++) {
    await page.evaluate(() => SN.syncer.now());
    tour = await page.evaluate(async () => (await (await fetch('/api/sync?since=0', { headers: { 'X-SyncedNotes': '1' } })).json()).preferences.data.tour);
    if (tour !== 'done') await page.waitForTimeout(300);
  }
  assert.equal(tour, 'done');
  await page.reload();
  await page.waitForSelector('#app:not([hidden])');
  await page.waitForTimeout(1500);
  assert.equal(await page.evaluate(() => SN.tour.isOpen()), false);

  // It can be taken again from the palette; Esc closes it.
  await page.keyboard.press('Control+KeyK');
  await page.waitForSelector('#paletteModal.show');
  await page.keyboard.type('>tour');
  await page.keyboard.press('Enter');
  await step('welcome');
  await page.keyboard.press('Escape');
  await page.waitForSelector('#tour', { state: 'hidden' });
  assert.match(await page.textContent('#toasts .msg'), /take the tour any time/);
  await page.click('#toasts .toast-close');
  await page.evaluate(() => SN.app.go({ type: 'all' }));
});

test('writes Markdown with live preview, task lists and syntax highlighting', async () => {
  await newNote('Release checklist', 'Steps for **launch day**\n');
  await page.keyboard.press('Control+Shift+Digit9');
  await page.keyboard.type('Run the tests\nTag the release\n\n');
  await page.click('#mdToolbar [title="Code block"]');
  await page.click('#codeLangMenu [data-lang="csharp"]');
  await page.keyboard.type('var ok = await deploy.RunAsync();');
  await page.waitForTimeout(500);
  const content = await page.inputValue('#noteContent');
  assert.match(content, /- \[ \] Run the tests\n- \[ \] Tag the release\n\n/);
  assert.match(content, /```csharp\nvar ok = await deploy\.RunAsync\(\);\n```/);
  assert.equal(await page.locator('#notePreview input[data-task]').count(), 2);
  assert.ok(await page.locator('#notePreview code.language-csharp .hljs-keyword').count() > 0);
  await page.click('#notePreview input[data-task][data-index="0"]');
  assert.match(await page.inputValue('#noteContent'), /- \[x\] Run the tests/);
  await shot('editor-split');
});

test('undoes and redoes typing word by word', async () => {
  await page.click('#noteContent');
  await page.keyboard.press('Control+End');
  await page.keyboard.type('\nalpha beta');
  const full = await page.inputValue('#noteContent');
  await page.keyboard.press('Control+KeyZ');
  assert.ok((await page.inputValue('#noteContent')).endsWith('alpha'));
  await page.keyboard.press('Control+KeyY');
  assert.equal(await page.inputValue('#noteContent'), full);
});

test('finds and replaces in the editor with Ctrl+F and Ctrl+H', async () => {
  const content = () => page.inputValue('#noteContent');
  const count = () => page.$eval('#findCount', (el) => (el.querySelector('.fc-long') || el).textContent);
  const focused = () => page.evaluate(() => document.activeElement.id);
  await page.click('#noteContent');
  await page.keyboard.press('Control+End');
  await page.keyboard.type('\nship it, then ship the docs');
  const before = await content();
  await page.keyboard.press('Control+Home');

  await page.keyboard.press('Control+KeyF');
  assert.equal(await focused(), 'findInput');
  assert.equal(await page.isVisible('#findReplaceRow'), false);
  await page.keyboard.type('SHIP');
  assert.equal(await count(), '1 of 2');
  assert.equal(await page.locator('#findHighlights mark').count(), 2);
  await page.keyboard.press('Alt+KeyC');
  assert.equal(await count(), 'No results', 'match case');
  await page.keyboard.press('Alt+KeyC');
  await page.keyboard.press('Enter');
  assert.equal(await count(), '2 of 2');

  // Enter in the replace box replaces the selected match and moves on.
  await page.keyboard.press('Control+KeyH');
  assert.equal(await focused(), 'replaceInput');
  await page.keyboard.type('release');
  await page.keyboard.press('Enter');
  assert.ok((await content()).endsWith('\nship it, then release the docs'));
  assert.equal(await count(), '1 of 1');

  // Regular expressions with $1 in the replacement; Replace all is a single undo step.
  await page.keyboard.press('Alt+KeyR');
  await page.fill('#findInput', '(\\w+) it,');
  await page.fill('#replaceInput', '$1 everything,');
  await page.keyboard.press('Control+Alt+Enter');
  assert.ok((await content()).endsWith('\nship everything, then release the docs'));
  await page.keyboard.press('Alt+KeyR');

  await page.keyboard.press('Escape');
  assert.equal(await page.isVisible('#findBar'), false);
  assert.equal(await focused(), 'noteContent');
  await page.keyboard.press('Control+KeyZ');
  await page.keyboard.press('Control+KeyZ');
  assert.equal(await content(), before);
});

test('typewriter scrolling keeps the line being written centred, and the footer shows the reading time', async () => {
  // Short lines that don't wrap, so the caret's line is the number of line breaks before it.
  await newNote('Travel journal');
  const text = Array.from({ length: 60 }, (_, i) => `Day ${i + 1} of the long walk north`).join('\n');
  await page.evaluate((t) => { const ta = document.getElementById('noteContent'); ta.value = t; ta.dispatchEvent(new Event('input')); }, text);
  const caret = () => page.evaluate(() => {
    const ta = document.getElementById('noteContent');
    const cs = getComputedStyle(ta);
    const line = ta.value.slice(0, ta.selectionEnd).split('\n').length - 1;
    const centre = parseFloat(cs.paddingTop) + (line + 0.5) * parseFloat(cs.lineHeight);
    return { fromMiddle: centre - ta.scrollTop - ta.clientHeight / 2, scrollTop: ta.scrollTop };
  });
  const assertCentred = async (when) => {
    await page.waitForTimeout(400); // longer jumps glide
    const { fromMiddle } = await caret();
    assert.ok(Math.abs(fromMiddle) <= 1, `${when}: the caret's line is ${fromMiddle}px from the middle`);
  };
  const isActive = () => page.evaluate(() => SN.typewriter.isActive());

  await page.keyboard.press('Control+End');
  assert.equal(await isActive(), false, 'off outside focus mode by default');
  await page.keyboard.press('Control+Shift+Backslash');
  assert.equal(await isActive(), true, 'on in focus mode');
  await page.keyboard.type(', then home');
  await assertCentred('typing at the end');
  for (let i = 0; i < 10; i++) await page.keyboard.press('ArrowUp');
  await assertCentred('moving up with the arrow keys');
  await page.keyboard.press('Enter');
  await assertCentred('starting a new line');
  await shot('typewriter-focus');

  // Clicking a line doesn't scroll (the text stays under the pointer); typing then brings it to the middle.
  const { scrollTop } = await caret();
  const box = await page.locator('#noteContent').boundingBox();
  await page.mouse.click(box.x + 40, box.y + box.height - 40);
  assert.equal((await caret()).scrollTop, scrollTop);
  await page.keyboard.type('!');
  await assertCentred('typing after a click');

  // The footer and Note info show how long the note takes to read (about 422 words at 238 a minute).
  const footer = page.locator('#wordCount');
  assert.match(await footer.textContent(), /^42\d words · [\d,]+ characters · 2 min read$/);
  assert.match(await footer.locator('.reading-time').getAttribute('title'), /at 238 words a minute/);
  await page.evaluate(() => SN.commands.run('note.info'));
  await page.waitForSelector('#infoModal.show');
  assert.match(await page.textContent('#infoBody'), /Reading time\s*2 min/);
  await page.click('#infoModal .btn-close');
  await page.waitForSelector('#infoModal', { state: 'hidden' });

  // Leaving focus mode turns it off; the palette command turns it on everywhere, or off again.
  await page.keyboard.press('Control+Shift+Backslash');
  assert.equal(await isActive(), false);
  await page.evaluate(() => SN.commands.run('typewriter.toggle'));
  await page.waitForFunction(() => SN.typewriter.isActive());
  assert.equal(await page.evaluate(() => SN.store.state.prefs.typewriter), 'always');
  await page.evaluate(() => SN.commands.run('typewriter.toggle'));
  await page.waitForFunction(() => !SN.typewriter.isActive());
  assert.equal(await page.evaluate(() => SN.store.state.prefs.typewriter), 'off');
  await page.evaluate(() => SN.store.setPrefs({ typewriter: 'focus' }));
});

test('inserts tables, code, checklists and dates with slash commands', async () => {
  const content = () => page.inputValue('#noteContent');
  const menuOpen = () => page.isVisible('#slashMenu');
  const commands = () => page.$$eval('#slashList .si-key', (els) => els.map((e) => e.textContent));
  const selected = () => page.$eval('#noteContent', (t) => t.value.slice(t.selectionStart, t.selectionEnd));
  const today = await page.evaluate(() => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; });
  await newNote('Slash commands');

  // "/" at the start of a line opens the menu, typing filters it and Enter inserts.
  await page.keyboard.type('/');
  assert.equal(await menuOpen(), true);
  assert.deepEqual((await commands()).slice(0, 3), ['/h1', '/h2', '/h3']);
  await shot('slash-menu');
  await page.keyboard.type('tab');
  assert.equal((await commands())[0], '/table');
  await page.keyboard.press('Enter');
  assert.equal(await menuOpen(), false);
  assert.equal(await content(), '| Column 1 | Column 2 | Column 3 |\n| --- | --- | --- |\n|  |  |  |\n|  |  |  |');
  assert.equal(await selected(), 'Column 1');

  // A line command converts the line it's typed on.
  await page.keyboard.press('Control+End');
  await page.keyboard.type('\n\nShip it /todo');
  await page.keyboard.press('Enter');
  assert.ok((await content()).endsWith('\n\n- [ ] Ship it'));

  // On an empty list item, a code block replaces the item (after a blank line). No menu inside code.
  await page.keyboard.press('Enter');
  await page.keyboard.type('/sql');
  await page.keyboard.press('Tab');
  await page.keyboard.type('select 1; -- a /b');
  assert.equal(await menuOpen(), false);
  assert.ok((await content()).endsWith('\n\n- [ ] Ship it\n\n```sql\nselect 1; -- a /b\n```'));

  // A date goes where the command was typed, and undo brings back the typed command.
  await page.keyboard.press('Control+End');
  await page.keyboard.type('\n\nReleased /date');
  await page.keyboard.press('Enter');
  assert.ok((await content()).endsWith(`\n\nReleased ${today}`));
  await page.keyboard.press('Control+KeyZ');
  assert.ok((await content()).endsWith('\n\nReleased /date'));
  await page.keyboard.press('Control+KeyY');
  assert.ok((await content()).endsWith(`\n\nReleased ${today}`));

  // Esc dismisses the menu and stays in the editor; "and/or" and URLs never open it.
  await page.keyboard.type(' /ta');
  assert.equal(await menuOpen(), true);
  await page.keyboard.press('Escape');
  assert.equal(await menuOpen(), false);
  assert.equal(await page.evaluate(() => document.activeElement.id), 'noteContent');
  await page.keyboard.type('ble and/or https://example.com');
  assert.equal(await menuOpen(), false);

  // A lone "/" then Enter is just text; clicking an item inserts it.
  await page.keyboard.type(' /');
  assert.equal(await menuOpen(), true);
  await page.keyboard.press('Enter');
  assert.ok((await content()).endsWith(`Released ${today} /table and/or https://example.com /\n`));
  await page.keyboard.type('/div');
  await page.click('#slashList .slash-item >> nth=0');
  assert.ok((await content()).endsWith('https://example.com /\n\n---\n'));

  // It can be turned off in Settings.
  await page.evaluate(() => SN.store.setPrefs({ slashCommands: false }));
  await page.keyboard.type('/');
  assert.equal(await menuOpen(), false);
  await page.keyboard.press('Backspace');
  await page.evaluate(() => SN.store.setPrefs({ slashCommands: true }));
});

test('pins, archives and undoes note actions', async () => {
  const id = await page.evaluate(() => SN.editor.currentId());
  await page.keyboard.press('Alt+KeyP');
  await page.waitForTimeout(300);
  assert.equal((await storeNotes()).find((n) => n.id === id).pinned, true);
  await page.keyboard.press('Alt+KeyA');
  await page.waitForTimeout(300);
  let note = (await storeNotes()).find((n) => n.id === id);
  assert.equal(note.archived, true);
  assert.equal(note.pinned, false, 'archiving unpins');
  await page.keyboard.press('Escape');
  await page.click('#noteList', { position: { x: 5, y: 5 } }).catch(() => {});
  await page.keyboard.press('Control+KeyZ');
  await page.waitForTimeout(300);
  note = (await storeNotes()).find((n) => n.id === id);
  assert.equal(note.archived, false, 'Ctrl+Z restores the archived note');
});

test('organises notes with binders, tags, colours and drag & drop', async () => {
  await page.evaluate(() => SN.store.setPrefs({ sort: 'manual', viewMode: 'list' }));
  await newNote('Gym plan', 'Leg day');
  await page.fill('#tagInput', 'health');
  await page.keyboard.press('Enter');
  await page.waitForTimeout(300);
  assert.ok(await page.locator('#navTags .tag-item:has-text("health")').count());

  const item = page.locator('#noteList .note-item:has-text("Gym plan")');
  await dragTo(item, page.locator('#navBinders a:has-text("Sport")'));
  const gym = (await storeNotes()).find((n) => n.title === 'Gym plan');
  const sport = await page.evaluate(() => SN.store.listBinders().find((b) => b.name === 'Sport').id);
  assert.equal(gym.binderId, sport, 'dropping a note on a binder moves it there');

  const first = page.locator('#grpOthers .note-item').first();
  const last = page.locator('#grpOthers .note-item').last();
  const lastTitle = await last.locator('.ni-title').textContent();
  await dragTo(last, first, { top: false });
  const order = await page.$$eval('#grpOthers .ni-title', (e) => e.map((x) => x.textContent));
  assert.ok(order.indexOf(lastTitle) <= 1, `dragged note should move up (order: ${order.join(', ')})`);

  // Opens the colour & icon dialog (don't await: it resolves when the dialog closes).
  await page.evaluate(() => { SN.commands.actions.style([SN.editor.currentId()]); });
  await page.waitForSelector('#styleModal.show');
  await page.click('#styleSwatches .swatch.c-green');
  await page.click('#styleIconGrid [data-icon="bi-trophy"]');
  await page.click('#styleSave');
  await page.waitForTimeout(400);
  const styled = (await storeNotes()).find((n) => n.title === 'Gym plan');
  assert.equal(styled.color, 'green');
  assert.equal(styled.icon, 'bi-trophy');
});

test('remembers theme and card view, and searches', async () => {
  await page.evaluate(() => SN.app.setTheme('dark'));
  await page.evaluate(() => SN.store.setPrefs({ viewMode: 'grid' }));
  await page.reload();
  await page.waitForSelector('#app:not([hidden])');
  assert.equal(await page.getAttribute('html', 'data-bs-theme'), 'dark');
  assert.ok(await page.locator('.note-card').count() > 0, 'card view is remembered');
  await page.keyboard.press('/');
  await page.keyboard.type('leg day');
  await page.waitForTimeout(400);
  assert.deepEqual(await noteTitles(), ['Gym plan']);
  await shot('cards-dark-search');
  await page.fill('#searchInput', '');
  await page.keyboard.press('Escape');
  await page.evaluate(() => { SN.app.setTheme('light'); SN.store.setPrefs({ viewMode: 'list' }); });
});

test('runs commands from the command palette', async () => {
  await page.keyboard.press('Control+KeyK');
  await page.waitForSelector('#paletteModal.show');
  await page.keyboard.type('>cards');
  await page.keyboard.press('Enter');
  await page.waitForTimeout(400);
  assert.equal(await page.evaluate(() => SN.store.state.prefs.viewMode), 'grid');
  await page.keyboard.press('Control+KeyK');
  await page.waitForSelector('#paletteModal.show');
  await page.keyboard.type('release check');
  await page.keyboard.press('Enter');
  await page.waitForTimeout(400);
  assert.equal(await page.inputValue('#noteTitle'), 'Release checklist');
});

test('search finds notes despite typos and remembers recent searches', async () => {
  const recentSearches = () => page.$$eval('#recentSearchList .recent-text', (els) => els.map((e) => e.textContent));
  const closeMatches = () => page.$$eval('#grpClose [data-id]', (els) => els.map((e) => e.querySelector('.ni-title, .nc-title').textContent));
  await newNote('Quarterly budget review', 'Spreadsheet links and the agenda');
  await newNote('Holiday ideas', 'Remember the budgte for flights');

  // Typos in both words: nothing matches exactly, so the note is listed as a close match with its words highlighted.
  await page.fill('#searchInput', 'quartrely budegt');
  await page.waitForTimeout(400);
  assert.deepEqual(await noteTitles(), ['Quarterly budget review']);
  assert.deepEqual(await closeMatches(), ['Quarterly budget review']);
  assert.match(await page.textContent('#listBanner'), /close matches/);
  assert.deepEqual(await page.$$eval('#noteList mark', (els) => els.map((e) => e.textContent)), ['Quarterly', 'budget']);
  await shot('search-close-matches');
  await page.press('#searchInput', 'Enter');

  // Exact matches come first; a note that only matches with a typo comes after them.
  await page.fill('#searchInput', 'budget');
  await page.waitForTimeout(400);
  assert.deepEqual(await noteTitles(), ['Quarterly budget review', 'Holiday ideas']);
  assert.deepEqual(await closeMatches(), ['Holiday ideas']);
  assert.doesNotMatch(await page.textContent('#listBanner'), /close matches/);
  await page.click('#noteList [data-id]:first-child');

  // Recent searches appear when the empty search box has the focus, newest first, and survive a reload.
  await page.evaluate(() => SN.searchBox.recent.load()); // opening the note saved "budget": wait for the write to finish
  await page.reload();
  await page.waitForSelector('#app:not([hidden])');
  await page.click('#searchInput');
  await page.waitForSelector('#recentSearches:not([hidden])');
  assert.deepEqual(await recentSearches(), ['budget', 'quartrely budegt']);
  assert.equal(await page.getAttribute('#searchInput', 'aria-expanded'), 'true');
  await shot('search-recent');

  // Arrow keys and Enter run one again, which moves it to the top.
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('ArrowDown');
  assert.equal(await page.getAttribute('#searchInput', 'aria-activedescendant'), 'recentSearch-1');
  await page.keyboard.press('Enter');
  await page.waitForTimeout(300);
  assert.equal(await page.inputValue('#searchInput'), 'quartrely budegt');
  assert.ok(await page.isHidden('#recentSearches'));
  assert.deepEqual(await noteTitles(), ['Quarterly budget review']);

  // Delete forgets the highlighted search; Clear forgets them all.
  await page.fill('#searchInput', '');
  await page.waitForSelector('#recentSearches:not([hidden])');
  assert.deepEqual(await recentSearches(), ['quartrely budegt', 'budget']);
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Delete');
  assert.deepEqual(await recentSearches(), ['budget']);
  await page.click('#recentSearches [data-recent-clear]');
  assert.ok(await page.isHidden('#recentSearches'));
  assert.deepEqual(await page.evaluate(() => SN.searchBox.recent.load()), [], 'cleared from IndexedDB too');
  await page.keyboard.press('Escape');

  // The command palette forgives typos in note titles too.
  await page.keyboard.press('Control+KeyK');
  await page.waitForSelector('#paletteModal.show');
  await page.keyboard.type('holidya');
  assert.equal(await page.textContent('#paletteList .palette-item.active .pi-title'), 'Holiday ideas');
  await page.keyboard.press('Escape');
});

test('pastes images as attachments that upload and render', async () => {
  await newNote('Diagram');
  await page.evaluate(async () => {
    const c = Object.assign(document.createElement('canvas'), { width: 64, height: 64 });
    c.getContext('2d').fillRect(0, 0, 64, 64);
    const blob = await new Promise((r) => c.toBlob(r, 'image/png'));
    const dt = new DataTransfer();
    dt.items.add(new File([blob], 'diagram.png', { type: 'image/png' }));
    document.getElementById('noteContent').dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true }));
  });
  await page.waitForTimeout(600);
  const md = await page.inputValue('#noteContent');
  const url = md.match(/\/attachments\/[0-9a-f-]{36}/)[0];
  await waitForSynced();
  const res = await page.evaluate(async (u) => { const r = await fetch(u); return [r.status, r.headers.get('content-type')]; }, url);
  assert.deepEqual(res, [200, 'image/png']);
  assert.equal(await page.locator('#notePreview img').count(), 1);
});

test('shares a note through a read-only link that can expire and be turned off', async () => {
  // The image note from the previous test is open: give it more to render.
  const md = await page.inputValue('#noteContent');
  await page.fill('#noteContent', `${md}\n\n## Shared plan\n\n- [ ] Book flights\n\nSee [[Release checklist]]\n\n\`\`\`csharp\nvar ok = true;\n\`\`\`\n`);
  await page.waitForTimeout(600);

  await page.click('#btnShare');
  await page.waitForSelector('#shareModal.show');
  await page.selectOption('#shareExpiry', '24');
  await page.click('#shareCreate');
  const link = page.locator('#shareLinks [data-share-url]');
  await link.waitFor();
  const url = await link.inputValue();
  assert.match(url, new RegExp(`^${BASE}/s/[A-Za-z0-9_-]{32}$`));
  assert.match(await page.textContent('#shareLinks .share-link-meta'), /Active\s+Expires/);
  await shot('share-dialog');
  await page.click('#shareModal [data-bs-dismiss="modal"].btn-outline-secondary');
  await page.waitForSelector('#shareModal', { state: 'hidden' });
  assert.equal(await page.locator('#btnShare.active .bi-globe2').count(), 1, 'editor shows the note is shared');
  const noteId = await page.evaluate(() => SN.editor.currentId());
  assert.equal(await page.locator(`#noteList [data-id="${noteId}"] .shared-icon`).count(), 1, 'list shows the note is shared');

  // A visitor who isn't signed in sees the rendered note and its image, and nothing else.
  const visitor = await browser.newContext({ viewport: { width: 1100, height: 900 } });
  const vp = await visitor.newPage();
  const visitorErrors = [];
  const imagePaths = [];
  vp.on('pageerror', (e) => visitorErrors.push(e.message));
  vp.on('request', (r) => { if (r.url().includes('/attachments/')) imagePaths.push(new URL(r.url()).pathname); });
  assert.equal((await vp.goto(url)).status(), 200);
  await vp.waitForSelector('#noteBody:not([hidden])');
  assert.equal((await vp.textContent('#publicTitle')).trim(), 'Diagram');
  assert.equal(await vp.textContent('#noteBody h2'), 'Shared plan');
  assert.equal(await vp.locator('#noteBody input[data-task]:disabled').count(), 1, 'tasks can\'t be ticked');
  assert.equal(await vp.locator('#noteBody a[data-wikilink]').count(), 0, 'no links into the owner\'s notes');
  assert.equal(await vp.textContent('#noteBody .wikilink'), 'Release checklist');
  assert.ok(await vp.locator('#noteBody code.language-csharp .hljs-keyword').count() > 0);
  await vp.waitForFunction(() => { const img = document.querySelector('#noteBody img'); return img && img.complete && img.naturalWidth > 0; });
  assert.ok(imagePaths.length > 0 && imagePaths.every((p) => p.startsWith('/s/')), 'images load through the link');
  assert.equal(await vp.isHidden('#noteSource'), true);
  if (SHOTS) await vp.screenshot({ path: `${SHOTS}/public-note.png`, fullPage: true });

  // The owner sees the visit, changes the expiry, finds the link in Settings and turns it off.
  await page.click('#btnShare');
  await page.waitForFunction(() => /Opened 1 time/.test((document.querySelector('#shareLinks .share-link-meta') || {}).textContent || ''));
  await page.selectOption('#shareLinks [data-share-expiry]', 'never');
  await page.waitForFunction(() => /Never expires/.test(document.querySelector('#shareLinks .share-link-meta').textContent));
  await page.click('#shareModal [data-cmd="settings.sharing"]');
  await page.waitForSelector('#set-sharing.active #shareList [data-share]');
  assert.match(await page.textContent('#shareList'), /Diagram[\s\S]*Never expires/);
  await page.click('#shareList [data-revoke-share]');
  await page.waitForSelector('#confirmModal.show');
  await page.click('#confirmOk');
  await page.waitForFunction(() => !document.querySelector('#shareList [data-share]'));
  await page.keyboard.press('Escape');
  await page.waitForSelector('#settingsModal', { state: 'hidden' });
  assert.equal(await page.locator('#btnShare.active').count(), 0);

  const gone = await vp.goto(url);
  assert.equal(gone.status(), 404);
  assert.match(await vp.textContent('h1'), /This link isn.t available/);
  assert.deepEqual(visitorErrors, []);
  await visitor.close();
});

test('attaches PDFs and other files as download links', async () => {
  await newNote('Contract');
  const pdf = Buffer.from('%PDF-1.7\n1 0 obj << /Type /Catalog >> endobj\ntrailer << /Root 1 0 R >>\n%%EOF\n');
  const [chooser] = await Promise.all([page.waitForEvent('filechooser'), page.click('#mdToolbar [data-md="attach"]')]);
  await chooser.setFiles({ name: 'Signed contract.pdf', mimeType: 'application/pdf', buffer: pdf });
  await page.waitForFunction(() => /\/attachments\//.test(document.getElementById('noteContent').value));
  const md = await page.inputValue('#noteContent');
  assert.match(md, /^\[Signed contract\.pdf\]\(\/attachments\/[0-9a-f-]{36} "\d+ B"\)\n$/);
  const url = md.match(/\/attachments\/[0-9a-f-]{36}/)[0];

  // Before it's uploaded, the preview's chip downloads the copy saved on this device.
  const chip = page.locator('#notePreview a.attachment-link');
  await chip.waitFor();
  assert.equal(await chip.getAttribute('download'), 'Signed contract.pdf');
  assert.match(await chip.getAttribute('href'), /^blob:/);
  assert.equal(await chip.locator('.bi-file-earmark-pdf').count(), 1);
  assert.equal(await chip.locator('.attachment-size').textContent(), `${pdf.length} B`);
  const [local] = await Promise.all([page.waitForEvent('download'), chip.click()]);
  assert.equal(local.suggestedFilename(), 'Signed contract.pdf');

  // Files dropped onto the editor are attached too (a .docx here), without the import overlay.
  await page.evaluate(() => {
    const dt = new DataTransfer();
    dt.items.add(new File(['PK\u0003\u0004 not really a document'], 'Notes_v2.docx', { type: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document' }));
    const target = document.getElementById('notePreview');
    for (const type of ['dragenter', 'dragover', 'drop']) target.dispatchEvent(new DragEvent(type, { dataTransfer: dt, bubbles: true, cancelable: true }));
  });
  await page.waitForFunction(() => /\[Notes_v2\.docx\]/.test(document.getElementById('noteContent').value));
  assert.equal(await page.locator('#appDropOverlay').isHidden(), true);
  await chip.nth(1).waitFor();
  assert.equal(await page.locator('#notePreview .bi-file-earmark-word').count(), 1);

  // Once synced, the server only ever offers it as a download.
  await waitForSynced();
  const res = await page.evaluate(async (u) => {
    const r = await fetch(u, { cache: 'no-store' });
    return [r.status, r.headers.get('content-type'), r.headers.get('content-disposition')];
  }, url);
  assert.equal(res[0], 200);
  assert.ok(/^attachment;/.test(res[2]), res[2]);
  assert.ok(res[2].includes("filename*=UTF-8''Signed%20contract.pdf"), res[2]);

  // Another window has no local copy: the link points at the server and keeps the file's name.
  const other = await context.newPage();
  await other.goto(`${BASE}/#/note/${await page.evaluate(() => SN.editor.currentId())}`);
  const remoteChip = other.locator('#notePreview a.attachment-link').first();
  await remoteChip.waitFor();
  assert.equal(await remoteChip.getAttribute('href'), url);
  assert.equal(await remoteChip.getAttribute('download'), '');
  const [remote] = await Promise.all([other.waitForEvent('download'), remoteChip.click()]);
  assert.equal(remote.suggestedFilename(), 'Signed contract.pdf');
  assert.deepEqual(await fs.readFile(await remote.path()), pdf);
  await other.close();
});

test('narrows searches with phrases, binder:, is:pinned, has:image and dates', async () => {
  const search = async (q) => { await page.fill('#searchInput', q); await page.waitForTimeout(350); return noteTitles(); };
  const listed = (notes) => notes.filter((n) => !n.archived && !n.trashedAt).map((n) => n.title).sort();

  assert.deepEqual(await search('has:image'), ['Diagram']);
  assert.deepEqual(await search('binder:sport'), ['Gym plan']);
  assert.deepEqual(await search('BINDER:Sport #health "leg day"'), ['Gym plan']);
  assert.deepEqual(await search('"day leg"'), []);
  assert.deepEqual(await page.$$eval('#noteList mark', (m) => m.map((x) => x.textContent)), []);
  await search('"leg day"');
  assert.deepEqual(await page.$$eval('#noteList mark', (m) => m.map((x) => x.textContent)), ['Leg day'], 'the phrase is highlighted as one match');
  // Words and tags forgive typos alongside the filters; quoted phrases don't.
  assert.deepEqual(await search('binder:sport #healht'), ['Gym plan']);
  assert.equal(await page.locator('#grpClose [data-id]').count(), 1, 'listed as a close match');
  assert.deepEqual(await search('"lge day"'), []);

  await page.evaluate(() => SN.store.updateNote(Array.from(SN.store.state.notes.values()).find((n) => n.title === 'Diagram').id, { pinned: true }));
  const pinned = listed((await storeNotes()).filter((n) => n.pinned));
  assert.ok(pinned.includes('Diagram') && pinned.includes('Welcome to SyncedNotes'));
  assert.deepEqual((await search('is:pinned')).sort(), pinned);
  assert.deepEqual(await search('is:pinned has:image'), ['Diagram']);

  // Every note here was created today.
  const all = listed(await storeNotes());
  assert.deepEqual((await search('created:today')).sort(), all);
  assert.deepEqual((await search(`updated:>=${new Date().getFullYear()} updated:1h`)).sort(), all);
  assert.deepEqual(await search('created:<2000-01-01'), []);
  assert.deepEqual(await search('updated:yesterday'), []);

  // Filters that can't be read match nothing and say why.
  await search('binder:garden');
  assert.match(await page.textContent('#listEmpty'), /There's no binder called “garden”/);
  await search('created:2026-02-30');
  assert.match(await page.textContent('#listEmpty'), /Can't read the date in “created:2026-02-30”/);

  // The filter menu adds operators to the search and puts the caret where you type next.
  await search('gym');
  await page.click('#btnSearchFilters');
  await page.waitForSelector('#searchFilterMenu.show');
  await shot('search-filters');
  await page.click('#searchFilterMenu .dropdown-item:has-text("exact phrase")');
  await page.keyboard.type('leg');
  assert.equal(await page.inputValue('#searchInput'), 'gym "leg"');
  await page.click('#btnSearchFilters');
  await page.click('#searchFilterMenu [data-search-insert="has:image"]');
  assert.equal(await page.inputValue('#searchInput'), 'gym "leg" has:image');
  assert.equal(await page.evaluate(() => document.activeElement.id), 'searchInput');
  await page.waitForTimeout(350);
  assert.deepEqual(await noteTitles(), []);

  // Search links use the same language.
  await page.goto(`${BASE}/?q=${encodeURIComponent('binder:"sport" gym')}`);
  await page.waitForSelector('#app:not([hidden])');
  assert.equal(await page.inputValue('#searchInput'), 'binder:"sport" gym');
  assert.deepEqual(await noteTitles(), ['Gym plan']);
  await page.fill('#searchInput', '');
  await page.keyboard.press('Escape');
});

test('app lock is enforced by the server and unlocks with PIN or passkey', async () => {
  await page.evaluate(() => SN.ui.api('PUT', '/api/account/app-lock', { enabled: true, timeoutMinutes: 5, lockOnLaunch: false }));
  await page.evaluate(() => SN.ui.api('PUT', '/api/account/app-lock/pin', { pin: '482915' }));
  await page.evaluate(() => SN.app.refreshSession());
  await page.keyboard.press('Control+Shift+KeyL');
  await page.waitForSelector('#lockScreen:not([hidden])');
  const status = await page.evaluate(async () => (await fetch('/api/sync?since=0', { headers: { 'X-SyncedNotes': '1' } })).status);
  assert.equal(status, 423, 'notes API is locked');
  await page.fill('#pinInput', '000000');
  await page.click('#btnUnlockPin');
  await page.waitForFunction(() => !document.getElementById('lockError').hidden);
  await page.fill('#pinInput', '482915');
  await page.click('#btnUnlockPin');
  await page.waitForSelector('#lockScreen', { state: 'hidden' });
  await page.keyboard.press('Control+Shift+KeyL');
  await page.waitForSelector('#lockScreen:not([hidden])');
  await page.click('#btnUnlockPasskey');
  await page.waitForSelector('#lockScreen', { state: 'hidden' });
  assert.equal(await page.evaluate(async () => (await fetch('/api/sync?since=0', { headers: { 'X-SyncedNotes': '1' } })).status), 200);
  await page.evaluate(() => SN.ui.api('PUT', '/api/account/app-lock', { enabled: false, timeoutMinutes: 5, lockOnLaunch: false }));
});

test('works offline after a reload and syncs when back online', async () => {
  await page.evaluate(() => navigator.serviceWorker.ready);
  await page.reload(); // make sure the page is controlled by the service worker
  await page.waitForSelector('#app:not([hidden])');
  await context.setOffline(true);
  await page.reload();
  await page.waitForSelector('#app:not([hidden])');
  assert.ok((await noteTitles()).length > 0, 'notes are available offline');
  await newNote('Offline thought', 'written without a connection');
  assert.match(await page.textContent('#syncStatus'), /Offline/);
  await context.setOffline(false);
  await page.evaluate(() => window.dispatchEvent(new Event('online')));
  await waitForSynced();
  assert.ok((await serverNotes()).some((n) => n.title === 'Offline thought'));
});

test('exports a note and a binder as HTML and PDF with code highlighting', async () => {
  const dir = await fs.mkdtemp(join(tmpdir(), 'sn-export-'));
  const ids = await page.evaluate(async () => {
    const diagram = Array.from(SN.store.state.notes.values()).find((n) => !n.deleted && n.title === 'Diagram');
    const image = diagram.content.match(/\/attachments\/[0-9a-f-]{36}/)[0];
    const contract = Array.from(SN.store.state.notes.values()).find((n) => !n.deleted && n.title === 'Contract');
    const file = contract.content.match(/\[Signed contract\.pdf\]\([^)]+\)/)[0];
    const binder = await SN.store.createBinder({ name: 'Runbooks', icon: '📘' });
    const deploy = await SN.store.createNote({
      title: 'Deploy', binderId: binder.id, tags: ['ops'],
      content: `Read [[Rollback]] first.\n\n\`\`\`csharp\npublic async Task DeployAsync() => await RunAsync();\n\`\`\`\n\n- [x] Build\n\n![diagram](${image})\n\n${file}`,
    });
    const rollback = await SN.store.createNote({ title: 'Rollback', binderId: binder.id, content: '```sql\nSELECT Id FROM Notes;\n```' });
    return { binder: binder.id, deploy: deploy.id, rollback: rollback.id };
  });
  const theme = await page.evaluate(() => window.SNTheme.get());

  // A note as a self-contained HTML file, from the note's More menu (offline: styles and images come from the device).
  await page.evaluate((id) => SN.app.openNote(id), ids.deploy);
  await context.setOffline(true);
  await page.click('[aria-label="More actions"]');
  const [noteDownload] = await Promise.all([page.waitForEvent('download'), page.click('#noteMoreMenu [data-cmd="note.exportHtml"]')]);
  await context.setOffline(false);
  assert.equal(noteDownload.suggestedFilename(), 'Deploy.html');
  const notePath = join(dir, 'Deploy.html');
  await noteDownload.saveAs(notePath);
  const noteHtml = await fs.readFile(notePath, 'utf8');
  assert.match(noteHtml, /<title>Deploy<\/title>/);
  assert.match(noteHtml, /<meta http-equiv="Content-Security-Policy" content="default-src 'none';/);
  assert.doesNotMatch(noteHtml, /<script|code-copy|data-wikilink|data-task/i);
  assert.match(noteHtml, /<code class="hljs language-csharp">.*<span class="hljs-keyword">async<\/span>/);
  assert.match(noteHtml, /<img src="data:image\/png;base64,/, 'images are embedded');
  assert.match(noteHtml, /<input type="checkbox" checked=""[^>]* disabled="">/);
  assert.match(noteHtml, /<span class="wikilink missing">Rollback<\/span>/, 'a wiki link to a note outside the export is plain text');
  const fileLink = /<a href="([^"]+)" title="\d+ B">Signed contract\.pdf<\/a>/.exec(noteHtml);
  assert.ok(fileLink && new RegExp(`^${BASE}/attachments/[0-9a-f-]{36}$`).test(fileLink[1]), 'attached files link to the server');

  // The file renders on its own under its CSP, following the reader's light or dark setting.
  const viewer = await context.newPage();
  await viewer.emulateMedia({ colorScheme: 'light' });
  await viewer.goto(pathToFileURL(notePath).href);
  const keywordColor = () => viewer.$eval('.hljs-keyword', (el) => getComputedStyle(el).color);
  assert.equal(await keywordColor(), 'rgb(207, 34, 46)');
  assert.ok(await viewer.$eval('.sn-content img', (img) => img.naturalWidth) > 0, 'the embedded image loads');
  await viewer.emulateMedia({ colorScheme: 'dark' });
  assert.equal(await keywordColor(), 'rgb(255, 123, 114)');
  await viewer.close();

  // A binder as HTML, from its context menu: contents and notes in the list's order, wiki links between them.
  await page.evaluate((id) => SN.app.go({ type: 'binder', id }), ids.binder);
  await page.waitForTimeout(300);
  const listOrder = await noteTitles();
  await page.click('#navBinders a:has-text("Runbooks")', { button: 'right' });
  await page.click('.ctx-menu .dropdown-item:has-text("Export binder")');
  const [binderDownload] = await Promise.all([page.waitForEvent('download'), page.click('.ctx-menu .dropdown-item:has-text("HTML")')]);
  assert.equal(binderDownload.suggestedFilename(), 'Runbooks.html');
  const binderHtml = await fs.readFile(await binderDownload.path(), 'utf8');
  assert.deepEqual([...binderHtml.matchAll(/<li><a href="#note-[^"]+">([^<]+)<\/a>/g)].map((m) => m[1]), listOrder);
  assert.deepEqual([...binderHtml.matchAll(/<h2 class="sn-note-title">([^<]+)<\/h2>/g)].map((m) => m[1]), listOrder);
  assert.match(binderHtml, new RegExp(`<a href="#note-${ids.rollback}" class="wikilink">Rollback</a>`));
  assert.match(binderHtml, /<code class="hljs language-sql"><span class="hljs-keyword">SELECT<\/span>/);

  // The binder as PDF: the print dialog gets a light document even in the dark theme, one note per page.
  await page.evaluate(() => {
    SN.app.setTheme('dark');
    window.__print = window.print;
    window.__printed = null;
    window.print = () => { window.__printed = document.title; };
  });
  await page.evaluate(() => SN.commands.run('binder.exportPdf'));
  await page.waitForFunction(() => window.__printed);
  assert.equal(await page.evaluate(() => window.__printed), 'Runbooks', 'the page title suggests the PDF file name');
  await page.emulateMedia({ media: 'print' });
  assert.equal(await page.isVisible('#app'), false);
  assert.equal(await page.isVisible('#snPrintRoot .sn-toc'), true);
  assert.equal(await page.$eval('#snPrintRoot .hljs-keyword', (el) => getComputedStyle(el).color), 'rgb(207, 34, 46)');
  assert.equal(await page.$eval('#snPrintRoot .sn-content', (el) => getComputedStyle(el).color), 'rgb(31, 35, 40)');
  await page.emulateMedia({ media: null });
  const pdf = (await page.pdf({ format: 'A4' })).toString('latin1');
  assert.equal(pdf.match(/\/Type\s*\/Page\b/g).length, 3, 'contents, then each note on its own page');

  // Without an afterprint event (the stub), the export is removed once the user is back in the app.
  await page.keyboard.press('Shift');
  await page.waitForFunction(() => !document.getElementById('snPrintRoot') && !document.body.classList.contains('sn-printing'));
  assert.equal(await page.title(), 'Runbooks · SyncedNotes');

  // Print from the note's More menu prints just that note.
  await page.evaluate((id) => { window.__printed = null; SN.app.openNote(id); }, ids.rollback);
  await page.click('[aria-label="More actions"]');
  await page.click('#noteMoreMenu [data-cmd="note.print"]');
  await page.waitForFunction(() => window.__printed);
  assert.deepEqual(await page.$$eval('#snPrintRoot .sn-note-title', (els) => els.map((e) => e.textContent)), ['Rollback']);
  await page.keyboard.press('Shift');
  await page.evaluate((t) => { window.print = window.__print; SN.app.setTheme(t); }, theme);
  await fs.rm(dir, { recursive: true, force: true });
});

// ------------------------------------------------------------------ Reminders
const pad = (n) => String(n).padStart(2, '0');
const localDate = (d) => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
const noteByTitle = async (title) => (await storeNotes()).find((n) => n.title === title);

async function serviceWorker() {
  await page.evaluate(() => navigator.serviceWorker.ready);
  return context.serviceWorkers().find((w) => w.url().startsWith(BASE)) || context.waitForEvent('serviceworker');
}

/** Delivers a push message straight to the service worker, as the browser does when its push service forwards one. */
async function deliverPush(sw, payload) {
  await sw.evaluate(async () => (await self.registration.getNotifications()).forEach((n) => n.close()));
  const cdp = await context.newCDPSession(page);
  const registrationId = new Promise((resolve) => {
    cdp.on('ServiceWorker.workerRegistrationUpdated', ({ registrations }) => {
      const r = registrations.find((x) => x.scopeURL.startsWith(BASE) && !x.isDeleted);
      if (r) resolve(r.registrationId);
    });
  });
  await cdp.send('ServiceWorker.enable');
  await cdp.send('ServiceWorker.deliverPushMessage', { origin: new URL(BASE).origin, registrationId: await registrationId, data: JSON.stringify(payload) });
  await cdp.detach();
}

async function notificationFor(sw, tag) {
  for (let i = 0; i < 100; i++) {
    const found = await sw.evaluate(async (t) => (await self.registration.getNotifications({ tag: t }))
      .map((n) => ({ title: n.title, body: n.body, actions: n.actions.map((a) => a.action), data: n.data, requireInteraction: n.requireInteraction })), tag);
    if (found.length) return found[found.length - 1];
    await page.waitForTimeout(50);
  }
  assert.fail(`No notification with tag ${tag} was shown.`);
}

test('sets a reminder on a note and lists it under Reminders', async () => {
  await page.click('#navViews [data-view="all"]');
  await newNote('Call the bank', 'Ask about the **mortgage** rate');
  await page.click('#btnReminder');
  await page.waitForSelector('#reminderModal.show');
  assert.equal(await page.locator('#reminderPresets .reminder-preset').count() >= 3, true);
  await shot('reminder-dialog');

  // A time in the past is refused.
  const yesterday = new Date(Date.now() - 86400e3);
  await page.fill('#reminderDate', localDate(yesterday));
  await page.fill('#reminderTime', '09:00');
  await page.click('#reminderSave');
  assert.equal(await page.textContent('#reminderError'), 'Choose a time in the future.');

  const tomorrow = new Date(Date.now() + 86400e3);
  await page.fill('#reminderDate', localDate(tomorrow));
  await page.fill('#reminderTime', '10:30');
  await page.click('#reminderSave');
  await page.waitForSelector('#reminderModal', { state: 'hidden' });
  const expected = new Date(tomorrow.getFullYear(), tomorrow.getMonth(), tomorrow.getDate(), 10, 30).getTime();

  assert.match(await page.textContent('#reminderChip .label'), /^Tomorrow, /);
  assert.equal(await page.getAttribute('#btnReminder', 'aria-pressed'), 'true');
  const note = await noteByTitle('Call the bank');
  assert.equal(note.remindAt, expected);
  assert.match(await page.textContent(`#noteList [data-id="${note.id}"] .reminder-chip`), /Tomorrow/);
  await waitForSynced();
  assert.equal((await serverNotes()).find((n) => n.id === note.id).remindAt, expected);

  await page.click('#navViews [data-view="reminders"]');
  await page.waitForFunction(() => location.hash.startsWith('#/reminders'));
  assert.deepEqual(await noteTitles(), ['Call the bank']);
  assert.equal(await page.textContent('#navViews [data-view="reminders"] .count'), '1');
  await shot('reminders-view');
});

test('shows reminder notifications from push messages, and Snooze and Done update the note', async () => {
  await context.grantPermissions(['notifications'], { origin: new URL(BASE).origin });
  const sw = await serviceWorker();
  const note = await noteByTitle('Call the bank');
  const userId = await page.evaluate(() => SN.app.session().userId);
  const tag = `sn-reminder-${note.id}`;

  await deliverPush(sw, { type: 'reminder', userId, noteId: note.id, remindAt: note.remindAt, title: 'Call the bank', body: 'Ask about the mortgage rate' });
  const shown = await notificationFor(sw, tag);
  assert.equal(shown.title, 'Call the bank');
  assert.match(shown.body, /Tomorrow, .* · Ask about the mortgage rate$/);
  assert.deepEqual(shown.actions, ['snooze', 'done']);
  assert.equal(shown.requireInteraction, true);
  assert.equal(shown.data.noteId, note.id);

  // Snooze: an hour from now, saved on this device and synced.
  const before = Date.now();
  await sw.evaluate(({ id, at }) => changeReminder(id, at, Date.now() + 3600e3), { id: note.id, at: note.remindAt });
  await page.waitForFunction((id) => SN.store.getNote(id).remindAt < Date.now() + 2 * 3600e3, note.id);
  const snoozed = (await noteByTitle('Call the bank')).remindAt;
  assert.ok(snoozed >= before + 3600e3 && snoozed <= Date.now() + 3600e3);
  await waitForSynced();
  assert.equal((await serverNotes()).find((n) => n.id === note.id).remindAt, snoozed);

  // A notification for a time that has since changed does nothing.
  await sw.evaluate(({ id, at }) => changeReminder(id, at, null), { id: note.id, at: note.remindAt });
  assert.equal((await noteByTitle('Call the bank')).remindAt, snoozed);

  // Done clears it.
  await sw.evaluate(({ id, at }) => changeReminder(id, at, null), { id: note.id, at: snoozed });
  await page.waitForFunction((id) => !SN.store.getNote(id).remindAt, note.id);
  await waitForSynced();
  assert.equal((await serverNotes()).find((n) => n.id === note.id).remindAt ?? null, null);

  // Clicking the notification opens the note in the open window.
  await page.click('#navViews [data-view="all"]');
  await page.evaluate(() => SN.app.closeNote());
  await sw.evaluate((id) => openApp(`/#/note/${id}`), note.id);
  await page.waitForFunction((id) => SN.editor.currentId() === id, note.id);
});

test('reminder notifications hide the note when it is private or for another account', async () => {
  const sw = await serviceWorker();
  const note = await noteByTitle('Call the bank');
  const userId = await page.evaluate(() => SN.app.session().userId);
  const tag = `sn-reminder-${note.id}`;

  await deliverPush(sw, { type: 'reminder', userId, noteId: note.id, remindAt: Date.now(), private: true });
  let shown = await notificationFor(sw, tag);
  assert.equal(shown.title, 'Reminder');
  assert.match(shown.body, /Open SyncedNotes to see it\.$/);
  assert.deepEqual(shown.actions, []);

  await deliverPush(sw, { type: 'reminder', userId: 'someone-else', noteId: note.id, remindAt: Date.now(), title: 'Their secret', body: 'Not for you' });
  shown = await notificationFor(sw, tag);
  assert.equal(shown.title, 'Reminder');
  assert.doesNotMatch(shown.body, /secret|Not for you/);
  assert.equal(shown.data.noteId, null);
});

test('notification settings and the in-app alert when this device has no push subscription', async () => {
  const info = await page.evaluate(() => SN.ui.api('GET', '/api/push'));
  assert.equal(info.enabled, true);
  assert.match(info.publicKey, /^[A-Za-z0-9_-]{87}$/);

  await page.evaluate(() => SN.settings.open('notifications'));
  await page.waitForSelector('#settingsModal.show #set-notifications.active');
  await page.waitForFunction(() => document.getElementById('pushStateText').textContent !== 'Checking…');
  assert.equal(await page.textContent('#pushStateText'), 'Notifications are off on this device.');
  await page.waitForSelector('#btnPushEnable', { state: 'visible' });
  assert.equal(await page.isHidden('#btnPushDisable'), true);
  assert.match(await page.textContent('#pushDeviceList'), /No devices get notifications yet/);
  await shot('settings-notifications');
  await page.keyboard.press('Escape');
  await page.waitForSelector('#settingsModal', { state: 'hidden' });

  // Without notifications here, the open app announces a reminder when it comes due.
  const note = await noteByTitle('Call the bank');
  await page.evaluate((id) => SN.store.updateNote(id, { remindAt: Date.now() + 1500 }), note.id);
  await page.waitForSelector('.sn-toast:has-text("Reminder: Call the bank")', { timeout: 25000 });
  await page.waitForSelector('#editorBanner .editor-banner.reminder');
  await shot('reminder-due');
  assert.equal(await page.getAttribute('#reminderChip', 'class'), 'btn-chip reminder-chip overdue');
  await page.click('#editorBanner [data-cmd="note.reminderDone"]');
  await page.waitForFunction((id) => !SN.store.getNote(id).remindAt, note.id);
  assert.equal(await page.isHidden('#reminderChip'), true);
});

test('quick-add links save instantly for the user but ask when opened from another site', async () => {
  await page.goto(`${BASE}/new?text=${encodeURIComponent('Buy milk')}`);
  await page.waitForSelector('#app:not([hidden])');
  await page.waitForFunction(() => document.getElementById('noteTitle').value === 'Buy milk');
  const crossSite = new URL(BASE);
  crossSite.hostname = crossSite.hostname === 'localhost' ? '127.0.0.1' : 'localhost';
  await page.goto(`${crossSite.origin}/healthz`);
  await page.evaluate((u) => { location.href = u; }, `${BASE}/new?text=${encodeURIComponent('Sneaky note')}`);
  await page.waitForSelector('#confirmModal.show');
  await page.click('#confirmCancel');
  await page.waitForTimeout(300);
  assert.ok(!(await storeNotes()).some((n) => n.title === 'Sneaky note'));
});

test('API tokens power the quick API used by the PowerToys extension', async () => {
  const { token } = await page.evaluate(() => SN.ui.api('POST', '/api/account/tokens', { name: 'e2e' }));
  const api = await request.newContext({ baseURL: BASE, extraHTTPHeaders: { Authorization: `Bearer ${token}` } });
  const created = await api.post('/api/v1/quick/notes', { data: { content: 'From PowerToys\nSecond line', binder: 'work', tags: ['inbox'] } });
  assert.equal(created.status(), 201);
  const body = await created.json();
  assert.equal(body.title, 'From PowerToys');
  assert.match(body.url, /\/#\/note\/[0-9a-f-]{36}$/);
  const found = await (await api.get('/api/v1/quick/notes?q=powertoys')).json();
  assert.deepEqual(found.map((n) => [n.title, n.binder]), [['From PowerToys', 'Work']]);
  const anon = await request.newContext({ baseURL: BASE, extraHTTPHeaders: { Authorization: 'Bearer snp_invalid' } });
  assert.equal((await anon.get('/api/v1/quick/notes')).status(), 401);
});

test('honey traps are out of sight, and a note cannot lead its reader into one', async () => {
  // Images and links in a note go through the service worker, which changes what the browser says about the request.
  // The preview may load an image while the note is still being typed, so start listening first.
  const requested = page.waitForResponse((r) => r.url().endsWith('/wp-login.php'));
  await newNote('Trap note', '![x](/wp-login.php) ![x](/api/admin/x.png) [backup](/.env)');
  await page.evaluate(() => SN.editor.setMode('preview'));
  assert.equal((await requested).status(), 404);
  await page.waitForTimeout(500);
  assert.equal(await page.evaluate(async () => (await fetch('/api/session')).status), 200);
  await page.evaluate(() => { location.href = '/.env'; });
  await page.waitForTimeout(500);
  await page.goto(`${BASE}/`);
  await page.waitForSelector('#app:not([hidden])');
  assert.equal(await page.evaluate(async () => (await fetch('/api/session')).status), 200);

  const visitor = await (await browser.newContext()).newPage();
  await visitor.goto(`${BASE}/Account/Login`);
  const box = await visitor.locator('#referral').boundingBox();
  assert.ok(box.x + box.width < 0, 'the hidden field is off screen');
  assert.equal(await visitor.locator('a[href="/private/backup"]').isVisible(), false);
  await visitor.context().close();
});

test('no uncaught page errors', () => {
  assert.deepEqual(pageErrors, []);
});
