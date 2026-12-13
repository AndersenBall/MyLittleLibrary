import { lazy, Suspense, useCallback, useEffect, useReducer, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { type BookCollection, type BookGalleryEntry, type GalleryQuery, type LibraryApi } from '../api/api';
import { Stars, readingStateLabels } from '../books/BookRating';
import { BookDetailsDialog } from '../books/BookDetailsDialog';
import { Cover } from '../books/Cover';
import { editionFormatLabel } from '../books/editionFormatLabel';
import ImportExportPage from '../import-export/ImportExportPage';
import AddBooks from './AddBooks';
import BookShelfPage from '../book-shelf/BookShelfPage';
import { paths, routeForPath, type Route } from './routes';

const StatsPage = lazy(() => import('../stats/StatsPage'));
const PAGE_SIZE = 25;
const states = ['Read', 'ToBeRead', 'CurrentlyReading', 'DidNotFinish'] as const;
const formats = ['Print', 'Ebook', 'Audiobook'] as const;
const dateFilters = [
  ['finishedFrom', 'Finished from'], ['finishedTo', 'Finished to'],
] as const;
type FilterState = Omit<GalleryQuery, 'view' | 'page' | 'pageSize'>;


function routeFromLocation(): Route { return routeForPath(window.location.pathname); }

function Shell({ route, navigate, signOut, children }: { route: Route; navigate: (route: Route) => void; signOut?: () => void; children: ReactNode }) {
  return (
    <div className="app-shell">
      <header className="site-header">
        <a className="brand" href="/" onClick={(event) => { event.preventDefault(); navigate('library'); }} aria-label="My Little Library home"><span className="brand-mark">▰</span><span>My Little Library</span></a>
        <nav aria-label="Primary navigation">
          <a className={route === 'library' ? 'active' : ''} aria-current={route === 'library' ? 'page' : undefined} href={paths.library} onClick={(event) => { event.preventDefault(); navigate('library'); }}>My Library</a>
          <a className={route === 'read' ? 'active' : ''} aria-current={route === 'read' ? 'page' : undefined} href={paths.read} onClick={(event) => { event.preventDefault(); navigate('read'); }}>Reading History</a>
          <a className={route === 'bookShelf' ? 'active' : ''} aria-current={route === 'bookShelf' ? 'page' : undefined} href={paths.bookShelf} onClick={(event) => { event.preventDefault(); navigate('bookShelf'); }}>Book Shelf</a>
          <a className={route === 'stats' ? 'active' : ''} aria-current={route === 'stats' ? 'page' : undefined} href={paths.stats} onClick={(event) => { event.preventDefault(); navigate('stats'); }}>Stats</a>
          <a className={route === 'add' ? 'active' : ''} aria-current={route === 'add' ? 'page' : undefined} href={paths.add} onClick={(event) => { event.preventDefault(); navigate('add'); }}>Add Books</a>
          {signOut && <button className="button button-secondary" type="button" onClick={signOut}>Sign out</button>}
        </nav>
      </header>
      <main>{children}</main><footer><span>Build a shelf of stories worth keeping.</span><span>My Little Library</span></footer>
    </div>
  );
}

function Gallery({ navigate, api, readingHistory }: { navigate: (route: Route) => void; api: LibraryApi; readingHistory: boolean }) {
  const [books, setBooks] = useState<BookGalleryEntry[]>([]);
  const [selected, setSelected] = useState<BookGalleryEntry | null>(null);
  const [status, setStatus] = useState<'loading' | 'ready' | 'error'>('loading');
  const [stats, setStats] = useState<Awaited<ReturnType<LibraryApi['getStats']>> | 'error'>();
  const [statsRevision, refreshStats] = useReducer((revision: number) => revision + 1, 0);
  const [pageRevision, refreshPage] = useReducer((revision: number) => revision + 1, 0);
  const [filters, setFilters] = useState<FilterState>({});
  const [dateRevisions, setDateRevisions] = useState<Partial<Record<(typeof dateFilters)[number][0], number>>>({});

  const [page, setPage] = useState(1);
  const [totalCount, setTotalCount] = useState(0);
  const heading = useRef<HTMLHeadingElement>(null);
  const cardOpener = useRef<HTMLButtonElement>(null);
  const collection: BookCollection = readingHistory ? 'reading history' : 'library';
  const view = readingHistory ? 'history' : 'library';
  const hasFilters = Object.values(filters).some(Boolean);
  const invalidRange = filters.finishedFrom && filters.finishedTo && filters.finishedFrom > filters.finishedTo;
  const filterError = invalidRange ? 'The end of each date range must be on or after its start.' : null;
  const lastPage = Math.max(1, Math.ceil(totalCount / PAGE_SIZE));

  useEffect(() => {
    if (filterError) return;
    const controller = new AbortController();
    const { signal } = controller;
    setStatus('loading');
    void api.listBooks({ ...filters, view, page, pageSize: PAGE_SIZE }, signal).then(result => {
      if (signal.aborted) return;
      const validPage = Math.max(1, Math.ceil(result.totalCount / result.pageSize));
      if (page > validPage) { setPage(validPage); return; }
      setBooks(result.items);
      setTotalCount(result.totalCount);
      setStatus('ready');
    }).catch(() => { if (!signal.aborted) setStatus('error'); });
    return () => controller.abort();
  }, [api, filters, filterError, page, pageRevision, view]);
  useEffect(() => {
    const controller = new AbortController();
    void api.getStats(controller.signal).then(data => { if (!controller.signal.aborted) setStats(data); }).catch(() => { if (!controller.signal.aborted) setStats('error'); });
    return () => controller.abort();
  }, [api, statsRevision]);
  const updateFilter = (key: keyof FilterState, value: string) => {
    const filterValue = value ? key === 'minRating' ? Number(value) : value : undefined;
    setFilters(current => current[key] === filterValue ? current : { ...current, [key]: filterValue });
    setPage(1);
  };
  const updateRatingFilter = (value: string) => {
    setFilters(current => ({
      ...current,
      minRating: value && value !== 'none' ? Number(value) : undefined,
      unrated: value === 'none' ? true : undefined,
    }));
    setPage(1);
  };
  // Keep the native picker uncontrolled so Safari's Reset can clear its DOM value.
  // App-level clears remount the field to discard even uncommitted picker edits.
  const clearDate = (key: (typeof dateFilters)[number][0]) => {
    setDateRevisions(current => ({ ...current, [key]: (current[key] ?? 0) + 1 }));
    updateFilter(key, '');
  };
  const clearFilters = () => {
    setDateRevisions(current => Object.fromEntries(dateFilters.map(([key]) => [key, (current[key] ?? 0) + 1])));
    setFilters({});
    setPage(1);
  };
  const refreshGallery = () => { refreshPage(); refreshStats(); };
  const closeDetails = () => {
    setSelected(null);
    (cardOpener.current?.isConnected ? cardOpener.current : heading.current)?.focus();
  };

  return <section className="page library-page">
    <div className="page-heading gallery-heading">
      <div className="gallery-heading-content"><p className="eyebrow">{readingHistory ? 'Your reading log' : 'Your collection'}</p><h1 ref={heading} tabIndex={-1}>{readingHistory ? 'Reading History' : 'My Library'}</h1><p className="lede">{readingHistory ? 'Track what you want to read, what you’re reading, and what you’ve finished or set aside.' : 'A home for the books you want to remember.'}</p></div>
      {stats === 'error' ? <p className="gallery-totals">Book totals unavailable.</p> : stats && <p className="gallery-totals">{readingHistory ? <><span>Finished in the past year: <strong>{stats.booksReadInPastYear.toLocaleString()}</strong></span><span>Read all time: <strong>{stats.booksRead.toLocaleString()}</strong></span></> : <span>Books in your library: <strong>{stats.libraryBooks.toLocaleString()}</strong></span>}</p>}
      <button className="button button-primary" type="button" onClick={() => navigate('add')}>＋ Add Books</button>
    </div>
    <div className="gallery-filters" role="group" aria-label="Filter books">
      <label>Status<select value={filters.state ?? ''} onChange={event => updateFilter('state', event.target.value)}><option value="">All statuses</option>{states.map(value => <option key={value} value={value}>{readingStateLabels[value]}</option>)}</select></label>
      {dateFilters.map(([key, label]) => <div key={key} className="gallery-date-filter">
        <label htmlFor={`gallery-${key}`}>{label}</label>
        <button className="gallery-clear-date" type="button" aria-label={`Clear ${label.toLowerCase()} date`} onClick={() => clearDate(key)}>Clear</button>
        <input key={dateRevisions[key] ?? 0} id={`gallery-${key}`} type="date" min="0001-01-01" max="9999-12-31"
          onInput={event => updateFilter(key, event.currentTarget.value)} onChange={event => updateFilter(key, event.currentTarget.value)} />
      </div>)}
      <label>Format<select value={filters.format ?? ''} onChange={event => updateFilter('format', event.target.value)}><option value="">All formats</option>{formats.map(value => <option key={value} value={value}>{value}</option>)}</select></label>
      <label>Rating<select value={filters.unrated ? 'none' : filters.minRating?.toString() ?? ''} onChange={event => updateRatingFilter(event.target.value)}><option value="">Any rating</option><option value="none">No rating</option>{[1, 1.5, 2, 2.5, 3, 3.5, 4, 4.5, 5].map(value => <option key={value} value={value}>{value}+ stars</option>)}</select></label>
      <button className="button button-secondary" type="button" onClick={clearFilters}>Clear filters</button>
    </div>
    {filterError && <p className="status-panel error" role="alert">{filterError}</p>}
    {!filterError && status === 'loading' && <div className="status-panel" role="status"><span className="spinner" />Loading your {collection}…</div>}
    {!filterError && status === 'error' && <div className="status-panel error" role="alert"><strong>We couldn’t load your {collection}.</strong><span>Check your connection and try again.</span><button className="button button-secondary" type="button" onClick={refreshPage}>Retry</button></div>}
    {!filterError && status === 'ready' && <p className="gallery-match-count" role="status">{totalCount.toLocaleString()} {totalCount === 1 ? 'book' : 'books'} matched</p>}
    {!filterError && status === 'ready' && books.length === 0 && <div className="empty-state"><div className="empty-art"><span>✦</span><span>▱</span><span>✧</span></div><h2>{hasFilters ? 'No books match these filters' : readingHistory ? 'No reading history yet' : 'Your shelf is waiting'}</h2><p>{hasFilters ? 'Try adjusting your filters or clear them to see every book.' : readingHistory ? 'Find a book in the catalog and choose a reading state.' : 'Search the catalog to find your next favorite book, then add it here.'}</p>{hasFilters ? <button className="button button-secondary" type="button" onClick={clearFilters}>Clear filters</button> : <button className="button button-primary" type="button" onClick={() => navigate('add')}>Find a book</button>}</div>}
    {!filterError && status === 'ready' && books.length > 0 && <><div className="book-grid">{books.map(book => {
      const libraryAddedDate = book.addedToLibraryAt?.slice(0, 10);
      return <button className="book-card" key={book.workId} type="button" onClick={event => { cardOpener.current = event.currentTarget; setSelected(book); }} aria-label={`View details for ${book.title}`}>
        <Cover src={book.coverUrl} title={book.title} authors={book.authors} />
        <div className="book-info"><h2>{book.title}</h2><p>{book.authors.join(', ') || 'Unknown author'}</p>
          {(book.pageCount != null || editionFormatLabel(book.format)) && <p>{[editionFormatLabel(book.format), book.pageCount != null && `${book.pageCount} pages`].filter(Boolean).join(' · ')}</p>}
          {!readingHistory && libraryAddedDate && <p>Added: <time dateTime={libraryAddedDate}>{libraryAddedDate}</time></p>}
          {readingHistory && book.readingState !== null && <><p>{readingStateLabels[book.readingState]}</p>{book.rating != null && <Stars rating={book.rating} />}{book.finishDate && <p>Finished: <time dateTime={book.finishDate}>{book.finishDate}</time></p>}</>}
        </div>
      </button>;
    })}</div><nav className="gallery-pagination" aria-label="Gallery pages"><button className="button button-secondary" type="button" disabled={page <= 1} onClick={() => setPage(current => current - 1)}>Previous</button><span>Page {page} of {lastPage}</span><button className="button button-secondary" type="button" disabled={page >= lastPage} onClick={() => setPage(current => current + 1)}>Next</button></nav></>}
    {selected && <BookDetailsDialog workId={selected.workId} title={selected.title} api={api} collection={collection} onClose={closeDetails} onRemove={() => { refreshGallery(); heading.current?.focus(); }} onChange={refreshGallery} />}
  </section>;
}

export default function App({ api, signOut }: { api: LibraryApi; signOut?: () => void }) {
  const [route, setRoute] = useState<Route>(routeFromLocation);
  useEffect(() => { const onPop = () => setRoute(routeFromLocation()); window.addEventListener('popstate', onPop); return () => window.removeEventListener('popstate', onPop); }, []);
  const navigate = useCallback((next: Route) => { const path = paths[next]; if (window.location.pathname !== path) window.history.pushState({}, '', path); setRoute(next); window.scrollTo({ top: 0, behavior: 'smooth' }); }, []);
  if (route === 'statsSlideshow') return <Suspense fallback={<main className="stats-slideshow" role="status">Loading your stats…</main>}><StatsPage api={api} slideshow /></Suspense>;
  return <Shell route={route} navigate={navigate} signOut={signOut}>{route === 'bookShelf' ? <BookShelfPage api={api} /> : route === 'stats' ? <Suspense fallback={<div className="page" role="status">Loading Stats…</div>}><StatsPage api={api} /></Suspense> : route === 'add' ? <AddBooks navigate={navigate} api={api} /> : route === 'importExport' ? <ImportExportPage api={api} /> : <Gallery key={route} readingHistory={route === 'read'} navigate={navigate} api={api} />}</Shell>;
}
