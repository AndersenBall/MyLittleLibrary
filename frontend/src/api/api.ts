import { createClient } from './generated/client';
import type { BulkImportRow, CopyDetails, UpdateBookReadingStateRequest, UpdateBookReviewRequest } from './generated/types.gen';
import { addLibraryBook as add, bulkImportLibraryBooks, getLibraryBookDetails, getReadBookDetails, getCatalogEditions as editions, getLibraryBooks as list, getLibraryStats, getReadBooks as listRead, markBookAsRead as markRead, removeLibraryBook, removeReadBook, searchCatalog as search, updateBookReadingState, updateBookReview, updateLibraryBookCopy, updateReadBookCopy } from './generated/sdk.gen';
export type { BookDetails, BulkImportResult, BulkImportRow, BulkImportResponse, CatalogEdition, CatalogWork, CopyDetails, EditionFormat, GalleryBook, ReadGalleryBook, ReadingState } from './generated/types.gen';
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
  // The API's fallback authorization policy applies even without per-route OpenAPI security metadata.
  if (getAccessToken) client.interceptors.request.use(async request => {
    request.headers.set('Authorization', `Bearer ${await getAccessToken()}`);
    return request;
  });
  return {
    async searchCatalog(q: string, signal?: AbortSignal, onStatus?: StatusObserver) {
      return (await search({ client, query: { q }, signal, fetch: observeStatus(onStatus), throwOnError: true })).data;
    },
    async getCatalogEditions(workId: string, offset: number, signal: AbortSignal, onStatus?: StatusObserver) {
      return (await editions({ client, path: { workId }, query: { offset }, signal, fetch: observeStatus(onStatus), throwOnError: true })).data;
    },
    async getLibraryBooks(signal?: AbortSignal) {
      return (await list({ client, signal, throwOnError: true })).data;
    },
    async getReadBooks(signal?: AbortSignal) {
      return (await listRead({ client, signal, throwOnError: true })).data;
    },
    async getStats(signal?: AbortSignal) {
      return (await getLibraryStats({ client, signal, throwOnError: true })).data;
    },
    async getBookDetails(collection: BookCollection, workId: string, signal?: AbortSignal) {
      const get = collection === 'library' ? getLibraryBookDetails : getReadBookDetails;
      return (await get({ client, path: { workId }, signal, throwOnError: true })).data;
    },
    async addLibraryBook(workId: string, copy: CopyDetails, editionId?: string) {
      return (await add({ client, body: { workId, editionId, ...copy }, throwOnError: true })).data;
    },
    async bulkImportBooks(rows: BulkImportRow[], signal: AbortSignal, onStatus?: StatusObserver) {
      return (await bulkImportLibraryBooks({ client, body: { rows }, signal, fetch: observeStatus(onStatus), throwOnError: true })).data;
    },
    async markBookAsRead(workId: string, entry: ReadingHistoryInput, copy: CopyDetails = {}, editionId?: string) {
      return (await markRead({ client, body: { workId, editionId, ...entry, ...copy }, throwOnError: true })).data;
    },
    async removeLibraryBook(workId: string) {
      await removeLibraryBook({ client, path: { workId }, throwOnError: true });
    },
    async removeReadBook(workId: string) {
      await removeReadBook({ client, path: { workId }, throwOnError: true });
    },
    async updateBookReadingState(workId: string, entry: ReadingHistoryInput) {
      await updateBookReadingState({ client, path: { workId }, body: entry, throwOnError: true });
    },
    async updateBookReview(workId: string, review: BookReview) {
      await updateBookReview({ client, path: { workId }, body: review, throwOnError: true });
    },
    async updateBookCopy(collection: BookCollection, workId: string, body: CopyDetails) {
      if (collection === 'library')
        return (await updateLibraryBookCopy({ client, path: { workId }, body, throwOnError: true })).data;
      return (await updateReadBookCopy({ client, path: { workId }, body, throwOnError: true })).data;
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
