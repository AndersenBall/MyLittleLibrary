import { useEffect, useRef, useState } from 'react';
import type { BookGalleryEntry, LibraryApi } from '../api/api';
import { BookDetailsDialog } from '../books/BookDetailsDialog';

const pageSize = 25;
const finishDateFormat = new Intl.DateTimeFormat(undefined, { month: 'short', day: 'numeric', timeZone: 'UTC' });

export function FinishedBooks({ api, year, month, periodLabel, onChange }: {
  api: LibraryApi; year: number; month?: number; periodLabel: string; onChange: () => void;
}) {
  const [open, setOpen] = useState(false);
  const [started, setStarted] = useState(false);
  const [selected, setSelected] = useState<BookGalleryEntry>();
  const [revision, setRevision] = useState(0);
  const changed = useRef(false);
  const summary = useRef<HTMLElement>(null);

  function refresh() {
    summary.current?.focus();
    setRevision(current => current + 1);
    onChange();
  }

  return <>
    <details className="stats-counts" onToggle={event => {
      setOpen(event.currentTarget.open);
      if (event.currentTarget.open) setStarted(true);
    }}>
      <summary ref={summary}>View books finished in {periodLabel}</summary>
      {started && <FinishedBookList key={`${year}-${month}-${revision}`} api={api} year={year} month={month}
        open={open} onSelect={book => { changed.current = false; setSelected(book); }} />}
    </details>
    {selected && <BookDetailsDialog api={api} workId={selected.workId} title={selected.title} collection="reading history"
      onClose={() => {
        setSelected(undefined);
        if (changed.current) refresh();
      }} onRemove={() => { if (!changed.current) refresh(); }} onChange={() => { changed.current = true; }} />}
  </>;
}

function FinishedBookList({ api, year, month, open, onSelect }: {
  api: LibraryApi; year: number; month?: number; open: boolean; onSelect: (book: BookGalleryEntry) => void;
}) {
  const [request, setRequest] = useState({ page: 1 });
  const [result, setResult] = useState<{ items: BookGalleryEntry[]; hasMore: boolean; completed?: typeof request; failed?: boolean }>({
    items: [], hasMore: false,
  });
  const viewport = useRef<HTMLDivElement>(null);
  const end = useRef<HTMLDivElement>(null);
  const loading = request !== result.completed;

  useEffect(() => {
    if (!open || !loading) return;
    const controller = new AbortController();
    const yearPart = String(year).padStart(4, '0');
    const monthPart = String(month ?? 1).padStart(2, '0');
    const lastDay = month === undefined ? 31 : new Date(Date.UTC(year, month, 0)).getUTCDate();
    const finishedFrom = `${yearPart}-${monthPart}-01`;
    const finishedTo = `${yearPart}-${month === undefined ? '12' : monthPart}-${lastDay}`;
    void api.listBooks({ view: 'history', state: 'Read', finishedFrom, finishedTo, page: request.page, pageSize }, controller.signal)
      .then(data => {
        if (controller.signal.aborted) return;
        setResult(current => ({
          items: [...current.items, ...data.items],
          hasMore: data.page * data.pageSize < data.totalCount,
          completed: request,
        }));
      }).catch(() => {
        if (!controller.signal.aborted) setResult(current => ({ ...current, completed: request, failed: true }));
      });
    return () => controller.abort();
  }, [api, year, month, open, request, loading]);

  useEffect(() => {
    if (!open || loading || result.failed || !result.hasMore || !end.current) return;
    const observer = new IntersectionObserver(([entry]) => {
      if (entry.isIntersecting) setRequest({ page: request.page + 1 });
    }, { root: viewport.current, rootMargin: '0px 0px 44px' });
    observer.observe(end.current);
    return () => observer.disconnect();
  }, [open, loading, result.failed, result.hasMore, request]);

  return <>
    {result.items.length > 0 && <div className="stats-finished-books" ref={viewport}>
      <ul>
        {result.items.map(book => <li key={book.workId}>
          <button type="button" title={book.title} aria-haspopup="dialog" onClick={event => {
            // Safari doesn't focus buttons on pointer activation; the dialog needs an opener to restore.
            event.currentTarget.focus();
            onSelect(book);
          }}>
            <span>{book.title}</span>
            {book.finishDate && <time dateTime={book.finishDate}>{finishDateFormat.format(new Date(`${book.finishDate}T00:00:00Z`))}</time>}
          </button>
        </li>)}
      </ul>
      {result.hasMore && <div ref={end} aria-hidden="true" />}
    </div>}
    {loading ? <p className="stats-note" role="status">Loading finished books…</p> : result.failed ?
      <p className="stats-note" role="alert">Couldn’t load finished books. <button className="stats-retry" type="button"
        onClick={() => setRequest({ page: request.page })}>Retry</button></p> :
      result.items.length === 0 && <p className="stats-note">No books finished in this period.</p>}
  </>;
}
