import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import test from 'node:test';
import { countImportResults, importStoryGraph, parseStoryGraph } from '../src/import-export/storyGraphImport.ts';

const fixture = readFileSync(new URL('./fixtures/storygraph.csv', import.meta.url), 'utf8');
const edition = (isbn, props = {}) => ({
  editionId: `edition-${isbn}`,
  title: 'Synthetic title',
  format: 'Print',
  publishers: [],
  isbn13: [isbn],
  isbn10: [],
  coverUrl: null,
  pageCount: null,
  ...props,
});
const work = (workId, editions = [], props = {}) => [{
  workId,
  title: props.title ?? 'Synthetic title',
  authors: props.authors ?? ['Synthetic Author'],
  editions,
  ...props,
}];
const never = () => assert.fail('Unexpected API request');
const defaultBulk = async batch => ({ results: batch.map(() => ({ status: 'needsLookup' })) });

async function run(rows, api, signal = new AbortController().signal) {
  const results = [];
  const progress = [];
  const output = await importStoryGraph(rows, { bulkImportBooks: defaultBulk, ...api }, signal,
    result => results.push(result), update => progress.push(update));
  assert.equal(results.length, output.length);
  assert.deepEqual(new Set(results), new Set(output));
  return { results: output, progress };
}

test('counts work-based outcomes independently', () => {
  const result = status => ({ title: '', isbn: '', status, responses: [] });
  assert.deepEqual(countImportResults([
    result('libraryAndHistory'), result('historyOnly'), result('libraryOnly'), result('existing'), result('needsLookup'), result('failed'),
  ]), { libraryAndHistory: 1, historyOnly: 1, libraryOnly: 1, existing: 1, needsLookup: 1, failed: 1, library: 2, history: 2 });
});

test('parses StoryGraph CSV fields, dates, authors, and supported formats without making ISBN a personal copy value', () => {
  const rows = parseStoryGraph(`\ufeff${fixture.replaceAll('\n', '\r\n')}`);
  assert.equal(rows.length, 14);
  assert.deepEqual(rows[0], {
    title: 'An example, with "quotes"', authors: ['Example Author'], isbn: '9780140328721', format: 'paperback', status: 'read', owned: 'yes', rating: 3.5,
    startDate: null, finishDate: null, dateError: false, coverUrl: null, pageCount: null, personalIsbn: null,
  });
  assert.equal(rows[2].format, 'audio');
  assert.equal(rows[2].personalIsbn, null);
  assert.equal(rows[11].rating, 2);
  assert.equal(rows[9].rating, null);
  assert.equal(rows[10].rating, null);
  assert.deepEqual(parseStoryGraph('ISBN/UID,Format,Read Status,Owned?\n9780140328721,paperback,read,Yes')[0].authors, []);
  assert.throws(() => parseStoryGraph('ISBN/UID,Format,Read Status\n9780140328721,paperback,read'), /Owned\?/);
  assert.throws(() => parseStoryGraph('Title,Author\nA,B'), /Choose a StoryGraph CSV/);
  assert.throws(() => parseStoryGraph('ISBN\/UID,Format,Read Status,Owned?\n"abc'), /ends inside/);
  assert.throws(() => parseStoryGraph('ISBN\/UID,Format,Read Status,Owned?\nabc'), /different number of fields/);
});

test('sends eligible rows once and preserves local outcomes, ownership, and explicit StoryGraph format', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Star Rating,Owned?
Owned,9780140328721,9780140328721,paperback,read,4,Yes
Borrowed,9780439064873,9780439064873,audio,read,3,No
Shelf only,9780451524935,9780451524935,digital,to-read,,Yes
Existing,9780141439518,9780141439518,hardcover,read,,Yes`);
  const batches = [];
  const { results } = await run(rows, {
    bulkImportBooks: async batch => {
      batches.push(batch);
      return { results: [
        { status: 'libraryAndHistory' }, { status: 'historyOnly' }, { status: 'libraryOnly' }, { status: 'existing' },
      ] };
    },
    searchCatalog: never,
    getCatalogEditions: never,
  });
  assert.deepEqual(batches, [[
    { isbn: '9780140328721', state: 'Read', isOwned: true, rating: 4, format: 'Print' },
    { isbn: '9780439064873', state: 'Read', isOwned: false, rating: 3, format: 'Audiobook' },
    { isbn: '9780451524935', state: 'ToBeRead', isOwned: true, format: 'Ebook' },
    { isbn: '9780141439518', state: 'Read', isOwned: true, format: 'Print' },
  ]]);
  assert.deepEqual(results.map(result => result.status), ['libraryAndHistory', 'historyOnly', 'libraryOnly', 'existing']);
});

test('uses one transactional work-based fallback and lets explicit copy fields win over catalog suggestions', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
Remote,Jane Doe,9780140328721,paperback,read,No`);
  const calls = [];
  const batches = [];
  const matching = edition('9780140328721', {
    format: 'Ebook', pageCount: 300, coverUrl: 'https://catalog.example/cover.jpg',
  });
  const { results } = await run(rows, {
    bulkImportBooks: async batch => {
      batches.push(batch);
      if (batch[0].workId) return { results: [{ status: 'historyOnly', message: 'Saved history.' }] };
      return { results: [{ status: 'needsLookup' }] };
    },
    searchCatalog: async query => {
      calls.push(`search:${query}`);
      return work('remote-work', [matching], { title: 'Remote', authors: ['Jane Doe'] });
    },
    getCatalogEditions: never,
  });
  assert.deepEqual(calls, ['search:9780140328721']);
  assert.deepEqual(batches, [
    [{ isbn: '9780140328721', state: 'Read', isOwned: false, format: 'Print' }],
    [{ isbn: '9780140328721', workId: 'remote-work', editionId: 'edition-9780140328721', state: 'Read', isOwned: false, format: 'Print', pageCount: 300, coverUrl: 'https://catalog.example/cover.jpg' }],
  ]);
  assert.equal('personalIsbn' in batches[0][0], false);
  assert.equal('personalIsbn' in batches[1][0], false);
  assert.deepEqual(results.map(result => result.status), ['historyOnly']);
  assert.equal(results[0].responses.at(-1).message, 'Saved history.');
});

test('chooses the first confirmed exact ISBN work in provider order, even when another work matches', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
Ambiguous ISBN,Jane Doe,9780140328721,paperback,read,Yes`);
  const queries = [];
  const batches = [];
  const { results } = await run(rows, {
    bulkImportBooks: async batch => {
      batches.push(batch);
      return { results: [{ status: batch[0].workId ? 'libraryAndHistory' : 'needsLookup' }] };
    },
    searchCatalog: async query => {
      queries.push(query);
      assert.equal(query, '9780140328721');
      return [
        ...work('OL100W', [edition('9780547928227')]),
        ...work('OL300W', [edition('0140328726', { isbn13: [], isbn10: ['0140328726'], pageCount: 336 })]),
        ...work('OL200W', [edition('9780140328721', { pageCount: 400 })], { title: 'Ambiguous ISBN', authors: ['Jane Doe'] }),
      ];
    },
    getCatalogEditions: never,
  });
  assert.deepEqual(queries, ['9780140328721']);
  assert.equal(batches[1][0].workId, 'OL300W');
  assert.equal(batches[1][0].editionId, 'edition-0140328726');
  assert.equal(batches[1][0].pageCount, 336);
  assert.deepEqual(results.map(result => result.status), ['libraryAndHistory']);
});

test('browses incomplete ISBN search results in order and stops after the first work with an exact match', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
Example,Jane Doe,9780140328721,paperback,read,No`);
  const batches = [];
  const pages = [];
  const { results } = await run(rows, {
    bulkImportBooks: async batch => {
      batches.push(batch);
      return { results: [{ status: batch[0].workId ? 'historyOnly' : 'needsLookup' }] };
    },
    searchCatalog: async query => {
      assert.equal(query, '9780140328721');
      return [...work('OL100W'), ...work('OL300W'), ...work('OL200W')];
    },
    getCatalogEditions: async (id, offset) => {
      pages.push([id, offset]);
      if (id === 'OL100W') return { editions: [edition('9780547928227')], nextOffset: null };
      assert.equal(id, 'OL300W');
      return offset === 0 ? { editions: [], nextOffset: 25 }
        : { editions: [edition('9780140328721')], nextOffset: null };
    },
  });
  assert.deepEqual(pages, [['OL100W', 0], ['OL300W', 0], ['OL300W', 25]]);
  assert.equal(batches[1][0].workId, 'OL300W');
  assert.deepEqual(results.map(result => result.status), ['historyOnly']);
});

test('resolves an invalid ISBN or UID by a unique exact title and compatible author, without writing the UID as personal ISBN', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
UID fallback,Jane Doe,B000FAKE00,audio,read,No`);
  const batches = [];
  const { results } = await run(rows, {
    bulkImportBooks: async batch => {
      batches.push(batch);
      return { results: [{ status: batch[0].workId ? 'historyOnly' : 'needsLookup' }] };
    },
    searchCatalog: async query => {
      assert.deepEqual(query, { title: 'UID fallback', author: 'Jane Doe' });
      return work('uid-work', [], { title: 'UID fallback', authors: ['Jane Doe'] });
    },
    getCatalogEditions: never,
  });
  assert.equal(batches[0][0].isbn, 'B000FAKE00');
  assert.equal('personalIsbn' in batches[0][0], false);
  assert.equal('personalIsbn' in batches[1][0], false);
  assert.deepEqual(batches[1][0], { isbn: 'B000FAKE00', workId: 'uid-work', state: 'Read', isOwned: false, format: 'Audiobook' });
  assert.deepEqual(results.map(result => result.status), ['historyOnly']);
});

test('chooses the first work with a normalized title and compatible author in provider order', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
Same title,Jane Doe,,paperback,read,Yes`);
  const batches = [];
  const { results } = await run(rows, {
    bulkImportBooks: async batch => {
      batches.push(batch);
      return { results: [{ status: batch[0].workId ? 'libraryAndHistory' : 'needsLookup' }] };
    },
    searchCatalog: async () => [
      ...work('OL100W', [edition('1', { coverUrl: 'https://covers.example/rejected.jpg' })], { title: 'Same title', authors: ['Other Author'] }),
      ...work('OL300W', [edition('2'), edition('3', { coverUrl: 'http://covers.example/insecure.jpg' }),
        edition('4', { coverUrl: 'https://invalid host' }), edition('5', { coverUrl: 'https://covers.example/first.jpg' }),
        edition('6', { coverUrl: 'https://covers.example/second.jpg' })], { title: 'Sáme-title', authors: ['Jane D.oe'] }),
      ...work('OL200W', [], { title: 'Same title', authors: ['Jane Doe'] }),
    ],
    getCatalogEditions: never,
  });
  assert.equal(batches.length, 2);
  assert.equal(batches[1].length, 1);
  assert.equal(batches[1][0].workId, 'OL300W');
  assert.equal(batches[1][0].coverUrl, 'https://covers.example/first.jpg');
  assert.equal(results[0].status, 'libraryAndHistory');
});

test('finds Wellness by structured title and author after an ISBN miss, or without a valid ISBN', async () => {
  for (const isbn of ['', 'B000BAD', '9780140328721']) {
    const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?,Cover URL\nWellness,Nathan Hill,${isbn},paperback,read,No,https://covers.example/csv.jpg`);
    const queries = [];
    const writes = [];
    const { results } = await run(rows, {
      searchCatalog: async query => {
        queries.push(query);
        return typeof query === 'string' ? [] : work('OL34275257W', [edition('1', { coverUrl: 'https://' })], { title: 'Wellness', authors: ['Nathan Hill'] });
      },
      bulkImportBooks: async batch => {
        if (!batch[0].workId) return { results: [{ status: 'needsLookup' }] };
        writes.push(batch);
        return { results: [{ status: 'historyOnly' }] };
      },
      getCatalogEditions: never,
    });
    assert.deepEqual(queries, [...(isbn.startsWith('978') ? [isbn] : []), { title: 'Wellness', author: 'Nathan Hill' }]);
    assert.deepEqual(writes.map(batch => batch.map(row => row.workId)), [['OL34275257W']]);
    assert.equal('coverUrl' in writes[0][0], false);
    assert.equal(results[0].status, 'historyOnly');
  }
});

test('retries once without a leading article only if the full search has no valid match', async () => {
  for (const [title, short, matchOnFirst, expected] of [
    ['The Orchard', 'Orchard', false, 'historyOnly'],
    ['a Grove', 'Grove', false, 'historyOnly'],
    ['AN Island', 'Island', true, 'historyOnly'],
    ['Another Island', 'Another Island', false, 'needsLookup'],
  ]) {
    const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?\n${title},Jane Doe,,paperback,read,No`);
    const queries = [];
    const { results } = await run(rows, {
      searchCatalog: async query => {
        queries.push(query);
        return work('OL123W', [], { title: short, authors: [matchOnFirst || queries.length === 2 ? 'Jane Doe' : 'Other Author'] });
      },
      bulkImportBooks: async batch => ({ results: [{ status: batch[0].workId ? 'historyOnly' : 'needsLookup' }] }),
      getCatalogEditions: never,
    });
    assert.deepEqual(queries, (matchOnFirst || title === short ? [title] : [title, short]).map(title => ({ title, author: 'Jane Doe' })));
    assert.equal(results[0].status, expected);
  }
});

test('matches descriptive subtitles and numbered edition titles without confusing parts', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
The Office BFFs: Tales of The Office from Two Best Friends Who Were There,"Angela Kinsey, Jenna Fischer",9780063007611,audio,read,No
Losers: Part I,Harley Laroux,B09Z51K597,ebook,read,No
Losers: Part III,Harley Laroux,,ebook,read,No
Harry Potter and the Order of the Phoenix,J.K. Rowling,9781907545122,ebook,read,No`);
  const queries = [];
  const writes = [];
  const { results } = await run(rows, {
    searchCatalog: async (query, _signal, _status, forImport) => {
      assert.equal(forImport, true);
      queries.push(query);
      if (typeof query === 'string') return [];
      if (query.title.startsWith('The Office BFFs:')) return work('OL24463222W', [], { title: 'The Office BFFs', authors: ['Jenna Fischer', 'Angela Kinsey'] });
      if (query.title === 'Harry Potter and the Order of the Phoenix')
        return query.author === 'J. K. Rowling' ? work('OL82548W', [], { title: query.title, authors: ['J. K. Rowling'] }) : [];
      const wrong = work('OL2W', [edition('2', { title: 'Losers: Part 2' })], { title: 'Losers', authors: ['Harley Laroux'] });
      return query.title === 'Losers: Part 1' ? [...wrong,
        ...work('OL45734222W', [edition('1', { editionId: 'OL63240202M', title: 'Losers: Part 1' })], { title: 'Losers', authors: ['Harley Laroux'] }),
      ] : wrong;
    },
    bulkImportBooks: async batch => {
      if (!batch[0].workId) return { results: batch.map(() => ({ status: 'needsLookup' })) };
      writes.push(batch[0]);
      return { results: [{ status: 'historyOnly' }] };
    },
    getCatalogEditions: never,
  });
  assert.deepEqual(results.map(result => result.status), ['historyOnly', 'historyOnly', 'needsLookup', 'historyOnly']);
  assert.deepEqual(writes.map(({ workId, editionId }) => [workId, editionId]), [
    ['OL24463222W', undefined], ['OL45734222W', 'OL63240202M'], ['OL82548W', undefined],
  ]);
  assert.deepEqual(queries.slice(2, 6).map(query => query.title), ['Losers: Part I', 'Losers: Part 1', 'Losers: Part III', 'Losers: Part 3']);
});

test('finds the first valid cover on a later edition page before saving Triple-Duty Bodyguards', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?\nTriple-Duty Bodyguards,Lily Gold,B09311171S,ebook,read,No`);
  for (const mode of ['new', 'existing', 'unavailable']) {
    const calls = [];
    const writes = [];
    const { results } = await run(rows, {
      searchCatalog: async () => work('OL27713024W', [edition('1')], { title: 'Triple-Duty Bodyguards', authors: ['Lily Gold'], readingState: mode === 'existing' ? 'Read' : null }),
      getCatalogEditions: async (id, offset, _signal, _status, forImport) => {
        calls.push([id, offset, forImport]);
        if (mode === 'unavailable') throw new Error('Offline');
        return offset === 0 ? { editions: [edition('2', { coverUrl: 'https://' })], nextOffset: 25 }
          : { editions: [edition('3', { coverUrl: 'https://covers.example/first.jpg', pageCount: -1 }), edition('4', { coverUrl: 'https://covers.example/second.jpg', pageCount: 312 })], nextOffset: 50 };
      },
      bulkImportBooks: async ([row]) => {
        if (!row.workId) return { results: [{ status: 'needsLookup' }] };
        writes.push(row);
        return { results: [{ status: mode === 'existing' ? 'existing' : 'historyOnly' }] };
      },
    });
    assert.deepEqual(calls, (mode === 'existing' ? [] : mode === 'unavailable' ? [0] : [0, 25]).map(offset => ['OL27713024W', offset, true]));
    assert.equal(writes.length, 1);
    assert.equal(writes[0].coverUrl, mode === 'new' ? 'https://covers.example/first.jpg' : undefined);
    assert.equal(writes[0].pageCount, mode === 'new' ? 312 : undefined);
    assert.equal(results[0].status, mode === 'existing' ? 'existing' : 'historyOnly');
  }
});

test('keeps Wallbanger’s exact ISBN edition but uses a sibling edition cover when needed', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?\nWallbanger,Alice Clayton,9781623420024,paperback,read,No`);
  const writes = [];
  const exact = edition('9781623420024', { editionId: 'OL31050462M' });
  const { results } = await run(rows, {
    searchCatalog: async query => {
      assert.equal(query, '9781623420024');
      return work('OL19705364W', [exact], { title: 'Wallbanger', authors: ['Alice Clayton'] });
    },
    getCatalogEditions: async (id, offset) => {
      assert.equal(id, 'OL19705364W');
      assert.equal(offset, 0);
      return { editions: [exact, edition('9781476741185', { coverUrl: 'https://covers.example/wallbanger.jpg', pageCount: 325 })], nextOffset: null };
    },
    bulkImportBooks: async ([row]) => {
      if (!row.workId) return { results: [{ status: 'needsLookup' }] };
      writes.push(row);
      return { results: [{ status: 'historyOnly' }] };
    },
  });
  assert.equal(results[0].status, 'historyOnly');
  assert.equal(writes[0].pageCount, 325);
  assert.deepEqual(writes.map(({ workId, editionId, coverUrl }) => ({ workId, editionId, coverUrl })), [
    { workId: 'OL19705364W', editionId: 'OL31050462M', coverUrl: 'https://covers.example/wallbanger.jpg' },
  ]);
});

test('reports CSV and candidate metadata when no exact title and author match exists', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
Original title,Jane Doe,B000BAD,paperback,read,Yes
No results,Jane Doe,B000BAD,paperback,read,Yes`);
  const { results } = await run(rows, {
    searchCatalog: async query => query.title === 'Original title' ? [
      ...work('a', [], { title: 'Different title', authors: ['Other Author', 'Second Author'] }),
      ...work('b', [], { title: 'Original title', authors: [] }),
    ] : [],
    getCatalogEditions: never,
  });
  assert.deepEqual(results.map(result => result.status), ['needsLookup', 'needsLookup']);
  assert.match(results[0].message, /CSV: “Original title” by Jane Doe/);
  assert.match(results[0].message, /“Different title” by Other Author, Second Author/);
  assert.match(results[0].message, /“Original title” by \(missing authors\)/);
  assert.match(results[1].message, /Candidates: none returned/);
});

test('retains ISBN-search candidates when title search returns none', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
CSV title,Jane Doe,9780140328721,paperback,read,Yes`);
  const { results } = await run(rows, {
    searchCatalog: async query => query === '9780140328721'
      ? work('isbn-work', [], { title: 'ISBN candidate', authors: ['Other Author'] }) : [],
    getCatalogEditions: async () => ({ editions: [], nextOffset: null }),
  });
  assert.equal(results[0].status, 'needsLookup');
  assert.match(results[0].message, /CSV: “CSV title” by Jane Doe/);
  assert.match(results[0].message, /Candidates: “ISBN candidate” by Other Author/);
});

test('distinguishes provider failure from a genuine unresolved lookup', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
Provider down,Jane Doe,9780140328721,paperback,read,Yes
No match,Jane Doe,9780439064873,paperback,read,Yes`);
  const calls = [];
  const { results } = await run(rows, {
    bulkImportBooks: async () => ({ results: [{ status: 'needsLookup' }, { status: 'needsLookup' }] }),
    searchCatalog: async (query, _signal, status) => {
      calls.push(query);
      if (query === '9780140328721') {
        status(503);
        throw { title: 'Open Library is temporarily unavailable.' };
      }
      return [];
    },
    getCatalogEditions: never,
  });
  assert.deepEqual(results.map(result => result.status), ['failed', 'needsLookup']);
  assert.equal(results[0].message, 'Open Library is temporarily unavailable.');
  assert.deepEqual(results[0].responses.at(-1), {
    operation: 'Catalog ISBN search', httpStatus: 503, message: 'Open Library is temporarily unavailable.', failed: true,
  });
  assert.match(results[1].message, /No catalog work matched/);
  assert.deepEqual(calls, ['9780140328721', '9780439064873', { title: 'No match', author: 'Jane Doe' }]);
});

test('deduplicates confirmed memberships without skipping unresolved rows or a missing shelf entry', async () => {
  const unresolvedRows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
Repeat,Jane Doe,B000BAD,paperback,read,Yes
Repeat,Jane Doe,B000BAD,paperback,read,Yes`);
  let searches = 0;
  const unresolved = await run(unresolvedRows, {
    bulkImportBooks: async () => ({ results: [{ status: 'needsLookup' }, { status: 'needsLookup' }] }),
    searchCatalog: async () => { searches++; return []; },
    getCatalogEditions: never,
  });
  assert.deepEqual(unresolved.results.map(result => result.status), ['needsLookup', 'needsLookup']);
  assert.equal(searches, 2);

  const duplicateRows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
Repeat,Jane Doe,0-140-32872-6,paperback,read,No
Repeat,Jane Doe,9780140328721,paperback,read,Yes
Repeat,Jane Doe,9780140328721,paperback,read,No`);
  const batches = [];
  let duplicateLookups = 0;
  const repeated = await run(duplicateRows, {
    bulkImportBooks: async batch => {
      batches.push(batch);
      return batch[0].workId
        ? { results: [{ status: batch[0].isOwned ? 'libraryOnly' : 'historyOnly' }] }
        : { results: batch.map(() => ({ status: 'needsLookup' })) };
    },
    searchCatalog: async () => {
      duplicateLookups++;
      return work('same-work', [edition('9780140328721')], { title: 'Repeat', authors: ['Jane Doe'] });
    },
    getCatalogEditions: never,
  });
  assert.equal(batches.length, 3);
  assert.equal(duplicateLookups, 1);
  assert.equal(batches[1][0].isOwned, false);
  assert.equal(batches[2][0].isOwned, true);
  assert.deepEqual(repeated.results.map(result => result.status), ['historyOnly', 'libraryOnly', 'existing']);
});

test('reports completed bulk rows immediately while final results remain in input order', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?
Needs,Jane Doe,B000BAD,paperback,read,Yes
Done,Jane Doe,9780439064873,paperback,read,Yes
Invalid,Jane Doe,,paperback,read,Maybe`);
  let release;
  const wait = new Promise(resolve => { release = resolve; });
  let lookupStarted;
  const started = new Promise(resolve => { lookupStarted = resolve; });
  const seen = [];
  const progress = [];
  const importing = importStoryGraph(rows, {
    bulkImportBooks: async batch => batch.length === 2
      ? { results: [{ status: 'needsLookup' }, { status: 'libraryOnly' }] }
      : { results: [{ status: 'historyOnly' }] },
    searchCatalog: async () => { lookupStarted(); await wait; return work('needs-work', [], { title: 'Needs', authors: ['Jane Doe'] }); },
    getCatalogEditions: never,
  }, new AbortController().signal, result => seen.push(result), update => progress.push(update));
  await started;
  assert.deepEqual(seen.map(result => result.title), ['Done', 'Invalid']);
  assert.equal(seen[1].status, 'failed');
  assert.match(seen[1].message, /Owned/);
  release();
  const results = await importing;
  assert.ok(progress.some(update => update.completed === 2));
  assert.deepEqual(seen.map(result => result.title), ['Done', 'Invalid', 'Needs']);
  assert.deepEqual(results.map(result => result.title), ['Needs', 'Done', 'Invalid']);
  assert.deepEqual(results.map(result => result.status), ['historyOnly', 'libraryOnly', 'failed']);
});

test('preserves explicit copy columns and rejects malformed dates before any write', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?,Dates Read,Page Count,Cover URL,Personal ISBN
Copy,Jane Doe,9780140328721,ebook,read,Yes,2026/01/02-2026/01/05,321,https://example.test/cover.jpg,0140328726
Bad date,Jane Doe,9780439064873,paperback,read,Yes,2026/02/30,0,http://not-https,`);
  const batches = [];
  const { results } = await run(rows, {
    bulkImportBooks: async batch => {
      batches.push(batch);
      return { results: [{ status: 'libraryAndHistory' }] };
    },
    searchCatalog: never,
    getCatalogEditions: never,
  });
  assert.deepEqual(batches, [[{
    isbn: '9780140328721', state: 'Read', isOwned: true, startDate: '2026-01-02', finishDate: '2026-01-05', format: 'Ebook', pageCount: 321,
    coverUrl: 'https://example.test/cover.jpg',    personalIsbn: '9780140328721',
  }]]);
  assert.deepEqual(results.map(result => result.status), ['libraryAndHistory', 'failed']);
  assert.match(results[1].message, /Dates Read/);
});

test('imports the first read from multiple date ranges and rejects malformed ranges', async () => {
  const rows = parseStoryGraph(`Title,Authors,ISBN/UID,Format,Read Status,Owned?,Dates Read
Reread,Jane Doe,9780140328721,ebook,read,Yes,"2023/09/22-2023/09/26, 2018/01/01"
Open earlier read,Jane Doe,9780439064873,ebook,read,No,"2023/10/02-2023/10/02, 2022/11/18, 2021/01/01-"
Invalid earlier read,Jane Doe,,ebook,read,Yes,"2023/10/02, 2022/02/30"
Reversed,Jane Doe,,ebook,read,Yes,2023/10/02-2023/10/01`);
  const batches = [];
  const { results } = await run(rows, {
    bulkImportBooks: async batch => { batches.push(batch); return { results: batch.map(() => ({ status: 'historyOnly' })) }; },
    searchCatalog: never,
    getCatalogEditions: never,
  });
  assert.deepEqual(batches[0].map(({ startDate, finishDate }) => ({ startDate, finishDate })), [
    { startDate: '2023-09-22', finishDate: '2023-09-26' },
    { startDate: '2023-10-02', finishDate: '2023-10-02' },
  ]);
  assert.deepEqual(results.map(result => result.status), ['historyOnly', 'historyOnly', 'failed', 'failed']);
});

test('forwards cancellation and does not report partial results', async () => {
  const controller = new AbortController();
  const rows = parseStoryGraph(fixture).slice(0, 1);
  const results = [];
  await assert.rejects(importStoryGraph(rows, {
    bulkImportBooks: async () => ({ results: [{ status: 'needsLookup' }] }),
    searchCatalog: async () => { controller.abort(); return []; },
    getCatalogEditions: never,
  }, controller.signal, result => results.push(result)), { name: 'AbortError' });
  assert.deepEqual(results, []);
});

const privateFixture = process.env.STORYGRAPH_PRIVATE_FIXTURE ?? '/home/deploy/MyLittleLibrary/.git/info/storygraph.private.csv';
test('exercises the original private StoryGraph export through stubs and asserts aggregate outcomes only', { skip: !existsSync(privateFixture) }, async () => {
  const rows = parseStoryGraph(readFileSync(privateFixture, 'utf8'));
  const authorsByTitle = new Map(rows.map(row => [row.title, row.authors]));
  const queries = new Set();
  let writeCalls = 0;
  const { results } = await run(rows, {
    bulkImportBooks: async batch => {
      if (batch[0]?.workId) writeCalls++;
      return { results: batch.map(row => ({ status: row.workId ? (row.isOwned ? 'libraryAndHistory' : 'historyOnly') : 'needsLookup' })) };
    },
    searchCatalog: async query => {
      queries.add(JSON.stringify(query));
      return typeof query === 'string' ? work(`isbn-${query}`, [edition(query)], { title: 'Private ISBN match', authors: ['Private author'] })
        : work(`title-${query.title}`, [], { title: query.title, authors: authorsByTitle.get(query.title) ?? [] });
    },
    getCatalogEditions: never,
  });
  const counts = countImportResults(results);
  process.stdout.write(`private StoryGraph aggregate: ${JSON.stringify({ rows: results.length, queries: queries.size, writeCalls, counts })}\n`);
  assert.equal(results.length, rows.length);
  assert.equal(writeCalls, results.filter(result => ['libraryAndHistory', 'historyOnly'].includes(result.status)).length);
  assert.equal((counts.failed ?? 0) + (counts.needsLookup ?? 0) + (counts.existing ?? 0) + counts.libraryAndHistory + counts.historyOnly + (counts.libraryOnly ?? 0), rows.length);
});
