import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { countImportResults, importStoryGraph, parseStoryGraph } from '../src/import-export/storyGraphImport.ts';

const fixture = readFileSync(new URL('./fixtures/storygraph.csv', import.meta.url), 'utf8');
const edition = (isbn, props = {}) => ({ editionId: `edition-${isbn}`, isbn13: [isbn], isbn10: [], ...props });
const work = (editions) => [{ workId: 'work-id', editions }];

async function run(rows, api, signal = new AbortController().signal) {
  const results = [];
  const bulkImportBooks = async rows => ({ results: rows.map(() => ({ status: 'needsLookup' })) });
  await importStoryGraph(rows, { bulkImportBooks, ...api }, signal, result => results.push(result));
  return results.sort((a, b) => rows.findIndex(row => row.title === a.title && row.isbn === a.isbn)
    - rows.findIndex(row => row.title === b.title && row.isbn === b.isbn));
}

test('counts library and history writes independently', () => {
  const result = status => ({ title: '', isbn: '', status, responses: [] });
  assert.deepEqual(countImportResults([
    result('libraryAndHistory'), result('libraryAndHistory'), result('historyOnly'), result('partial'), result('existing'), result('failed'),
  ]), { libraryAndHistory: 2, historyOnly: 1, partial: 1, existing: 1, failed: 1, library: 3, history: 3 });
});

const never = () => assert.fail('Unexpected API request');

test('parses a StoryGraph CSV with a BOM, CRLF, commas, escaped quotes, and multiline fields', () => {
  const rows = parseStoryGraph(`\ufeff${fixture.replaceAll('\n', '\r\n')}`);
  assert.equal(rows.length, 14);
  assert.deepEqual(rows[0], {
    title: 'An example, with "quotes"', isbn: '9780140328721', format: 'paperback', status: 'read', owned: 'yes', rating: 3.5, startDate: null, finishDate: null, dateError: false,
  });
  assert.equal(rows[11].rating, 2);
  assert.equal(rows[9].rating, null);
  assert.equal(rows[10].rating, null);
  assert.equal(parseStoryGraph('ISBN/UID,Format,Read Status,Owned?\n9780140328721,paperback,read,Yes')[0].rating, null);
  assert.throws(() => parseStoryGraph('ISBN/UID,Format,Read Status\n9780140328721,paperback,read'), /Owned\?/);
  assert.throws(() => parseStoryGraph('Title,Author\nA,B'), /Choose a StoryGraph CSV/);
  assert.throws(() => parseStoryGraph('ISBN\/UID,Format,Read Status\n"abc'), /ends inside/);
  assert.throws(() => parseStoryGraph('ISBN\/UID,Format,Read Status,Owned?\nabc'), /different number of fields/);
});

test('uses search and the same add and read operations, skips ineligible rows, and keeps going after failures', async () => {
  const calls = [];
  const api = {
    searchCatalog: async isbn => {
      calls.push(`search:${isbn}`);
      if (isbn === '9780061120084') return work([edition(isbn, { format: 'Audiobook' })]);
      if (isbn === '9780544003415') return [];
      if (isbn === '9780307474278') return work([edition('9780061120084')]);
      if (isbn === '9780140328721') return work([edition(isbn, { isbn13: [], isbn10: ['0140328726'] })]);
      return work([edition(isbn, { alreadyAdded: isbn === '9780439064873', readingState: isbn === '9780743273565' ? 'CurrentlyReading' : undefined })]);
    },
    getCatalogEditions: async (workId, offset) => {
      assert.equal(workId, 'work-id');
      calls.push(`page:${offset}`);
      if (offset === 0) return { editions: [], nextOffset: 25 };
      return { editions: [edition('9780307474278')], nextOffset: null };
    },
    addLibraryBook: async (workId, id, _signal, status) => {
      calls.push(`add:${id}`);
      assert.equal(workId, 'work-id');
      if (id === 'edition-9780140449136') {
        status(409);
        throw { detail: 'The library changed while adding this edition.', title: 'Conflict' };
      }
    },
    markBookAsRead: async (workId, id, _review, _signal, status) => {
      calls.push(`read:${id}`);
      assert.equal(workId, 'work-id');
      if (id === 'edition-9780679783268') {
        status(503);
        throw { title: 'Open Library is temporarily unavailable.' };
      }
    },
  };

  const results = await run(parseStoryGraph(fixture), api);
  assert.deepEqual(results.map(result => result.status), [
    'libraryAndHistory', 'existing', 'libraryAndHistory', 'invalidIsbn', 'invalidIsbn', 'invalidIsbn', 'existing',
    'failed', 'libraryAndHistory', 'libraryAndHistory', 'libraryAndHistory', 'failed', 'partial', 'existing',
  ]);
  assert.match(results[7].message, /No catalog edition matched/);
  assert.deepEqual(results[11].responses.at(-1), {
    operation: 'Add to My Library', httpStatus: 409, message: 'The library changed while adding this edition.', failed: true,
  });
  assert.deepEqual(results[12].responses.at(-1), {
    operation: 'Save reading status', httpStatus: 503, message: 'Open Library is temporarily unavailable.', failed: true,
  });
  assert.deepEqual(calls, [
    'search:9780140328721', 'add:edition-9780140328721', 'read:edition-9780140328721',
    'search:9780061120084', 'add:edition-9780061120084', 'read:edition-9780061120084',
    'search:9780439064873', 'search:9780544003415', 'search:9780307474278', 'page:0', 'page:25',
    'add:edition-9780307474278', 'read:edition-9780307474278', 'search:9780451524935', 'add:edition-9780451524935', 'read:edition-9780451524935',
    'search:9780141439518', 'add:edition-9780141439518', 'read:edition-9780141439518',
    'search:9780140449136', 'add:edition-9780140449136',
    'search:9780679783268', 'add:edition-9780679783268', 'read:edition-9780679783268',
    'search:9780743273565',
  ]);
});

test('picks the first exact edition and handles catalog errors per row', async () => {
  const rows = parseStoryGraph(fixture);
  const writes = [];
  const results = await run([rows[0], rows[6], rows[7]], {
    searchCatalog: async isbn => {
      if (isbn === rows[7].isbn) throw new TypeError('Network error');
      if (isbn === rows[6].isbn) return [
        ...work([edition('9780061120084')]),
        { workId: 'matching-work', editions: [edition(isbn), edition(isbn, { editionId: 'other-match' })] },
      ];
      return work([edition('9780061120084')]);
    },
    getCatalogEditions: async () => ({ editions: [edition('9780061120084')], nextOffset: null }),
    addLibraryBook: async (workId, editionId) => writes.push(['add', workId, editionId]),
    markBookAsRead: async (workId, editionId) => writes.push(['read', workId, editionId]),
  });
  assert.deepEqual(results.map(result => result.status), ['failed', 'libraryAndHistory', 'failed']);
  assert.equal(results[0].message, 'No catalog edition matched this ISBN.');
  assert.deepEqual(writes, [['add', 'matching-work', `edition-${rows[6].isbn}`], ['read', 'matching-work', `edition-${rows[6].isbn}`]]);
  assert.equal(results[2].responses.at(-1).message, 'No HTTP response received.');
});

test('stops before starting another row after navigation or reload cancels the import', async () => {
  const controller = new AbortController();
  await assert.rejects(run(parseStoryGraph(fixture), {
    searchCatalog: async () => { controller.abort(); return work([edition('9780140328721')]); },
    getCatalogEditions: never,
    addLibraryBook: never,
    markBookAsRead: never,
  }, controller.signal), { name: 'AbortError' });
});

test('forwards cancellation to writes and stops even if an in-flight write completes', async () => {
  const rows = parseStoryGraph(fixture).slice(0, 1);
  for (const cancelDuring of ['add', 'read']) {
    const controller = new AbortController();
    const calls = [];
    const api = {
      bulkImportBooks: async rows => ({ results: rows.map(() => ({ status: 'needsLookup' })) }),
      searchCatalog: async isbn => work([edition(isbn)]),
      getCatalogEditions: never,
      addLibraryBook: async (_workId, _editionId, signal) => {
        calls.push(['add', signal]);
        if (cancelDuring === 'add') controller.abort();
      },
      markBookAsRead: async (_workId, _editionId, _review, signal) => {
        calls.push(['read', signal]);
        controller.abort();
      },
    };
    const results = [];
    await assert.rejects(importStoryGraph(rows, api, controller.signal, result => results.push(result)), { name: 'AbortError' });
    assert.deepEqual(calls.map(([call]) => call), cancelDuring === 'add' ? ['add'] : ['add', 'read']);
    assert.ok(calls.every(([, signal]) => signal === controller.signal));
    assert.deepEqual(results, []);
  }
});

test('bulk imports eligible rows once and searches only misses', async () => {
  const rows = parseStoryGraph(fixture);
  const calls = [];
  const results = await run([rows[0], rows[2], rows[3], rows[6], rows[7]], {
    bulkImportBooks: async (batch, signal) => {
      assert.equal(signal.aborted, false);
      assert.deepEqual(batch, [
        { isbn: rows[0].isbn, isOwned: true, state: 'Read', rating: 3.5 },
        { isbn: rows[2].isbn, isOwned: true, state: 'Read', rating: 5 },
        { isbn: rows[6].isbn, isOwned: true, state: 'Read', rating: 5 },
        { isbn: rows[7].isbn, isOwned: true, state: 'Read', rating: 1 },
      ]);
      calls.push('bulk');
      return { results: [{ status: 'libraryAndHistory' }, { status: 'libraryAndHistory' }, { status: 'existing' }, { status: 'needsLookup' }] };
    },
    searchCatalog: async isbn => { calls.push(`search:${isbn}`); return work([edition(isbn)]); },
    getCatalogEditions: never,
    addLibraryBook: async () => calls.push('add'),
    markBookAsRead: async () => calls.push('read'),
  });
  assert.deepEqual(results.map(result => result.status), ['libraryAndHistory', 'libraryAndHistory', 'invalidIsbn', 'existing', 'libraryAndHistory']);
  assert.deepEqual(calls, ['bulk', `search:${rows[7].isbn}`, 'add', 'read']);
});

test('reports all completed bulk and skipped rows before waiting for a catalog miss', async () => {
  const rows = parseStoryGraph(fixture);
  let release;
  const waitForSearch = new Promise(resolve => { release = resolve; });
  let searchStarted;
  const started = new Promise(resolve => { searchStarted = resolve; });
  const results = [];
  const progress = [];
  const importing = importStoryGraph([rows[7], rows[0], rows[2], rows[3], rows[6]], {
    bulkImportBooks: async (_rows, _signal, status) => {
      status(200);
      return { results: [{ status: 'needsLookup' }, { status: 'libraryAndHistory' }, { status: 'libraryAndHistory' }, { status: 'failed', message: 'More than one stored edition matched this ISBN.' }] };
    },
    searchCatalog: async (_isbn, _signal, status) => { searchStarted(); await waitForSearch; status(200); return []; },
    getCatalogEditions: never, addLibraryBook: never, markBookAsRead: never,
  }, new AbortController().signal, result => results.push(result), update => progress.push(update));
  await started;
  assert.deepEqual(results.map(result => result.status), ['libraryAndHistory', 'libraryAndHistory', 'invalidIsbn', 'failed']);
  assert.equal(results[3].responses[0].message, 'More than one stored edition matched this ISBN.');
  assert.equal(progress[0].pending, 'Bulk import (eligible rows: 4)');
  assert.equal(progress[1].responses[0].httpStatus, 200);
  const pending = progress.at(-1);
  assert.equal(pending.book.title, rows[7].title);
  assert.equal(pending.pending, 'Catalog search');
  assert.equal(pending.responses.length, 1);
  release();
  await importing;
  assert.deepEqual(results.map(result => result.status), ['libraryAndHistory', 'libraryAndHistory', 'invalidIsbn', 'failed', 'failed']);
  assert.equal(pending.responses.length, 1);
  assert.deepEqual(results.at(-1).responses.at(-1), { operation: 'Catalog search', httpStatus: 200, message: 'Works returned: 0.' });
});

test('honors ownership for bulk hits and sequential catalog misses', async () => {
  const source = parseStoryGraph(fixture);
  const rows = [
    { ...source[0], owned: 'no' },
    { ...source[6], owned: 'no', status: 'to-read' },
    { ...source[7], owned: 'no' },
    { ...source[8], owned: 'yes' },
    { ...source[9], owned: '' },
  ];
  const calls = [];
  const results = await run(rows, {
    bulkImportBooks: async batch => {
      assert.deepEqual(batch.map(row => [row.isOwned, row.state]), [[false, 'Read'], [false, 'ToBeRead'], [false, 'Read'], [true, 'ToBeRead']]);
      return { results: [{ status: 'historyOnly' }, { status: 'historyOnly' }, { status: 'needsLookup' }, { status: 'libraryAndHistory' }] };
    },
    searchCatalog: async isbn => { calls.push('search'); return work([edition(isbn)]); },
    getCatalogEditions: never,
    addLibraryBook: never,
    markBookAsRead: async (_work, _id, review) => { calls.push('read'); assert.equal(review.rating, 1); },
  });
  assert.deepEqual(results.map(result => result.status), ['historyOnly', 'historyOnly', 'historyOnly', 'libraryAndHistory', 'failed']);
  assert.match(results[4].message, /Owned\?/);
  assert.deepEqual(calls, ['search', 'read']);
});

test('does not retry writes after a failed or incomplete bulk request', async () => {
  const rows = parseStoryGraph(fixture).slice(0, 1);
  for (const bulkImportBooks of [async (_rows, _signal, status) => { status(502); throw 'Non-problem server output'; }, async () => ({ results: [] })]) {
    await assert.rejects(run(rows, { bulkImportBooks, searchCatalog: never, addLibraryBook: never }), /API did not provide an error message|unexpected number/);
  }
});

test('cancellation during bulk import stops all fallback requests', async () => {
  const controller = new AbortController();
  const rows = parseStoryGraph(fixture).slice(0, 1);
  const results = [];
  await assert.rejects(importStoryGraph(rows, {
    bulkImportBooks: async (_rows, signal) => {
      assert.equal(signal, controller.signal);
      controller.abort();
      return { results: [{ status: 'needsLookup' }] };
    },
    searchCatalog: never,
    addLibraryBook: never,
  }, controller.signal, result => results.push(result)), { name: 'AbortError' });
  assert.deepEqual(results, []);
});

const privateFixture = process.env.STORYGRAPH_PRIVATE_FIXTURE;
test('parses the original export and filters it without real catalog requests or writes', { skip: !privateFixture }, async () => {
  const rows = parseStoryGraph(readFileSync(privateFixture, 'utf8'));
  const queries = new Set();
  const ratings = [];
  const results = await run(rows, {
    searchCatalog: async isbn => { queries.add(isbn); return work([edition(isbn)]); },
    getCatalogEditions: never,
    addLibraryBook: async () => {},
    markBookAsRead: async (_workId, _editionId, { rating }) => { ratings.push(rating); },
  });
  assert.equal(results.length, 777);
  const audioRows = rows.filter(row => row.format === 'audio');
  const audioResults = results.filter(result => audioRows.some(row => row.title === result.title && row.isbn === result.isbn));
  assert.ok(audioResults.some(result => ['libraryAndHistory', 'historyOnly'].includes(result.status)));
  assert.ok(audioResults.some(result => result.status === 'invalidIsbn'));
  assert.ok(results.some(result => result.status === 'historyOnly'));
  assert.equal(ratings.length, results.filter(result => ['libraryAndHistory', 'historyOnly'].includes(result.status)).length);
  assert.ok(queries.size > 0);
});


for (const path of ['bulk', 'catalog']) {
  test(`maps all StoryGraph statuses and allowed metadata through ${path}`, async () => {
    const rows = parseStoryGraph(`Title,ISBN/UID,Format,Read Status,Owned?,Star Rating,Dates Read
Read,9780140328721,paperback,read,No,4,2026/01/02-2026/01/05
DNF,9780439064873,paperback,did-not-finish,Yes,3,2026/01/03
Current,9780451524935,paperback,currently-reading,No,2,2026/01/04-2026/01/07
Paused,9780141439518,paperback,paused,Yes,5,2026/01/06-2026/01/09
To read,9780679783268,paperback,to-read,No,1,2026/01/08`);
    const expectedReading = [
      { state: 'Read', rating: 4, startDate: '2026-01-02', finishDate: '2026-01-05' },
      { state: 'DidNotFinish', rating: 3, finishDate: '2026-01-03' },
      { state: 'CurrentlyReading', startDate: '2026-01-04' },
      { state: 'CurrentlyReading', startDate: '2026-01-06' },
      { state: 'ToBeRead' },
    ];
    const expectedResults = ['historyOnly', 'libraryAndHistory', 'historyOnly', 'libraryAndHistory', 'historyOnly'];
    const library = [];
    const history = [];
    const results = await run(rows, {
      bulkImportBooks: async batch => {
        assert.deepEqual(batch, rows.map((row, index) => ({
          isbn: row.isbn, isOwned: index === 1 || index === 3, ...expectedReading[index],
        })));
        return { results: expectedResults.map(status => ({ status: path === 'catalog' ? 'needsLookup' : status })) };
      },
      searchCatalog: path === 'catalog' ? async isbn => work([edition(isbn)]) : never,
      getCatalogEditions: never,
      addLibraryBook: path === 'catalog' ? async (_work, id) => library.push(id) : never,
      markBookAsRead: path === 'catalog' ? async (_work, _id, reading) => history.push(reading) : never,
    });
    assert.deepEqual(results.map(result => result.status), expectedResults);
    assert.deepEqual(countImportResults(results), { libraryAndHistory: 2, historyOnly: 3, library: 2, history: 5 });
    if (path === 'catalog') {
      assert.deepEqual(library, ['edition-9780439064873', 'edition-9780141439518']);
      assert.deepEqual(history, expectedReading);
    }
  });
}

test('retries a fallback duplicate only when the earlier row saved neither entry', async () => {
  const rows = parseStoryGraph(`Title,ISBN/UID,Format,Read Status,Owned?
History failure,9780140328721,paperback,read,No
History retry,9780140328721,paperback,to-read,No
Partial save,9780439064873,paperback,read,Yes
Partial duplicate,9780439064873,paperback,to-read,Yes`);
  const library = [];
  const history = [];
  const results = await run(rows, {
    searchCatalog: async isbn => work([edition(isbn)]),
    getCatalogEditions: never,
    addLibraryBook: async (_work, id) => library.push(id),
    markBookAsRead: async (_work, id, reading, _signal, status) => {
      history.push([id, reading.state]);
      if (reading.state === 'Read') {
        status(503);
        throw { detail: 'Reading History unavailable.' };
      }
    },
  });
  assert.deepEqual(results.map(result => result.status), ['failed', 'historyOnly', 'partial', 'existing']);
  assert.deepEqual(library, ['edition-9780439064873']);
  assert.deepEqual(history, [
    ['edition-9780140328721', 'Read'], ['edition-9780140328721', 'ToBeRead'], ['edition-9780439064873', 'Read'],
  ]);
  assert.deepEqual(countImportResults(results), { failed: 1, historyOnly: 1, partial: 1, existing: 1, library: 1, history: 1 });
});

test('imports single dates and ranges through bulk and catalog fallback; rejects invalid dates', async () => {
  const csv = `Title,ISBN/UID,Format,Read Status,Owned?,Dates Read
Single,9780140328721,paperback,read,Yes,2026/07/22
Range,9780439064873,paperback,read,No,2026/07/21-2026/07/22
Invalid,9780544003415,paperback,read,Yes,2026/02/30
Reversed,9780307474278,paperback,read,Yes,2026/07/22-2026/07/21`;
  const rows = parseStoryGraph(csv);
  const results = await run(rows, {
    bulkImportBooks: async batch => {
      assert.deepEqual(batch.map(({startDate, finishDate}) => [startDate, finishDate]),
        [[undefined, '2026-07-22'], ['2026-07-21', '2026-07-22']]);
      return { results: [{ status: 'libraryAndHistory' }, { status: 'needsLookup' }] };
    },
    searchCatalog: async isbn => work([edition(isbn)]),
    getCatalogEditions: never, addLibraryBook: never,
    markBookAsRead: async (_work, _edition, review) => assert.deepEqual(review,
      { state: 'Read', startDate: '2026-07-21', finishDate: '2026-07-22' }),
  });
  assert.deepEqual(results.map(result => result.status), ['libraryAndHistory', 'historyOnly', 'failed', 'failed']);
  assert.match(results[2].message, /Dates Read/);
  assert.match(results[3].message, /Dates Read/);
});
