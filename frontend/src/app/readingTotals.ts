import type { GalleryBook, ReadGalleryBook } from '../api/api';

export function countFinishedInPastYear(books: readonly (GalleryBook | ReadGalleryBook)[], now = new Date()) {
  const start = new Date(now);
  start.setUTCFullYear(start.getUTCFullYear() - 1);
  // Clamp February 29 to February 28 when the prior year is not a leap year.
  if (start.getUTCMonth() !== now.getUTCMonth()) start.setUTCDate(0);

  const from = start.toISOString().slice(0, 10);
  const today = now.toISOString().slice(0, 10);
  return books.filter(book => 'endDate' in book && book.endDate && book.endDate >= from && book.endDate <= today).length;
}
