import type { CatalogEdition, LibraryApi, ReadingHistoryInput, StatusObserver } from '../api/api';

type StoryGraphRow = { title: string; format: string; isbn: string; status: string; owned: string; rating: number | null; startDate: string | null; finishDate: string | null; dateError: boolean };
type ImportStatus = 'libraryAndHistory' | 'historyOnly' | 'partial' | 'existing' | 'audio' | 'invalidIsbn' | 'failed';
type ImportBook = Pick<StoryGraphRow, 'title' | 'isbn'>;
export type ImportResponse = { operation: string; httpStatus?: number; message: string; failed?: boolean };
export type ImportProgress = { book?: ImportBook; pending?: string; responses: ImportResponse[] };
export type ImportResult = ImportBook & { status: ImportStatus; message?: string; responses: ImportResponse[] };
type TrackRequest = <T>(operation: string, send: (onStatus: StatusObserver) => Promise<T>, describe?: (data: T) => string) => Promise<T>;

function readingState(status: string) {
  if (status === 'read') return 'Read' as const;
  if (status === 'did-not-finish') return 'DidNotFinish' as const;
  if (status === 'currently-reading' || status === 'paused') return 'CurrentlyReading' as const;
  if (status === 'to-read') return 'ToBeRead' as const;
  return null;
}

export const importStatusLabels: Record<ImportStatus, string> = {
  libraryAndHistory: 'Added to My Library and Reading History',
  historyOnly: 'Added to Reading History',
  partial: 'Added to My Library, but could not save reading status',
  existing: 'Already in your lists or duplicated',
  audio: 'Skipped audiobook',
  invalidIsbn: 'Skipped missing or invalid ISBN',
  failed: 'Could not import',
};

type ImportCounts = Partial<Record<ImportStatus, number>> & { library: number; history: number };

export function countImportResults(results: ImportResult[]): ImportCounts {
  const counts = results.reduce<Partial<Record<ImportStatus, number>>>((all, { status }) => {
    all[status] = (all[status] ?? 0) + 1;
    return all;
  }, {});
  return {
    ...counts,
    library: (counts.libraryAndHistory ?? 0) + (counts.partial ?? 0),
    history: (counts.libraryAndHistory ?? 0) + (counts.historyOnly ?? 0),
  };
}

function responseError(error: unknown, status?: number) {
  if (status === undefined) return 'No HTTP response received.';
  if (status < 400) return 'The response could not be read.';
  // Only show the API's public problem fields, not arbitrary response bodies or exception text.
  if (error && typeof error === 'object') {
    if ('detail' in error && typeof error.detail === 'string' && error.detail.trim()) return error.detail;
    if ('title' in error && typeof error.title === 'string' && error.title.trim()) return error.title;
  }
  return 'The API did not provide an error message.';
}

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

function parseDates(value: string) {
  if (!value.trim()) return { startDate: null, finishDate: null, dateError: false };
  const parts = value.trim().split('-').map(part => part.trim());
  const dates = parts.map(part => {
    const match = /^(\d{4})\/(\d{2})\/(\d{2})$/.exec(part);
    if (!match) return null;
    const [, year, month, day] = match;
    const date = new Date(`${year}-${month}-${day}T00:00:00Z`);
    const iso = `${year}-${month}-${day}`;
    return !Number.isNaN(date.valueOf()) && date.toISOString().slice(0, 10) === iso ? iso : null;
  });
  if (dates.length > 2 || dates.some(date => !date) || (dates.length === 2 && dates[0]! > dates[1]!))
    return { startDate: null, finishDate: null, dateError: true };
  return { startDate: dates.length === 2 ? dates[0] : null, finishDate: dates.at(-1)!, dateError: false };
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
  const datesColumn = columns.indexOf('dates read');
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
      ...parseDates(fields[datesColumn] ?? ''),
    };
  });
}

async function findEdition(api: LibraryApi, query: string, canonical: string, signal: AbortSignal, track: TrackRequest) {
  const works = await track('Catalog search', status => api.searchCatalog(query, signal, status),
    works => `Works returned: ${works.length}.`);
  function exactMatch(editions: CatalogEdition[]) {
    return editions.find(edition => [...edition.isbn10, ...edition.isbn13].some(value => isbn13(value) === canonical));
  }
  // Prefer the search projection; browse only when it contains no exact ISBN match.
  for (const { workId, editions } of works) {
    const edition = exactMatch(editions);
    if (edition) return { workId, edition };
  }
  for (const { workId } of works) {
    let offset = 0;
    do {
      signal.throwIfAborted();
      const page = await track(`Catalog editions (${workId}, offset ${offset})`,
        status => api.getCatalogEditions(workId, offset, signal, status),
        page => `Editions returned: ${page.editions.length}.`);
      const edition = exactMatch(page.editions);
      if (edition) return { workId, edition };
      if (page.nextOffset == null || page.nextOffset <= offset) break;
      offset = page.nextOffset;
    } while (true);
  }
}

type EligibleRow = { canonical: string; isOwned: boolean; reading: ReadingHistoryInput };
type PreparedRow = EligibleRow | { status: 'audio' | 'invalidIsbn' | 'failed'; message?: string };

function prepareRow(row: StoryGraphRow): PreparedRow {
  if (['audio', 'audiobook', 'audio book'].includes(row.format)) return { status: 'audio' };
  if (!['yes', 'no'].includes(row.owned)) return { status: 'failed', message: 'Owned? must be Yes or No.' };
  const state = readingState(row.status);
  if (!state) return { status: 'failed', message: `Unsupported StoryGraph read status: ${row.status || '(missing)'}.` };
  if (state !== 'ToBeRead' && row.dateError)
    return { status: 'failed', message: 'Dates Read must contain a valid date or chronological date range.' };
  const canonical = isbn13(row.isbn);
  if (!canonical) return { status: 'invalidIsbn' };

  const reading: ReadingHistoryInput = { state };
  if (state !== 'ToBeRead' && row.startDate) reading.startDate = row.startDate;
  if (state === 'Read' || state === 'DidNotFinish') {
    if (row.rating !== null) reading.rating = row.rating;
    // Leave an absent finish date out: Reading History applies its UTC default.
    if (row.finishDate) reading.finishDate = row.finishDate;
  }
  return { canonical, isOwned: row.owned === 'yes', reading };
}

export async function importStoryGraph(rows: StoryGraphRow[], api: LibraryApi, signal: AbortSignal,
  onResult: (result: ImportResult) => void, onProgress?: (progress: ImportProgress) => void) {
  const handledIsbns = new Set<string>();
  const handledEditions = new Set<string>();

  function trackRequests(responses: ImportResponse[], book?: ImportBook): TrackRequest {
    return async (operation, send, describe) => {
      signal.throwIfAborted();
      onProgress?.({ book, pending: operation, responses: [...responses] });
      let httpStatus: number | undefined;
      try {
        const data = await send(status => { httpStatus = status; });
        signal.throwIfAborted();
        responses.push({ operation, httpStatus, message: describe?.(data) ?? 'Succeeded.' });
        return data;
      } catch (error) {
        signal.throwIfAborted();
        const message = responseError(error, httpStatus);
        responses.push({ operation, httpStatus, message, failed: true });
        throw new Error(`${operation}: ${message}`);
      } finally {
        if (!signal.aborted) onProgress?.({ book, responses: [...responses] });
      }
    };
  }

  const prepared = rows.map(prepareRow);
  const eligible = prepared.flatMap((row, index) => 'reading' in row ? [{ index, ...row }] : []);
  signal.throwIfAborted();
  const bulk = eligible.length ? await trackRequests([])(`Bulk import (eligible rows: ${eligible.length})`,
    status => api.bulkImportBooks(eligible.map(({ canonical, isOwned, reading }) => ({ isbn: canonical, isOwned, ...reading })), signal, status),
    data => `Row results returned: ${data.results.length}.`) : { results: [] };
  signal.throwIfAborted();
  if (bulk.results.length !== eligible.length) throw new Error('The bulk import returned an unexpected number of results.');
  const bulkByRow = new Map(eligible.map(({ index }, i) => [index, bulk.results[i]]));

  async function importRow(row: StoryGraphRow, index: number, entry: EligibleRow, responses: ImportResponse[]): Promise<ImportStatus> {
    const { canonical, isOwned, reading } = entry;
    const local = bulkByRow.get(index);
    if (!local) throw new Error('The bulk import omitted this row.');
    const operation = 'Bulk import row';
    if (local.status === 'failed') {
      responses.push({ operation, message: local.message || 'Could not import this edition.', failed: true });
      return 'failed';
    }
    if (local.status === 'libraryAndHistory' || local.status === 'historyOnly' || local.status === 'existing') {
      responses.push({ operation, message: local.message || importStatusLabels[local.status] });
      return local.status;
    }
    if (local.status !== 'needsLookup') throw new Error('The bulk import returned an unknown result.');
    responses.push({ operation, message: 'No usable stored edition; catalog lookup needed.' });
    if (handledIsbns.has(canonical)) return 'existing';

    const track = trackRequests(responses, { title: row.title, isbn: row.isbn });
    const match = await findEdition(api, row.isbn.replace(/[\s-]/g, '').toUpperCase(), canonical, signal, track);
    signal.throwIfAborted();
    if (!match) throw new Error('No catalog edition matched this ISBN.');
    const { workId, edition } = match;
    const existing = edition.alreadyAdded || edition.readingState != null || handledEditions.has(edition.editionId);
    let result: ImportStatus = 'existing';
    if (!existing) {
      if (isOwned) await track('Add to My Library', status => api.addLibraryBook(workId, edition.editionId, signal, status));
      try {
        await track('Save reading status', status => api.markBookAsRead(workId, edition.editionId, reading, signal, status));
        result = isOwned ? 'libraryAndHistory' : 'historyOnly';
      } catch (error) {
        if (!isOwned) throw error;
        result = 'partial';
      }
    }
    signal.throwIfAborted();
    handledIsbns.add(canonical);
    handledEditions.add(edition.editionId);
    return result;
  }

  // Report bulk results and skipped rows before waiting for any catalog lookup.
  // The normal catalog and add paths share the same upstream rate limit.
  for (const lookup of [false, true]) {
    for (const [index, row] of rows.entries()) {
      if ((bulkByRow.get(index)?.status === 'needsLookup') !== lookup) continue;
      signal.throwIfAborted();
      const { title, isbn } = row;
      const responses: ImportResponse[] = [];
      let result: ImportResult;
      try {
        const entry = prepared[index];
        result = 'reading' in entry
          ? { title, isbn, responses, status: await importRow(row, index, entry, responses) }
          : { title, isbn, responses, ...entry };
      } catch (error) {
        result = { title, isbn, responses, status: 'failed', message: responses.some(response => response.failed)
          ? undefined : error instanceof Error ? error.message : 'Catalog lookup failed.' };
      }
      signal.throwIfAborted();
      onResult(result);
    }
  }
}
