import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { importStoryGraph, parseStoryGraph } from '../src/import-export/storyGraphImport.ts';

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
    markBookAsRead: async (workId, id, review, _signal, status) => {
      calls.push(`read:${id}`);
      assert.equal(workId, 'work-id');
      if (id === 'edition-9780679783268') {
        status(503);
        throw { title: 'Open Library is temporarily unavailable.' };
      }
      assert.deepEqual(review, { state: id === 'edition-9780307474278' ? 'ToBeRead' : 'Read', rating: id === 'edition-9780140328721' ? 3.5 : null, startDate: null, finishDate: null });
    },
  };

  const results = await run(parseStoryGraph(fixture), api);
  assert.deepEqual(results.map(result => result.status), [
    'markedRead', 'existing', 'audio', 'invalidIsbn', 'invalidIsbn', 'invalidIsbn', 'existing',
    'failed', 'added', 'markedRead', 'markedRead', 'failed', 'readFailed', 'existing',
  ]);
  assert.match(results[7].message, /No catalog edition matched/);
  assert.deepEqual(results[11].responses.at(-1), {
    operation: 'Add to My Library', httpStatus: 409, message: 'The library changed while adding this edition.', failed: true,
  });
  assert.deepEqual(results[12].responses.at(-1), {
    operation: 'Mark as read', httpStatus: 503, message: 'Open Library is temporarily unavailable.', failed: true,
  });
  assert.deepEqual(calls, [
    'search:9780140328721', 'add:edition-9780140328721', 'read:edition-9780140328721',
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
  assert.deepEqual(results.map(result => result.status), ['failed', 'markedRead', 'failed']);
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
        { isbn: rows[0].isbn, isOwned: true, isRead: true, state: 'Read', rating: 3.5, startDate: null, finishDate: null },
        { isbn: rows[6].isbn, isOwned: true, isRead: true, state: 'Read', rating: 5, startDate: null, finishDate: null },
        { isbn: rows[7].isbn, isOwned: true, isRead: true, state: 'Read', rating: 1, startDate: null, finishDate: null },
      ]);
      calls.push('bulk');
      return { results: [{ status: 'markedRead' }, { status: 'existing' }, { status: 'needsLookup' }] };
    },
    searchCatalog: async isbn => { calls.push(`search:${isbn}`); return work([edition(isbn)]); },
    getCatalogEditions: never,
    addLibraryBook: async () => calls.push('add'),
    markBookAsRead: async () => calls.push('read'),
  });
  assert.deepEqual(results.map(result => result.status), ['markedRead', 'audio', 'invalidIsbn', 'existing', 'markedRead']);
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
      return { results: [{ status: 'needsLookup' }, { status: 'markedRead' }, { status: 'failed', message: 'More than one stored edition matched this ISBN.' }] };
    },
    searchCatalog: async (_isbn, _signal, status) => { searchStarted(); await waitForSearch; status(200); return []; },
    getCatalogEditions: never, addLibraryBook: never, markBookAsRead: never,
  }, new AbortController().signal, result => results.push(result), update => progress.push(update));
  await started;
  assert.deepEqual(results.map(result => result.status), ['markedRead', 'audio', 'invalidIsbn', 'failed']);
  assert.equal(results[3].responses[0].message, 'More than one stored edition matched this ISBN.');
  assert.equal(progress[0].pending, 'Bulk import (eligible rows: 3)');
  assert.equal(progress[1].responses[0].httpStatus, 200);
  const pending = progress.at(-1);
  assert.equal(pending.book.title, rows[7].title);
  assert.equal(pending.pending, 'Catalog search');
  assert.equal(pending.responses.length, 1);
  release();
  await importing;
  assert.deepEqual(results.map(result => result.status), ['markedRead', 'audio', 'invalidIsbn', 'failed', 'failed']);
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
      assert.deepEqual(batch.map(row => [row.isOwned, row.isRead, row.state]), [[false, true, 'Read'], [false, false, 'ToBeRead'], [false, true, 'Read'], [true, false, 'ToBeRead']]);
      return { results: [{ status: 'readOnly' }, { status: 'readOnly' }, { status: 'needsLookup' }, { status: 'added' }] };
    },
    searchCatalog: async isbn => { calls.push('search'); return work([edition(isbn)]); },
    getCatalogEditions: never,
    addLibraryBook: never,
    markBookAsRead: async (_work, _id, review) => { calls.push('read'); assert.equal(review.rating, 1); },
  });
  assert.deepEqual(results.map(result => result.status), ['readOnly', 'readOnly', 'readOnly', 'added', 'failed']);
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
  assert.equal(results.filter(result => result.status === 'audio').length, 163);
  assert.ok(results.some(result => result.status === 'readOnly'));
  assert.ok(!results.some(result => result.status === 'notOwned'));
  assert.equal(ratings.length, results.filter(result => ['added', 'markedRead', 'readOnly'].includes(result.status)).length);
  assert.ok(queries.size > 0);
});


test('maps every StoryGraph reading status, including paused, to the bulk state contract', async () => {
  const rows = parseStoryGraph(`Title,ISBN/UID,Format,Read Status,Owned?,Star Rating\nRead,9780140328721,paperback,read,Yes,4\nDNF,9780439064873,paperback,did-not-finish,Yes,3\nCurrent,9780451524935,paperback,currently-reading,Yes,\nPaused,9780141439518,paperback,paused,Yes,\nTo read,9780679783268,paperback,to-read,Yes,`);
  let payload;
  const results = [];
  await importStoryGraph(rows, {
    bulkImportBooks: async batch => { payload = batch; return { results: batch.map(() => ({ status: 'added' })) }; },
    searchCatalog: never, getCatalogEditions: never, addLibraryBook: never, markBookAsRead: never,
  }, new AbortController().signal, result => results.push(result));
  assert.deepEqual(payload.map(({ state, isRead, rating, startDate, finishDate }) => ({ state, isRead, rating, startDate, finishDate })), [
    { state: 'Read', isRead: true, rating: 4, startDate: null, finishDate: null },
    { state: 'DidNotFinish', isRead: false, rating: 3, startDate: null, finishDate: null },
    { state: 'CurrentlyReading', isRead: false, rating: null, startDate: null, finishDate: null },
    { state: 'CurrentlyReading', isRead: false, rating: null, startDate: null, finishDate: null },
    { state: 'ToBeRead', isRead: false, rating: null, startDate: null, finishDate: null },
  ]);
  assert.deepEqual(results.map(result => result.status), ['added', 'added', 'added', 'added', 'added']);
});

test('maps every StoryGraph reading status through catalog fallback without adding unowned rows', async () => {
  const source = parseStoryGraph(`Title,ISBN/UID,Format,Read Status,Owned?\nRead,9780140328721,paperback,read,No\nDNF,9780439064873,paperback,did-not-finish,No\nCurrent,9780451524935,paperback,currently-reading,No\nPaused,9780141439518,paperback,paused,Yes\nTo read,9780679783268,paperback,to-read,No`);
  const calls = [];
  const results = await run(source, {
    searchCatalog: async isbn => { calls.push(`search:${isbn}`); return work([edition(isbn)]); },
    getCatalogEditions: never,
    addLibraryBook: async () => calls.push('add'),
    markBookAsRead: async (_work, _edition, review) => { calls.push(`state:${review.state}`); },
  });
  assert.deepEqual(results.map(result => result.status), ['readOnly', 'readOnly', 'readOnly', 'added', 'readOnly']);
  assert.equal(calls.filter(call => call === 'add').length, 1);
  assert.deepEqual(calls.filter(call => call.startsWith('state:')), ['state:Read', 'state:DidNotFinish', 'state:CurrentlyReading', 'state:CurrentlyReading', 'state:ToBeRead']);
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
        [[null, '2026-07-22'], ['2026-07-21', '2026-07-22']]);
      return { results: [{ status: 'markedRead' }, { status: 'needsLookup' }] };
    },
    searchCatalog: async isbn => work([edition(isbn)]),
    getCatalogEditions: never, addLibraryBook: never,
    markBookAsRead: async (_work, _edition, review) => assert.deepEqual(review,
      { state: 'Read', rating: null, startDate: '2026-07-21', finishDate: '2026-07-22' }),
  });
  assert.deepEqual(results.map(result => result.status), ['markedRead', 'readOnly', 'failed', 'failed']);
  assert.match(results[2].message, /Dates Read/);
  assert.match(results[3].message, /Dates Read/);
});
