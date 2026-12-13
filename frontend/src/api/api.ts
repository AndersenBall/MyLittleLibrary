import { createClient } from './generated/client';
import type { BulkImportRow, EditionFormat, GetLibraryStatsData, ListBooksData, ReadingState, SaveBookRequest, SaveBookShelfRequest, UpdateBookCopyRequest, UpdateBookReadingStateRequest, UpdateBookReviewRequest } from './generated/types.gen';
import {
  bulkImportBooks, createBookShelfPage, getBookDetails, getBookShelf, getBookShelfPage,
  getCatalogEditions as editions, getLibraryStats, listBooks, listBookShelfPages,
  removeFromLibrary, removeReadingState, saveBook, searchCatalog as search, updateBookCopy,
  saveBookShelf, saveBookShelfPage, updateBookReadingState, updateBookReview,
} from './generated/sdk.gen';
export type {
  BookDetails, BookGalleryEntry, BookShelfLayout, BookShelfPageSummary, SaveBookShelfRequest, BulkImportResult, BulkImportRow, BulkImportResponse,
  CatalogEdition, CatalogWork, EditionFormat, ReadingState, UpdateBookCopyRequest,
} from './generated/types.gen';
export type CopyDetails = Omit<UpdateBookCopyRequest, 'libraryAddedDate'>;
export type GalleryQuery = Omit<ListBooksData['query'], 'view' | 'state' | 'format' | 'minRating'> & {
  view: 'library' | 'history';
  state?: ReadingState;
  format?: EditionFormat;
  minRating?: number;
  unrated?: boolean;
};
export type BookCollection = 'library' | 'reading history';
export type BookReview = UpdateBookReviewRequest;
export type ReadingHistoryInput = UpdateBookReadingStateRequest;
export type StatusObserver = (status: number) => void;

function observeStatus(onStatus?: StatusObserver): typeof fetch | undefined {
  if (!onStatus) return;
  return async (input, init) => {
    const response = await globalThis.fetch(input, init);
    onStatus(response.status);
    return response;
  };
}

export function createLibraryApi(getAccessToken?: () => Promise<string>) {
  const client = createClient({ baseUrl: window.location.origin, cache: 'no-store', redirect: 'error' });
  const pendingShelfSaves = new Map<string, Promise<unknown>>();
  let shelfWrite: Promise<unknown> | undefined;
  function writeShelf<T>(write: () => Promise<T>) {
    // Pages share one owner document. Serialize writes from this client.
    const request = Promise.resolve(shelfWrite).catch(() => undefined).then(write);
    shelfWrite = request;
    return request.finally(() => { if (shelfWrite === request) shelfWrite = undefined; });
  }
  // The API's fallback authorization policy applies even without per-route OpenAPI security metadata.
  if (getAccessToken) client.interceptors.request.use(async request => {
    request.headers.set('Authorization', `Bearer ${await getAccessToken()}`);
    return request;
  });
  return {
    async searchCatalog(query: string | { title: string; author: string }, signal?: AbortSignal, onStatus?: StatusObserver, englishOnly?: boolean) {
      return (await search({ client, query: { ...(typeof query === 'string' ? { q: query } : query), englishOnly }, signal, fetch: observeStatus(onStatus), throwOnError: true })).data;
    },
    async getCatalogEditions(workId: string, offset: number, signal: AbortSignal, onStatus?: StatusObserver, englishOnly?: boolean) {
      return (await editions({ client, path: { workId }, query: { offset, englishOnly }, signal, fetch: observeStatus(onStatus), throwOnError: true })).data;
    },
    async listBooks({ minRating, ...query }: GalleryQuery, signal: AbortSignal) {
      return (await listBooks({ client, query: { ...query, minRating: minRating?.toString() }, signal, throwOnError: true })).data;
    },
    async getStats(signal: AbortSignal, query?: GetLibraryStatsData['query']) {
      return (await getLibraryStats({ client, query, signal, throwOnError: true })).data;
    },
    async listBookShelfPages(signal: AbortSignal) {
      return (await listBookShelfPages({ client, signal, throwOnError: true })).data;
    },
    async createBookShelfPage(previousPageId: string) {
      return (await writeShelf(() => createBookShelfPage({ client, body: { previousPageId }, throwOnError: true }))).data;
    },
    async getBookShelf(pageId: string, signal: AbortSignal) {
      // Reopening the tab must not load a layout older than an in-flight save.
      await pendingShelfSaves.get(pageId)?.catch(() => undefined);
      const options = { client, signal, throwOnError: true } as const;
      return (await (pageId === 'main' ? getBookShelf(options) : getBookShelfPage({ ...options, path: { pageId } }))).data;
    },
    async saveBookShelf(pageId: string, body: SaveBookShelfRequest) {
      const options = { client, body, keepalive: true, throwOnError: true } as const;
      const request = writeShelf(() => pageId === 'main' ? saveBookShelf(options) : saveBookShelfPage({ ...options, path: { pageId } }));
      pendingShelfSaves.set(pageId, request);
      try { await request; }
      finally { if (pendingShelfSaves.get(pageId) === request) pendingShelfSaves.delete(pageId); }
    },
    async getBookDetails(workId: string, signal?: AbortSignal) {
      return (await getBookDetails({ client, path: { workId }, signal, throwOnError: true })).data;
    },
    async saveBook(body: SaveBookRequest) {
      return (await saveBook({ client, body, throwOnError: true })).data;
    },
    async bulkImportBooks(rows: BulkImportRow[], signal: AbortSignal, onStatus?: StatusObserver) {
      return (await bulkImportBooks({ client, body: { rows }, signal, fetch: observeStatus(onStatus), throwOnError: true })).data;
    },
    async removeFromLibrary(workId: string) {
      await removeFromLibrary({ client, path: { workId }, throwOnError: true });
    },
    async removeReadingState(workId: string) {
      await removeReadingState({ client, path: { workId }, throwOnError: true });
    },
    async updateBookReadingState(workId: string, body: ReadingHistoryInput) {
      await updateBookReadingState({ client, path: { workId }, body, throwOnError: true });
    },
    async updateBookReview(workId: string, body: BookReview) {
      await updateBookReview({ client, path: { workId }, body, throwOnError: true });
    },
    async updateBookCopy(workId: string, body: UpdateBookCopyRequest) {
      return (await updateBookCopy({ client, path: { workId }, body, throwOnError: true })).data;
    },
  };
}

export type LibraryApi = ReturnType<typeof createLibraryApi>;

export function apiMessage(error: unknown, fallback: string) {
  if (!error || typeof error !== 'object') return fallback;
  if ('detail' in error && typeof error.detail === 'string') return error.detail;
  if ('title' in error && typeof error.title === 'string') return error.title;
  return fallback;
}
