// Unit tests for the note search: SyncedNotes/wwwroot/js/app/fuzzy.js, search.js and searchbox.js.
// Run with: node --test tests/js/search.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const sources = ['fuzzy.js', 'search.js', 'searchbox.js']
  .map((file) => readFileSync(new URL(`../../SyncedNotes/wwwroot/js/app/${file}`, import.meta.url), 'utf8'));

/** Loads the search modules into a fresh sandbox, with an in-memory stand-in for the IndexedDB meta store. */
function load() {
  const meta = new Map();
  const sandbox = {
    SN: {
      db: {
        getMeta: async (key) => structuredClone(meta.get(key)),
        setMeta: async (key, value) => { meta.set(key, structuredClone(value)); },
      },
    },
  };
  sandbox.self = sandbox;
  vm.createContext(sandbox);
  for (const source of sources) vm.runInContext(source, sandbox);
  return { search: sandbox.SN.search, fuzzy: sandbox.SN.fuzzy, recent: sandbox.SN.searchBox.recent, meta };
}

// Objects made inside the sandbox have its own prototypes, so compare plain copies.
const plain = (value) => (value == null ? value : JSON.parse(JSON.stringify(value)));

const { search, fuzzy } = load();
let nextId = 1;
const note = (title, content = '', tags = [], extra = {}) => ({ id: `n${nextId++}`, title, content, tags, ...extra });
const find = (n, q, ctx) => plain(search.match(n, search.parse(q, ctx)));

test('counts typos, including two letters swapped', () => {
  assert.equal(fuzzy.editDistance('meeting', 'meeting', 2), 0);
  assert.equal(fuzzy.editDistance('meetnig', 'meeting', 2), 1); // swapped
  assert.equal(fuzzy.editDistance('meating', 'meeting', 2), 1); // wrong letter
  assert.equal(fuzzy.editDistance('meetng', 'meeting', 2), 1); // missing letter
  assert.equal(fuzzy.editDistance('meeeting', 'meeting', 2), 1); // extra letter
  assert.equal(fuzzy.editDistance('mettnig', 'meeting', 2), 2); // wrong letter and swapped
  assert.equal(fuzzy.editDistance('banana', 'meeting', 2), 3); // gives up past the limit
});

test('lets a word still being typed match the start of a longer word', () => {
  assert.equal(fuzzy.editDistance('meetnig', 'meetings', 1), 1);
  assert.equal(fuzzy.editDistance('recipe', 'recipes', 0), 0);
  // ...but not by dropping one of the typed letters: "plant" isn't "plat…" from "platform".
  assert.equal(fuzzy.editDistance('plant', 'platform', 1), 2);
});

test('allows more typos in longer words, and none in short words or numbers', () => {
  assert.equal(fuzzy.typosAllowed('tax'), 0);
  assert.equal(fuzzy.typosAllowed('test'), 1);
  assert.equal(fuzzy.typosAllowed('meeting'), 1);
  assert.equal(fuzzy.typosAllowed('shopping'), 2);
  assert.equal(fuzzy.typosAllowed('2024'), 0);
  assert.equal(fuzzy.typosAllowed('q4report'), 0);
});

test('parses words, phrases and #tag filters', () => {
  const q = search.parse('  Leg   DAY #Gym "Squat Rack" ');
  assert.deepEqual(plain(q.terms), ['leg', 'day', 'squat rack']);
  assert.deepEqual(plain(q.words.map((w) => [w.text, w.exact])), [['leg', false], ['day', false], ['squat rack', true]]);
  assert.deepEqual(plain(q.tags), ['gym']);
  assert.equal(search.parse('').active, false);
  const palette = search.parse('#gym is:pinned "leg', { operators: false });
  assert.deepEqual(plain(palette.terms), ['#gym', 'is:pinned', '"leg']);
  assert.equal(palette.pinned, false);
});

test('exact matches work as before: any part of the title, content or tags', () => {
  const n = note('Gym plan', 'Leg day: squats and lunges', ['fitness']);
  assert.deepEqual(find(n, 'leg day'), { exact: true, typos: 0, terms: ['leg', 'day'] });
  assert.equal(find(n, 'unges').exact, true);
  assert.equal(find(n, 'fitn').exact, true);
  assert.equal(find(n, '#fit').exact, true);
  assert.equal(find(n, 'deadlift'), null);
  assert.equal(find(n, 'leg deadlift'), null, 'every word has to match');
});

test('finds notes despite typos, and highlights the words in the note', () => {
  const n = note('Meeting notes', 'Agenda for the quarterly planning session');
  assert.deepEqual(find(n, 'meetnig'), { exact: false, typos: 1, terms: ['meeting'] });
  assert.deepEqual(find(n, 'quartrely plannign'), { exact: false, typos: 2, terms: ['quarterly', 'planning'] });
  assert.deepEqual(find(n, 'agenda sesion'), { exact: false, typos: 1, terms: ['agenda', 'session'] });
  assert.equal(find(n, 'mtg'), null, 'short words need to be exact');
  assert.equal(find(n, 'mettnig'), null, 'two typos are too many for a 7-letter word');
});

test('words with digits must be exact', () => {
  const n = note('Taxes 2024', 'Invoice INV-2031');
  assert.equal(find(n, '2024').exact, true);
  assert.equal(find(n, '2025'), null);
  assert.equal(find(n, 'inv-2031').exact, true);
  assert.equal(find(n, 'inv-2032'), null);
});

test('ignores accents in either direction, without counting them as typos', () => {
  const cafe = note('Café list', 'Crème brûlée at the corner café');
  assert.deepEqual(find(cafe, 'cafe'), { exact: true, typos: 0, terms: ['café'] });
  assert.deepEqual(find(cafe, 'creme brulee'), { exact: true, typos: 0, terms: ['crème', 'brûlée'] });
  const plain = note('Resume', 'Updated resume');
  assert.deepEqual(find(plain, 'résumé'), { exact: true, typos: 0, terms: ['resume'] });
});

test('tag filters allow typos too', () => {
  const n = note('Shopping', 'Milk', ['groceries']);
  assert.equal(find(n, '#groc').exact, true);
  assert.deepEqual(find(n, '#grocreies'), { exact: false, typos: 1, terms: [] });
  assert.equal(find(n, '#work'), null);
  assert.equal(find(n, '#groc milk').exact, true);
});

test('quoted phrases must match exactly', () => {
  const n = note('Gym plan', 'Leg day: squats and lunges');
  assert.deepEqual(find(n, '"leg day"'), { exact: true, typos: 0, terms: ['leg day'] });
  assert.equal(find(n, '"day leg"'), null);
  assert.equal(find(n, '"squtas"'), null, 'no typos inside quotes');
  assert.equal(find(n, 'squtas').exact, false, 'but the same word unquoted forgives them');
});

test('filters narrow typo matches, and stay exact themselves', () => {
  const binders = [{ id: 'b1', name: 'Work' }, { id: 'b2', name: 'Sport' }];
  const day = new Date(2026, 4, 15, 12).getTime();
  const n = note('Meeting notes', 'Quarterly planning', ['projects'], { binderId: 'b1', pinned: true, createdAt: day, updatedAt: day });
  const ctx = { binders, now: day };
  assert.deepEqual(find(n, 'binder:work meetnig', ctx), { exact: false, typos: 1, terms: ['meeting'] });
  assert.equal(find(n, 'binder:sport meetnig', ctx), null);
  assert.equal(find(n, 'binder:wrok meeting', ctx), null, 'binder names are exact');
  assert.equal(find(n, 'is:pinned #projetcs', ctx).exact, false);
  assert.equal(find(n, 'created:2026-05 plannign', ctx).exact, false);
  assert.equal(find(n, 'created:2025 planning', ctx), null);
  assert.equal(find(n, 'has:image meeting', ctx), null);
  assert.equal(find(n, 'meeting is:pined', ctx), null, 'a filter that can\'t be read matches nothing');
  assert.deepEqual(find(n, 'is:pinned', ctx), { exact: true, typos: 0, terms: [] });
});

test('notices when a note changes', () => {
  const n = note('Draft', 'nothing yet');
  assert.equal(find(n, 'meeting'), null);
  n.content = 'meeting at noon';
  assert.equal(find(n, 'meeting').exact, true);
  n.content = 'meetings at noon';
  assert.deepEqual(find(n, 'meetnig'), { exact: false, typos: 1, terms: ['meetings'] });
});

test('matchText checks a title on its own', () => {
  const q = search.parse('releese', { operators: false });
  assert.deepEqual(plain(search.matchText('Release checklist', q)), { exact: false, typos: 1, terms: ['release'] });
  assert.equal(search.matchText('Shopping', q), null);
});

test('searching thousands of notes stays fast', () => {
  const words = ['alpha', 'budget', 'meeting', 'planning', 'release', 'garden', 'holiday', 'invoice', 'project', 'recipe'];
  const notes = Array.from({ length: 3000 }, (_, i) => note(`Note ${i}`,
    Array.from({ length: 300 }, (__, j) => `${words[(i * 7 + j) % words.length]}${(i + j) % 50}`).join(' ')));
  const start = performance.now();
  for (const q of ['b', 'bu', 'bud', 'budg', 'budgte', 'budgte plannig']) {
    const parsed = search.parse(q);
    notes.forEach((n) => search.match(n, parsed));
  }
  const ms = performance.now() - start;
  assert.ok(ms < 2000, `took ${Math.round(ms)} ms`);
});

test('remembers recent searches, newest first, without duplicates', async () => {
  const { recent, meta } = load();
  await recent.add('  meeting   notes ');
  await recent.add('budget');
  await recent.add('Meeting notes');
  assert.deepEqual(plain(recent.list()), ['Meeting notes', 'budget']);
  assert.deepEqual(meta.get('recentSearches'), ['Meeting notes', 'budget']);
  await recent.add('   ');
  assert.deepEqual(plain(recent.list()), ['Meeting notes', 'budget']);
  for (let i = 0; i < 10; i++) await recent.add(`search ${i}`);
  assert.equal(recent.list().length, 8);
  assert.equal(recent.list()[0], 'search 9');
  await recent.remove('search 9');
  assert.equal(recent.list()[0], 'search 8');
  await recent.clear();
  assert.deepEqual(plain(recent.list()), []);
  assert.deepEqual(meta.get('recentSearches'), []);
});

test('picks up searches another tab added', async () => {
  const { recent, meta } = load();
  await recent.add('first');
  meta.set('recentSearches', ['from another tab', 'first']);
  await recent.add('second');
  assert.deepEqual(plain(recent.list()), ['second', 'from another tab', 'first']);
  meta.set('recentSearches', ['newest elsewhere', 'second']);
  assert.deepEqual(plain(await recent.load()), ['newest elsewhere', 'second']);
});
