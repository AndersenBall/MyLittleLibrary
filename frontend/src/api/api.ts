import { createClient } from './generated/client';
import type { BulkImportRow, CopyDetails, EditionFormat, ListBooksData, ReadingState, SaveBookRequest, SaveBookShelfRequest, UpdateBookReadingStateRequest, UpdateBookReviewRequest } from './generated/types.gen';
import {
  bulkImportBooks, getBookDetails, getBookShelf, getCatalogEditions as editions, getLibraryStats, listBooks,
  removeFromLibrary, removeReadingState, saveBook, searchCatalog as search, updateBookCopy,
  saveBookShelf, updateBookReadingState, updateBookReview,
} from './generated/sdk.gen';
export type {
  BookDetails, BookGalleryEntry, BookShelfLayout, SaveBookShelfRequest, BulkImportResult, BulkImportRow, BulkImportResponse,
  CatalogEdition, CatalogWork, CopyDetails, EditionFormat, ReadingState,
} from './generated/types.gen';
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
  let pendingShelfSave: Promise<unknown> | undefined;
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
    async getStats(signal?: AbortSignal) {
      return (await getLibraryStats({ client, signal, throwOnError: true })).data;
    },
    async getBookShelf(signal: AbortSignal) {
      // Reopening the tab must not load a layout older than an in-flight save.
      await pendingShelfSave?.catch(() => undefined);
      return (await getBookShelf({ client, signal, throwOnError: true })).data;
    },
    async saveBookShelf(body: SaveBookShelfRequest) {
      const request = saveBookShelf({ client, body, keepalive: true, throwOnError: true });
      pendingShelfSave = request;
      try { await request; }
      finally { if (pendingShelfSave === request) pendingShelfSave = undefined; }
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
    async updateBookCopy(workId: string, body: CopyDetails) {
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
