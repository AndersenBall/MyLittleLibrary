import { useEffect, useRef, useState } from 'react';
import type { BookGalleryEntry, LibraryApi } from '../api/api';
import { BookDetailsDialog } from '../books/BookDetailsDialog';

const pageSize = 25;
const dateFormat = new Intl.DateTimeFormat(undefined, { month: 'short', day: 'numeric', timeZone: 'UTC' });

export function StatsBooks({ api, view, year, month, periodLabel, revision, count, onChange }: {
  api: LibraryApi; view: 'history' | 'library'; year: number; month?: number; periodLabel: string;
  revision: number; count: number; onChange: () => void;
}) {
  const [open, setOpen] = useState(false);
  const [started, setStarted] = useState(false);
  const [selected, setSelected] = useState<BookGalleryEntry>();
  const changed = useRef(false);
  const summary = useRef<HTMLElement>(null);
  const subject = view === 'library' ? 'books added to library' : 'books finished';

  function refresh() {
    summary.current?.focus();
    onChange();
  }

  return <>
    <details className="stats-counts" onToggle={event => {
      setOpen(event.currentTarget.open);
      if (event.currentTarget.open) setStarted(true);
    }}>
      <summary ref={summary}>View {subject} in {periodLabel}</summary>
      {started && (count === 0 ? <p className="stats-note">No {subject} in this period.</p> :
        <StatsBookList key={`${year}-${month}-${revision}`} api={api} view={view} year={year} month={month}
          open={open} subject={subject} onSelect={book => { changed.current = false; setSelected(book); }} />)}
    </details>
    {selected && <BookDetailsDialog api={api} workId={selected.workId} title={selected.title} collection={view === 'library' ? 'library' : 'reading history'}
      onClose={() => {
        setSelected(undefined);
        if (changed.current) refresh();
      }} onRemove={() => { if (!changed.current) refresh(); }} onChange={() => { changed.current = true; }} />}
  </>;
}

function StatsBookList({ api, view, year, month, open, subject, onSelect }: {
  api: LibraryApi; view: 'history' | 'library'; year: number; month?: number;
  open: boolean; subject: string; onSelect: (book: BookGalleryEntry) => void;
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
    const lastDay = new Date(0);
    lastDay.setUTCFullYear(year, month ?? 12, 0);
    const from = `${yearPart}-${monthPart}-01`;
    const periodEnd = lastDay.toISOString().slice(0, 10);
    const today = new Date().toISOString().slice(0, 10);
    const to = periodEnd < today ? periodEnd : today;
    const dateFilters = view === 'library' ? { addedFrom: from, addedTo: to } :
      { state: 'Read' as const, finishedFrom: from, finishedTo: to };
    void api.listBooks({ view, ...dateFilters, page: request.page, pageSize }, controller.signal)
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
  }, [api, view, year, month, open, request, loading]);

  useEffect(() => {
    if (!open || loading || result.failed || !result.hasMore || !end.current) return;
    const observer = new IntersectionObserver(([entry]) => {
      if (entry.isIntersecting) setRequest({ page: request.page + 1 });
    }, { root: viewport.current, rootMargin: '0px 0px 44px' });
    observer.observe(end.current);
    return () => observer.disconnect();
  }, [open, loading, result.failed, result.hasMore, request]);

  return <>
    {(result.items.length > 0 || result.hasMore) && <div className="stats-book-list" ref={viewport}>
      <ul>
        {result.items.map(book => {
          const date = view === 'library' ? book.addedToLibraryAt?.slice(0, 10) : book.finishDate;
          return <li key={book.workId}>
            <button type="button" title={book.title} aria-haspopup="dialog" onClick={event => {
              // Safari doesn't focus buttons on pointer activation; the dialog needs an opener to restore.
              event.currentTarget.focus();
              onSelect(book);
            }}>
              <span>{book.title}</span>
              {date && <time dateTime={date}>{dateFormat.format(new Date(`${date}T00:00:00Z`))}</time>}
            </button>
          </li>;
        })}
      </ul>
      {result.hasMore && <div ref={end} aria-hidden="true" />}
    </div>}
    {loading ? <p className="stats-note" role="status">Loading {subject}…</p> : result.failed ?
      <p className="stats-note" role="alert">Couldn’t load {subject}. <button className="stats-retry" type="button"
        onClick={() => setRequest({ page: request.page })}>Retry</button></p> :
      !result.hasMore && result.items.length === 0 && <p className="stats-note">No {subject} in this period.</p>}
  </>;
}
