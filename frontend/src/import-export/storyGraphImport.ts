import type { BulkImportRow, CatalogEdition, CatalogWork, LibraryApi, ReadingHistoryInput, ReadingState, StatusObserver } from '../api/api';

export type StoryGraphRow = {
  title: string;
  authors: string[];
  format: string;
  isbn: string;
  status: string;
  owned: string;
  rating: number | null;
  startDate: string | null;
  finishDate: string | null;
  dateError: boolean;
  coverUrl: string | null;
  pageCount: number | null;
  personalIsbn: string | null;
};

export type ImportStatus = 'libraryAndHistory' | 'historyOnly' | 'libraryOnly' | 'existing' | 'needsLookup' | 'failed';
export type ImportBook = Pick<StoryGraphRow, 'title' | 'isbn'>;
export type ImportResponse = { operation: string; httpStatus?: number; message: string; failed?: boolean };
export type ImportProgress = { book?: ImportBook; pending?: string; completed: number; responses: ImportResponse[] };
export type ImportResult = ImportBook & { status: ImportStatus; message?: string; responses: ImportResponse[] };


type TrackRequest = <T>(operation: string, send: (onStatus: StatusObserver) => Promise<T>, describe?: (data: T) => string) => Promise<T>;
type SuggestedFields = Pick<BulkImportRow, 'coverUrl' | 'pageCount' | 'format'>;
type PreparedRow =
  | { kind: 'eligible'; canonical: string | null; lookupIsbn: string | null; isOwned: boolean; reading: ReadingHistoryInput }
  | { kind: 'invalid'; status: 'needsLookup' | 'failed'; message: string };
type ResolvedWork = { workId: string; editionId?: string; suggestions: SuggestedFields; titleAuthorMatch?: true };
type WorkResolution = { kind: 'resolved'; work: ResolvedWork } | { kind: 'unresolved'; reason: string };

export type ImportCounts = Partial<Record<ImportStatus, number>> & { library: number; history: number };

export const importStatusLabels: Record<ImportStatus, string> = {
  libraryAndHistory: 'Added to My Library and Reading History',
  historyOnly: 'Added to Reading History',
  libraryOnly: 'Added to My Library',
  existing: 'Already in your lists',
  needsLookup: 'Could not resolve a work',
  failed: 'Could not import',
};

export function countImportResults(results: ImportResult[]): ImportCounts {
  const counts = results.reduce<Partial<Record<ImportStatus, number>>>((all, { status }) => {
    all[status] = (all[status] ?? 0) + 1;
    return all;
  }, {});
  return {
    ...counts,
    library: (counts.libraryAndHistory ?? 0) + (counts.libraryOnly ?? 0),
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
  if (field || fields.length) endRecord();
  return records;
}

function headerName(value: string) {
  return value.trim().toLowerCase().replace(/[?_]+/g, '').replace(/[\s-]+/g, ' ');
}

function columnIndex(columns: string[], ...names: string[]) {
  const accepted = new Set(names.map(headerName));
  return columns.findIndex(column => accepted.has(column));
}

function parseAuthors(value: string) {
  return value.split(/\s*(?:;|,|&|\band\b)\s*/i).map(author => author.trim()).filter(Boolean);
}

function parsePageCount(value: string): number | null {
  const trimmed = value.trim();
  if (!/^\d+$/.test(trimmed)) return null;
  const pageCount = Number(trimmed);
  return Number.isSafeInteger(pageCount) && pageCount > 0 && pageCount <= 2_147_483_647 ? pageCount : null;
}

function parseCoverUrl(value: string): string | null {
  const trimmed = value.trim();
  return /^https:\/\//i.test(trimmed) ? trimmed : null;
}

function storyGraphFormat(value: string): BulkImportRow['format'] {
  const format = value.trim().toLowerCase();
  if (['print', 'paperback', 'hardcover', 'mass market paperback', 'board book', 'physical'].includes(format)) return 'Print';
  if (['ebook', 'e-book', 'digital', 'kindle'].includes(format)) return 'Ebook';
  if (['audiobook', 'audio', 'audible'].includes(format)) return 'Audiobook';
  return null;
}

function parseDates(value: string) {
  if (!value.trim()) return { startDate: null, finishDate: null, dateError: false };
  const reads = value.split(',').map(read => {
    const parts = read.trim().split('-').map(part => part.trim());
    const dates = parts.map(part => {
      const match = /^(\d{4})\/(\d{2})\/(\d{2})$/.exec(part);
      if (!match) return null;
      const [, year, month, day] = match;
      const date = new Date(`${year}-${month}-${day}T00:00:00Z`);
      const iso = `${year}-${month}-${day}`;
      return !Number.isNaN(date.valueOf()) && date.toISOString().slice(0, 10) === iso ? iso : null;
    });
    if (parts.length > 2 || !dates[0] || (parts.length === 2 && parts[1] && !dates[1]) ||
      (dates[1] && dates[0] > dates[1])) return null;
    return parts.length === 1 ? { startDate: null, finishDate: dates[0] } : { startDate: dates[0], finishDate: dates[1] };
  });
  if (reads.some(read => !read)) return { startDate: null, finishDate: null, dateError: true };
  // StoryGraph lists the most recent read first; one history entry stores that read.
  return { ...reads[0]!, dateError: false };
}

export function parseStoryGraph(text: string): StoryGraphRow[] {
  const [header, ...records] = csvRecords(text);
  const columns = header?.map(headerName) ?? [];
  const isbnColumn = columnIndex(columns, 'isbn/uid');
  const formatColumn = columnIndex(columns, 'format');
  const statusColumn = columnIndex(columns, 'read status');
  const titleColumn = columnIndex(columns, 'title');
  const authorsColumn = columnIndex(columns, 'authors', 'author');
  const ratingColumn = columnIndex(columns, 'star rating');
  const ownedColumn = columnIndex(columns, 'owned?');
  const datesColumn = columnIndex(columns, 'dates read');
  const coverColumn = columnIndex(columns, 'cover url', 'coverurl', 'cover image url');
  const pagesColumn = columnIndex(columns, 'page count', 'pagecount', 'pages');
  const personalIsbnColumn = columnIndex(columns, 'personal isbn', 'copy isbn', 'my isbn', 'owned isbn');
  if ([isbnColumn, formatColumn, statusColumn, ownedColumn].includes(-1)) {
    throw new Error('Choose a StoryGraph CSV with ISBN/UID, Format, Read Status, and Owned? columns.');
  }
  return records.map((fields, index) => {
    if (fields.length !== columns.length) throw new Error(`CSV record ${index + 2} has a different number of fields than the header.`);
    const rating = Number(fields[ratingColumn]);
    const explicitPersonalIsbn = personalIsbnColumn < 0 ? null : isbn13(fields[personalIsbnColumn]);
    return {
      title: titleColumn < 0 ? '' : fields[titleColumn].trim(),
      authors: authorsColumn < 0 ? [] : parseAuthors(fields[authorsColumn]),
      isbn: fields[isbnColumn].trim(),
      format: fields[formatColumn].trim().toLowerCase(),
      status: fields[statusColumn].trim().toLowerCase(),
      owned: fields[ownedColumn].trim().toLowerCase(),
      rating: rating >= 1 && rating <= 5 && Number.isInteger(rating * 2) ? rating : null,
      ...parseDates(datesColumn < 0 ? '' : fields[datesColumn]),
      coverUrl: coverColumn < 0 ? null : parseCoverUrl(fields[coverColumn]),
      pageCount: pagesColumn < 0 ? null : parsePageCount(fields[pagesColumn]),
      personalIsbn: explicitPersonalIsbn,
    };
  });
}

function readingState(status: string): ReadingState | null {
  if (status === 'read') return 'Read';
  if (status === 'did-not-finish') return 'DidNotFinish';
  if (status === 'currently-reading' || status === 'paused') return 'CurrentlyReading';
  if (status === 'to-read') return 'ToBeRead';
  return null;
}

function prepareRow(row: StoryGraphRow): PreparedRow {
  if (!['yes', 'no'].includes(row.owned)) return { kind: 'invalid', status: 'failed', message: 'Owned? must be Yes or No.' };
  const state = readingState(row.status);
  if (!state) return { kind: 'invalid', status: 'failed', message: `Unsupported StoryGraph read status: ${row.status || '(missing)'}.` };
  if (row.dateError) return { kind: 'invalid', status: 'failed', message: 'Dates Read must contain a valid date or chronological date range.' };

  const reading: ReadingHistoryInput = { state };
  if (state !== 'ToBeRead' && row.startDate) reading.startDate = row.startDate;
  if (state === 'Read' || state === 'DidNotFinish') {
    if (row.rating !== null) reading.rating = row.rating;
    // Leave an absent finish date out: Reading History applies its UTC default.
    if (row.finishDate) reading.finishDate = row.finishDate;
  }
  const trimmedIsbn = row.isbn.trim();
  const canonical = isbn13(trimmedIsbn);
  return {
    kind: 'eligible',
    canonical,
    lookupIsbn: canonical ?? (trimmedIsbn || null),
    isOwned: row.owned === 'yes',
    reading,
  };
}

function copyFields(row: StoryGraphRow): SuggestedFields & Pick<BulkImportRow, 'personalIsbn'> {
  const fields: SuggestedFields & Pick<BulkImportRow, 'personalIsbn'> = {};
  const format = storyGraphFormat(row.format);
  if (format) fields.format = format;
  if (row.coverUrl && /^https:\/\//i.test(row.coverUrl)) fields.coverUrl = row.coverUrl;
  if (row.pageCount != null && Number.isSafeInteger(row.pageCount) && row.pageCount > 0) fields.pageCount = row.pageCount;
  const personalIsbn = row.personalIsbn ? isbn13(row.personalIsbn) : null;
  if (personalIsbn) fields.personalIsbn = personalIsbn;
  return fields;
}

function bulkRow(row: StoryGraphRow, prepared: Extract<PreparedRow, { kind: 'eligible' }>, match?: ResolvedWork): BulkImportRow {
  const copy = copyFields(row);
  if (match?.titleAuthorMatch) delete copy.coverUrl;
  return {
    ...match?.suggestions,
    ...copy,
    isbn: prepared.lookupIsbn,
    ...(match ? { workId: match.workId } : {}),
    ...(match?.editionId ? { editionId: match.editionId } : {}),
    ...prepared.reading,
    isOwned: prepared.isOwned,
  };
}

function isKnownStatus(status: string): status is ImportStatus {
  return ['libraryAndHistory', 'historyOnly', 'libraryOnly', 'existing', 'needsLookup', 'failed'].includes(status);
}

function isEditionFormat(value: unknown): value is NonNullable<SuggestedFields['format']> {
  return value === 'Print' || value === 'Ebook' || value === 'Audiobook';
}

function consistent<T>(values: Array<T | null | undefined>): T | undefined {
  const present = values.filter((value): value is T => value != null && value !== '');
  if (!present.length) return undefined;
  const first = present[0];
  return present.every(value => value === first) ? first : undefined;
}

function fieldsFromEditions(editions: CatalogEdition[]): SuggestedFields {
  const fields: SuggestedFields = {};
  const coverUrl = firstEditionCover(editions);
  const pageCount = firstEditionPageCount(editions);
  const format = consistent(editions.map(edition => edition.format));
  if (coverUrl) fields.coverUrl = coverUrl;
  if (pageCount != null) fields.pageCount = pageCount;
  if (isEditionFormat(format)) fields.format = format;
  return fields;
}

function normalizeText(value: string) {
  return value.normalize('NFKD').replace(/\p{M}/gu, '').toLowerCase().replace(/[^\p{L}\p{N}]+/gu, ' ').trim();
}

function withoutLeadingArticle(title: string) {
  return title.replace(/^(?:the|an?)\s+(?=\S)/i, '');
}

function arabicPartNumber(title: string) {
  return title.replace(/\b(part|volume|book|chapter)\s+(viii|vii|iii|vi|iv|ii|ix|v|x|i)\b/gi,
    (_match, label: string, roman: string) => `${label} ${['i', 'ii', 'iii', 'iv', 'v', 'vi', 'vii', 'viii', 'ix', 'x'].indexOf(roman.toLowerCase()) + 1}`);
}

function importTitleKey(title: string) {
  return withoutLeadingArticle(arabicPartNumber(normalizeText(title)));
}

function firstEditionCover(editions: CatalogEdition[]) {
  return editions.map(edition => edition.coverUrl?.trim())
    .find(url => url && /^https:\/\//i.test(url) && URL.canParse(url));
}

function firstEditionPageCount(editions: CatalogEdition[]) {
  return editions.map(edition => edition.pageCount)
    .find(count => count != null && Number.isInteger(count) && count > 0 && count <= 2_147_483_647);
}

async function fillEditionSuggestions(api: LibraryApi, work: CatalogWork, signal: AbortSignal, track: TrackRequest,
  suggestions: SuggestedFields, offset: number | null, needCover: boolean, needPages: boolean) {
  if (work.inLibrary || work.readingState) return;
  try {
    while (offset !== null && ((needCover && !suggestions.coverUrl) || (needPages && !suggestions.pageCount))) {
      const currentOffset: number = offset;
      const page = await track(`Catalog edition suggestions (offset ${currentOffset})`,
        status => api.getCatalogEditions(work.workId, currentOffset, signal, status, true),
        data => `Editions returned: ${data.editions.length}.`);
      const cover = needCover ? firstEditionCover(page.editions) : undefined;
      const pages = needPages ? firstEditionPageCount(page.editions) : undefined;
      if (cover) suggestions.coverUrl ??= cover;
      if (pages) suggestions.pageCount ??= pages;
      offset = page.nextOffset != null && page.nextOffset > currentOffset ? page.nextOffset : null;
    }
  } catch {
    signal.throwIfAborted();
    // Cover and page count suggestions are optional.
  }
}

function compatibleAuthor(source: string[], candidate: string[]) {
  const normalizeName = (name: string) => normalizeText(name).replaceAll(' ', '');
  const candidateNames = new Set(candidate.map(normalizeName).filter(Boolean));
  return source.some(name => candidateNames.has(normalizeName(name)));
}

function exactIsbnMatches(works: CatalogWork[], canonical: string) {
  return works.flatMap(work => (work.editions ?? [])
    .filter(edition => [...(edition.isbn10 ?? []), ...(edition.isbn13 ?? [])].some(value => isbn13(value) === canonical))
    .map(edition => ({ work, edition })));
}

async function findRemoteIsbn(api: LibraryApi, row: StoryGraphRow, canonical: string, signal: AbortSignal, track: TrackRequest, searched: CatalogWork[]): Promise<ResolvedWork | null> {
  const works = await track('Catalog ISBN search', status => api.searchCatalog(canonical, signal, status, true),
    data => `Works returned: ${data.length}.`);
  searched.push(...works);
  const matches = exactIsbnMatches(works, canonical);
  let browsedCover: string | undefined;
  let browsedPages: number | null | undefined;
  let nextOffset: number | null = 0;
  if (!matches.length) {
    // The search projection can be incomplete. Browse in result order until a work has an exact match.
    for (const work of works) {
      let offset = 0;
      browsedCover = undefined;
      browsedPages = undefined;
      do {
        signal.throwIfAborted();
        const page = await track(`Catalog editions (${work.workId}, offset ${offset})`,
          status => api.getCatalogEditions(work.workId, offset, signal, status, true),
          data => `Editions returned: ${data.editions.length}.`);
        browsedCover ??= firstEditionCover(page.editions);
        browsedPages ??= firstEditionPageCount(page.editions);
        nextOffset = page.nextOffset != null && page.nextOffset > offset ? page.nextOffset : null;
        matches.push(...page.editions
          .filter(edition => [...(edition.isbn10 ?? []), ...(edition.isbn13 ?? [])].some(value => isbn13(value) === canonical))
          .map(edition => ({ work, edition })));
        if (page.nextOffset == null || page.nextOffset <= offset) break;
        offset = page.nextOffset;
      } while (true);
      if (matches.length) break;
    }
  }
  const first = matches[0];
  if (!first) return null;
  const workId = first.work.workId;
  const editions = matches.filter(match => match.work.workId === workId).map(match => match.edition);
  const editionIds = [...new Set(editions.map(edition => edition.editionId))];
  const suggestions = fieldsFromEditions(editions);
  const coverUrl = firstEditionCover(first.work.editions ?? []) ?? browsedCover;
  const pageCount = firstEditionPageCount(first.work.editions ?? []) ?? browsedPages;
  if (coverUrl) suggestions.coverUrl ??= coverUrl;
  if (pageCount) suggestions.pageCount ??= pageCount;
  await fillEditionSuggestions(api, first.work, signal, track, suggestions, nextOffset, !row.coverUrl, row.pageCount == null);
  return { workId, editionId: editionIds.length === 1 ? editionIds[0] : undefined, suggestions };
}

async function findByTitleAuthor(api: LibraryApi, row: StoryGraphRow, signal: AbortSignal, track: TrackRequest, searched: CatalogWork[]): Promise<WorkResolution> {
  const unresolved = (reason: string): WorkResolution => {
    const works = [...new Map(searched.map(work => [work.workId, work])).values()];
    const candidates = works.map(work => `“${work.title || '(missing title)'}” by ${work.authors.join(', ') || '(missing authors)'}`).join('; ');
    return { kind: 'unresolved', reason: `${reason} CSV: “${row.title || '(missing title)'}” by ${row.authors.join(', ') || '(missing authors)'}. Candidates: ${candidates || 'none returned'}.` };
  };
  if (!row.title.trim() || !row.authors.length) {
    return unresolved('A title and author are required when no work matches the ISBN.');
  }
  const fullTitle = row.title.trim();
  const title = importTitleKey(fullTitle);
  const colon = fullTitle.indexOf(':');
  const subtitle = colon < 0 ? '' : normalizeText(fullTitle.slice(colon + 1));
  const numberedSubtitle = /(?:^|\b(?:part|volume|vol|book|chapter|episode|season) )(?:(?:\d+|[ivxlcdm]+)\b)|^(?:part|volume|vol|book|chapter|episode|season)\b/;
  const mainTitle = subtitle && !numberedSubtitle.test(subtitle)
    ? fullTitle.slice(0, colon).trim() : '';
  const mainKey = importTitleKey(mainTitle);
  const author = row.authors[0].replace(/\b(\p{L}\.)(?=\p{L})/gu, '$1 ');
  const matchesTitle = (candidate: string) => {
    const key = importTitleKey(candidate);
    return key === title || (mainKey !== '' && key === mainKey);
  };
  async function search(titleQuery: string, operation: string) {
    const works = await track(operation, status => api.searchCatalog({ title: titleQuery, author }, signal, status, true),
      data => `Works returned: ${data.length}.`);
    searched.push(...works);
    for (const work of works) {
      if (!compatibleAuthor(row.authors, work.authors)) continue;
      if (matchesTitle(work.title)) return { work, edition: undefined };
      const edition = work.editions?.find(edition => matchesTitle(edition.title));
      if (edition) return { work, edition };
    }
  }
  const queries = new Set([fullTitle, withoutLeadingArticle(fullTitle), arabicPartNumber(fullTitle),
    arabicPartNumber(withoutLeadingArticle(fullTitle)), mainTitle, withoutLeadingArticle(mainTitle)]);
  let match;
  for (const query of queries) {
    if (!query) continue;
    match = await search(query, query === fullTitle ? 'Catalog title/author search' : `Catalog title/author retry (${query})`);
    if (match) break;
  }
  if (!match) return unresolved('No catalog work matched the exact title and author.');
  const { work, edition } = match;
  const editions = edition ? [edition] : work.editions ?? [];
  const suggestions = fieldsFromEditions(editions);
  const pageCount = firstEditionPageCount(work.editions ?? []);
  if (pageCount) suggestions.pageCount ??= pageCount;
  await fillEditionSuggestions(api, work, signal, track, suggestions, 0, !edition, row.pageCount == null);
  return { kind: 'resolved', work: { workId: work.workId, editionId: edition?.editionId, suggestions, titleAuthorMatch: true } };
}

async function resolveWork(api: LibraryApi, row: StoryGraphRow, canonical: string | null,
  signal: AbortSignal, track: TrackRequest): Promise<WorkResolution> {
  const searched: CatalogWork[] = [];
  if (canonical) {
    const isbnMatch = await findRemoteIsbn(api, row, canonical, signal, track, searched);
    if (isbnMatch) return { kind: 'resolved', work: isbnMatch };
  }
  return findByTitleAuthor(api, row, signal, track, searched);
}

export async function importStoryGraph(rows: StoryGraphRow[], api: LibraryApi, signal: AbortSignal,
  onResult: (result: ImportResult) => void, onProgress?: (progress: ImportProgress) => void): Promise<ImportResult[]> {
  const prepared = rows.map(prepareRow);
  const eligible = prepared.flatMap((entry, index) => entry.kind === 'eligible' ? [{ index, entry }] : []);
  const resultsByIndex = new Map<number, ImportResult>();
  const resolvedLookups = new Map<string, ResolvedWork>();
  const completedMemberships = new Map<string, boolean>(); // Whether the shelf membership is confirmed too.
  let completed = 0;

  function notify(book: ImportBook | undefined, pending: string | undefined, responses: ImportResponse[]) {
    if (!signal.aborted) onProgress?.({ book, pending, completed, responses: [...responses] });
  }

  function trackRequests(responses: ImportResponse[], book?: ImportBook): TrackRequest {
    return async (operation, send, describe) => {
      signal.throwIfAborted();
      notify(book, operation, responses);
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
        if (!signal.aborted) notify(book, undefined, responses);
      }
    };
  }

  signal.throwIfAborted();
  const batchResponses: ImportResponse[] = [];
  const bulk = eligible.length
    ? await trackRequests(batchResponses)(`Bulk import (eligible rows: ${eligible.length})`,
      status => api.bulkImportBooks(eligible.map(({ index, entry }) => bulkRow(rows[index], entry)), signal, status),
      data => `Row results returned: ${data.results.length}.`)
    : { results: [] };
  signal.throwIfAborted();
  if (!Array.isArray(bulk.results) || bulk.results.length !== eligible.length) {
    throw new Error('The bulk import returned an unexpected number of results.');
  }
  const bulkByRow = new Map(eligible.map(({ index }, resultIndex) => [index, bulk.results[resultIndex]]));

  // Publish completed rows immediately while retaining input order for the return value.
  for (const [index, row] of rows.entries()) {
    const entry = prepared[index];
    if (entry.kind === 'invalid') {
      const result: ImportResult = { title: row.title, isbn: row.isbn, responses: [], status: entry.status, message: entry.message };
      resultsByIndex.set(index, result);
      onResult(result);
      continue;
    }
    const local = bulkByRow.get(index);
    if (!local) throw new Error('The bulk import omitted this row.');
    if (local.status === 'needsLookup') continue;
    const responses: ImportResponse[] = [{ operation: 'Bulk import row', message: local.message || (isKnownStatus(local.status) ? importStatusLabels[local.status] : 'The bulk import returned an unknown result.'), failed: local.status === 'failed' || !isKnownStatus(local.status) }];
    const status = isKnownStatus(local.status) ? local.status : 'failed';
    const result: ImportResult = {
      title: row.title,
      isbn: row.isbn,
      responses,
      status,
      ...(status === 'failed' && !local.message && !isKnownStatus(local.status) ? { message: 'The bulk import returned an unknown result.' } : {}),
    };
    resultsByIndex.set(index, result);
    onResult(result);
  }
  completed = resultsByIndex.size;
  notify(undefined, undefined, batchResponses);

  for (const [index, row] of rows.entries()) {
    const entry = prepared[index];
    if (entry.kind !== 'eligible' || resultsByIndex.has(index)) continue;
    const local = bulkByRow.get(index);
    if (!local || local.status !== 'needsLookup') throw new Error('The bulk import returned an invalid row result.');
    const responses: ImportResponse[] = [{ operation: 'Bulk import row', message: local.message || 'Catalog lookup needed.' }];
    const book = { title: row.title, isbn: row.isbn };
    let result: ImportResult;
    try {
      const track = trackRequests(responses, book);
      const lookupKey = JSON.stringify([entry.canonical, normalizeText(row.title), row.authors.map(normalizeText).sort()]);
      const known = resolvedLookups.get(lookupKey);
      const resolution = known ? { kind: 'resolved' as const, work: known }
        : await resolveWork(api, row, entry.canonical, signal, track);
      signal.throwIfAborted();
      if (resolution.kind === 'unresolved') {
        result = { title: row.title, isbn: row.isbn, responses, status: 'needsLookup', message: resolution.reason };
      } else if (completedMemberships.has(resolution.work.workId) &&
        (!entry.isOwned || completedMemberships.get(resolution.work.workId))) {
        resolvedLookups.set(lookupKey, resolution.work);
        result = { ...book, responses, status: 'existing', message: 'This import already completed the requested memberships.' };
      } else {
        const remote = await track('Bulk import resolved work', status => api.bulkImportBooks([
          bulkRow(row, entry, resolution.work),
        ], signal, status), data => `Row results returned: ${data.results.length}.`);
        if (!Array.isArray(remote.results) || remote.results.length !== 1) throw new Error('The resolved-work import returned an unexpected number of results.');
        const remoteResult = remote.results[0];
        if (!isKnownStatus(remoteResult.status)) {
          result = { title: row.title, isbn: row.isbn, responses: [...responses, { operation: 'Bulk import resolved work', message: 'The resolved-work import returned an unknown result.', failed: true }], status: 'failed', message: 'The resolved-work import returned an unknown result.' };
        } else if (remoteResult.status === 'needsLookup') {
          result = { title: row.title, isbn: row.isbn, responses, status: 'needsLookup', message: remoteResult.message || 'The resolved work still needs review.' };
        } else {
          responses.push({ operation: 'Bulk import resolved work', message: remoteResult.message || importStatusLabels[remoteResult.status], failed: remoteResult.status === 'failed' });
          result = { title: row.title, isbn: row.isbn, responses, status: remoteResult.status, ...(remoteResult.status === 'failed' && remoteResult.message ? { message: remoteResult.message } : {}) };
          if (remoteResult.status !== 'failed') {
            resolvedLookups.set(lookupKey, resolution.work);
            completedMemberships.set(resolution.work.workId, entry.isOwned);
          }
        }
      }
    } catch (error) {
      signal.throwIfAborted();
      const failure = [...responses].reverse().find(response => response.failed);
      result = {
        title: row.title,
        isbn: row.isbn,
        responses,
        status: 'failed',
        message: failure?.message ?? (error instanceof Error ? error.message : 'Catalog provider lookup failed.'),
      };
    }
    resultsByIndex.set(index, result);
    completed++;
    onResult(result);
    notify(book, undefined, responses);
  }

  const ordered = rows.map((row, index) => {
    const result = resultsByIndex.get(index);
    if (!result) throw new Error(`The import did not produce a result for row ${index + 1}.`);
    return result;
  });
  return ordered;
}
