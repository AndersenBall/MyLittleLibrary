import type { CatalogEdition, CatalogWork, LibraryApi } from './api';

type StoryGraphRow = { title: string; format: string; isbn: string; status: string; owned: string; rating: number | null };
type ImportStatus = 'added' | 'markedRead' | 'readOnly' | 'readFailed' | 'existing' | 'audio' | 'invalidIsbn' | 'notOwned' | 'failed';
export type ImportResult = { title: string; isbn: string; status: ImportStatus; message?: string };

// Canonicalize ISBN-10 to its ISBN-13 equivalent after validating the checksum.
function isbn13(value: string): string | null {
  const isbn = value.replace(/[\s-]/g, '').toUpperCase();
  let digits = isbn;
  if (/^\d{9}[\dX]$/.test(isbn)) {
    const sum = [...isbn].reduce((total, digit, i) => total + (10 - i) * (digit === 'X' ? 10 : Number(digit)), 0);
    if (sum % 11 !== 0) return null;
    digits = `978${isbn.slice(0, 9)}`;
  } else if (!/^97[89]\d{10}$/.test(isbn)) return null;

  const sum = [...digits.slice(0, 12)].reduce((total, digit, i) => total + (i % 2 ? 3 : 1) * Number(digit), 0);
  const canonical = `${digits.slice(0, 12)}${(10 - sum % 10) % 10}`;
  return digits.length === 12 || digits === canonical ? canonical : null;
}

function csvRecords(text: string): string[][] {
  const records: string[][] = [];
  let fields: string[] = [];
  let field = '';
  let quoted = false;
  let closed = false;
  function endField() { fields.push(field); field = ''; closed = false; }
  function endRecord() {
    endField();
    if (fields.some(value => value.trim())) records.push(fields);
    fields = [];
  }
  for (let i = text.charCodeAt(0) === 0xfeff ? 1 : 0; i < text.length; i++) {
    const char = text[i];
    if (quoted) {
      if (char !== '"') field += char;
      else if (text[i + 1] === '"') { field += '"'; i++; }
      else { quoted = false; closed = true; }
    } else if (char === ',') endField();
    else if (char === '\n' || char === '\r') {
      if (char === '\r' && text[i + 1] === '\n') i++;
      endRecord();
    } else if (closed || (char === '"' && field !== '')) {
      throw new Error('The CSV has an invalid quoted field. Export a fresh copy from StoryGraph.');
    } else if (char === '"') quoted = true;
    else field += char;
  }
  if (quoted) throw new Error('The CSV ends inside a quoted field. Export a fresh copy from StoryGraph.');
  endRecord();
  return records;
}

export function parseStoryGraph(text: string): StoryGraphRow[] {
  const [header, ...records] = csvRecords(text);
  const columns = header?.map(field => field.trim().toLowerCase()) ?? [];
  const isbnColumn = columns.indexOf('isbn/uid');
  const formatColumn = columns.indexOf('format');
  const statusColumn = columns.indexOf('read status');
  const titleColumn = columns.indexOf('title');
  const ratingColumn = columns.indexOf('star rating');
  const ownedColumn = columns.indexOf('owned?');
  if ([isbnColumn, formatColumn, statusColumn, ownedColumn].includes(-1)) {
    throw new Error('Choose a StoryGraph CSV with ISBN/UID, Format, Read Status, and Owned? columns.');
  }
  return records.map((fields, index) => {
    if (fields.length !== columns.length) throw new Error(`CSV record ${index + 2} has a different number of fields than the header.`);
    const rating = Number(fields[ratingColumn]);
    return {
      title: fields[titleColumn]?.trim() ?? '',
      isbn: fields[isbnColumn].trim(),
      format: fields[formatColumn].trim().toLowerCase(),
      status: fields[statusColumn].trim().toLowerCase(),
      owned: fields[ownedColumn].trim().toLowerCase(),
      rating: rating >= 1 && rating <= 5 && Number.isInteger(rating * 2) ? rating : null,
    };
  });
}

async function findEdition(api: LibraryApi, query: string, canonical: string, signal: AbortSignal) {
  const works = await api.searchCatalog(query, signal);
  const matches = new Map<string, { workId: string; edition: CatalogEdition }>();
  function collect(work: CatalogWork, editions: CatalogEdition[]) {
    for (const edition of editions) {
      if ([...edition.isbn10, ...edition.isbn13].some(value => isbn13(value) === canonical)) {
        matches.set(edition.editionId, { workId: work.workId, edition });
      }
    }
  }
  for (const work of works) collect(work, work.editions);
  // Prefer the search projection; browse only when it contains no exact ISBN match.
  if (matches.size === 0) {
    for (const work of works) {
      let offset = 0;
      do {
        signal.throwIfAborted();
        const page = await api.getCatalogEditions(work.workId, offset, signal);
        collect(work, page.editions);
        if (matches.size > 0 || page.nextOffset == null || page.nextOffset <= offset) break;
        offset = page.nextOffset;
      } while (true);
    }
  }
  if (matches.size > 1) throw new Error('More than one edition matched this ISBN.');
  return matches.values().next().value;
}

export async function importStoryGraph(rows: StoryGraphRow[], api: LibraryApi, signal: AbortSignal, onResult: (result: ImportResult) => void) {
  const handledIsbns = new Set<string>();
  const handledEditions = new Set<string>();
  const eligible = rows.flatMap((row, index) => {
    const canonical = isbn13(row.isbn);
    return !['audio', 'audiobook', 'audio book'].includes(row.format) && canonical &&
      ['yes', 'no'].includes(row.owned) && (row.owned === 'yes' || row.status === 'read')
      ? [{ index, isbn: canonical, isOwned: row.owned === 'yes', isRead: row.status === 'read', rating: row.rating }]
      : [];
  });
  signal.throwIfAborted();
  const bulk = eligible.length ? await api.bulkImportBooks(eligible.map(({ isbn, isOwned, isRead, rating }) => ({ isbn, isOwned, isRead, rating })), signal) : { results: [] };
  signal.throwIfAborted();
  if (bulk.results.length !== eligible.length) throw new Error('The bulk import returned an unexpected number of results.');
  const bulkByRow = new Map(eligible.map(({ index }, i) => [index, bulk.results[i]]));

  async function importRow(row: StoryGraphRow, index: number): Promise<ImportStatus> {
    if (['audio', 'audiobook', 'audio book'].includes(row.format)) return 'audio';
    if (!['yes', 'no'].includes(row.owned)) throw new Error('Owned? must be Yes or No.');
    if (row.owned === 'no' && row.status !== 'read') return 'notOwned';
    const canonical = isbn13(row.isbn);
    if (!canonical) return 'invalidIsbn';
    const local = bulkByRow.get(index);
    if (!local) throw new Error('The bulk import omitted this row.');
    if (local.status === 'failed') throw new Error(local.message || 'Couldn’t import this edition.');
    if (local.status === 'added' || local.status === 'markedRead' || local.status === 'readOnly' || local.status === 'existing' || local.status === 'notOwned') return local.status;
    if (local.status !== 'needsLookup') throw new Error('The bulk import returned an unknown result.');
    if (handledIsbns.has(canonical)) return 'existing';

    const match = await findEdition(api, row.isbn.replace(/[\s-]/g, '').toUpperCase(), canonical, signal);
    signal.throwIfAborted();
    if (!match) throw new Error('No catalog edition matched this ISBN.');
    const { workId, edition } = match;
    const existing = edition.alreadyAdded || edition.alreadyRead || handledEditions.has(edition.editionId);
    if (!existing && row.owned === 'yes') {
      try { await api.addLibraryBook(workId, edition.editionId, signal); }
      catch { throw new Error('Couldn’t add this edition to the library.'); }
    }
    signal.throwIfAborted();
    handledIsbns.add(canonical);
    handledEditions.add(edition.editionId);
    if (existing) return 'existing';
    if (row.status !== 'read') return 'added';
    try { await api.markBookAsRead(workId, edition.editionId, { rating: row.rating }, signal); }
    catch {
      if (row.owned === 'yes') return 'readFailed';
      handledIsbns.delete(canonical);
      handledEditions.delete(edition.editionId);
      throw new Error('Couldn’t mark this edition as read.');
    }
    return row.owned === 'yes' ? 'markedRead' : 'readOnly';
  }

  // Report bulk results and skipped rows before waiting for any catalog lookup.
  // The normal catalog and add paths share the same upstream rate limit.
  for (const lookup of [false, true]) {
    for (const [index, row] of rows.entries()) {
      if ((bulkByRow.get(index)?.status === 'needsLookup') !== lookup) continue;
      signal.throwIfAborted();
      const { title, isbn } = row;
      let result: ImportResult;
      try {
        result = { title, isbn, status: await importRow(row, index) };
      } catch (error) {
        result = { title, isbn, status: 'failed', message: error instanceof Error ? error.message : 'Catalog lookup failed.' };
      }
      signal.throwIfAborted();
      onResult(result);
    }
  }
}
