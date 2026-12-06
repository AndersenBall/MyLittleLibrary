import { lazy, Suspense, useCallback, useEffect, useReducer, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import {
  type BookCollection,
  type BookGalleryEntry,
  type LibraryApi,
} from '../api/api';
import { Stars, readingStateLabels } from '../books/BookRating';
import { BookDetailsDialog } from '../books/BookDetailsDialog';
import { Cover } from '../books/Cover';
import { editionFormatLabel } from '../books/editionFormatLabel';
import ImportExportPage from '../import-export/ImportExportPage';
import AddBooks from './AddBooks';
import { paths, routeForPath, type Route } from './routes';

const StatsPage = lazy(() => import('../stats/StatsPage'));

function routeFromLocation(): Route {
  return routeForPath(window.location.pathname);
}

function Shell({ route, navigate, signOut, children }: { route: Route; navigate: (route: Route) => void; signOut?: () => void; children: ReactNode }) {
  return (
    <div className="app-shell">
      <header className="site-header">
        <a className="brand" href="/" onClick={(event) => { event.preventDefault(); navigate('library'); }} aria-label="My Little Library home">
          <span className="brand-mark">▰</span><span>My Little Library</span>
        </a>
        <nav aria-label="Primary navigation">
          <a className={route === 'library' ? 'active' : ''} aria-current={route === 'library' ? 'page' : undefined} href={paths.library} onClick={(event) => { event.preventDefault(); navigate('library'); }}>My Library</a>
          <a className={route === 'read' ? 'active' : ''} aria-current={route === 'read' ? 'page' : undefined} href={paths.read} onClick={(event) => { event.preventDefault(); navigate('read'); }}>Reading History</a>
          <a className={route === 'stats' ? 'active' : ''} aria-current={route === 'stats' ? 'page' : undefined} href={paths.stats} onClick={(event) => { event.preventDefault(); navigate('stats'); }}>Stats</a>
          <a className={route === 'add' ? 'active' : ''} aria-current={route === 'add' ? 'page' : undefined} href={paths.add} onClick={(event) => { event.preventDefault(); navigate('add'); }}>Add Books</a>
          {signOut && <button className="button button-secondary" type="button" onClick={signOut}>Sign out</button>}
        </nav>
      </header>
      <main>{children}</main>
      <footer><span>Build a shelf of stories worth keeping.</span><span>My Little Library</span></footer>
    </div>
  );
}

function Gallery({ navigate, api, readingHistory }: { navigate: (route: Route) => void; api: LibraryApi; readingHistory: boolean }) {
  const [books, setBooks] = useState<BookGalleryEntry[]>([]);
  const [selected, setSelected] = useState<BookGalleryEntry | null>(null);
  const [state, setState] = useState<'loading' | 'ready' | 'error'>('loading');
  const [stats, setStats] = useState<Awaited<ReturnType<LibraryApi['getStats']>> | 'error'>();
  const [statsRevision, refreshStats] = useReducer((revision: number) => revision + 1, 0);
  const heading = useRef<HTMLHeadingElement>(null);
  const collection: BookCollection = readingHistory ? 'reading history' : 'library';

  const load = useCallback(async (signal?: AbortSignal) => {
    setState('loading');
    try {
      const entries = await api.listBooks(signal);
      setBooks(readingHistory ? entries.filter(book => book.readingState !== null) : entries
        .filter((book): book is BookGalleryEntry & { addedToLibraryAt: string } => book.addedToLibraryAt !== null)
        .sort((left, right) => Date.parse(right.addedToLibraryAt) - Date.parse(left.addedToLibraryAt) || left.workId.localeCompare(right.workId)));
      setState('ready');
    }
    catch (error) { if ((error as Error).name !== 'AbortError') setState('error'); }
  }, [api, readingHistory]);
  useEffect(() => { const controller = new AbortController(); void load(controller.signal); return () => controller.abort(); }, [load]);
  useEffect(() => {
    const controller = new AbortController();
    void api.getStats(controller.signal).then(data => {
      if (!controller.signal.aborted) setStats(data);
    }).catch(() => {
      if (!controller.signal.aborted) setStats('error');
    });
    return () => controller.abort();
  }, [api, statsRevision]);

  return <section className="page library-page">
    <div className="page-heading gallery-heading">
      <div className="gallery-heading-content">
        <p className="eyebrow">{readingHistory ? 'Your reading log' : 'Your collection'}</p>
        <h1 ref={heading} tabIndex={-1}>{readingHistory ? 'Reading History' : 'My Library'}</h1>
        <p className="lede">{readingHistory ? 'Track what you want to read, what you’re reading, and what you’ve finished or set aside.' : 'A home for the books you want to remember.'}</p>
      </div>
      {stats === 'error' ? <p className="gallery-totals">Book totals unavailable.</p> : stats && <p className="gallery-totals">{readingHistory ? <>
        <span>Finished in the past year: <strong>{stats.booksReadInPastYear.toLocaleString()}</strong></span>
        <span>Read all time: <strong>{stats.booksRead.toLocaleString()}</strong></span>
      </> : <span>Books in your library: <strong>{stats.libraryBooks.toLocaleString()}</strong></span>}</p>}
      <button className="button button-primary" type="button" onClick={() => navigate('add')}>＋ Add Books</button>
    </div>
    {state === 'loading' && <div className="status-panel" role="status"><span className="spinner" />Loading your {collection}…</div>}
    {state === 'error' && <div className="status-panel error" role="alert"><strong>We couldn’t load your {collection}.</strong><span>Check your connection and try again.</span><button className="button button-secondary" type="button" onClick={() => void load()}>Retry</button></div>}
    {state === 'ready' && books.length === 0 && <div className="empty-state"><div className="empty-art"><span>✦</span><span>▱</span><span>✧</span></div><h2>{readingHistory ? 'No reading history yet' : 'Your shelf is waiting'}</h2><p>{readingHistory ? 'Find a book in the catalog and choose a reading state.' : 'Search the catalog to find your next favorite book, then add it here.'}</p><button className="button button-primary" type="button" onClick={() => navigate('add')}>Find a book</button></div>}
    {state === 'ready' && books.length > 0 && <div className="book-grid">{books.map(book => <button className="book-card" key={book.workId} type="button" onClick={() => setSelected(book)} aria-label={`View details for ${book.title}`}>
      <Cover src={book.coverUrl} title={book.title} authors={book.authors} />
      <div className="book-info"><h2>{book.title}</h2><p>{book.authors.join(', ') || 'Unknown author'}</p>
        {(book.pageCount != null || editionFormatLabel(book.format)) && <p>{[editionFormatLabel(book.format), book.pageCount != null && `${book.pageCount} pages`].filter(Boolean).join(' · ')}</p>}
        {readingHistory && book.readingState !== null && <><p>{readingStateLabels[book.readingState]}</p>{book.rating != null && <Stars rating={book.rating} />}</>}
      </div>
    </button>)}</div>}
    {selected && <BookDetailsDialog workId={selected.workId} title={selected.title} api={api} collection={collection}
      onClose={() => setSelected(null)}
      onRemove={() => {
        setBooks(current => current.filter(book => book.workId !== selected.workId));
        refreshStats();
        heading.current?.focus();
      }}
      onChange={update => {
        setBooks(current => current.map(book => book.workId === selected.workId ? { ...book, ...update } : book));
        refreshStats();
      }} />}
  </section>;
}

export default function App({ api, signOut }: { api: LibraryApi; signOut?: () => void }) {
  const [route, setRoute] = useState<Route>(routeFromLocation);
  useEffect(() => { const onPop = () => setRoute(routeFromLocation()); window.addEventListener('popstate', onPop); return () => window.removeEventListener('popstate', onPop); }, []);
  const navigate = useCallback((next: Route) => { const path = paths[next]; if (window.location.pathname !== path) window.history.pushState({}, '', path); setRoute(next); window.scrollTo({ top: 0, behavior: 'smooth' }); }, []);
  if (route === 'statsSlideshow') return <Suspense fallback={<main className="stats-slideshow" role="status">Loading your stats…</main>}><StatsPage api={api} slideshow /></Suspense>;
  return <Shell route={route} navigate={navigate} signOut={signOut}>
    {route === 'stats' ? <Suspense fallback={<div className="page" role="status">Loading Stats…</div>}><StatsPage api={api} /></Suspense>
      : route === 'add' ? <AddBooks navigate={navigate} api={api} />
      : route === 'importExport' ? <ImportExportPage api={api} />
      : <Gallery key={route} readingHistory={route === 'read'} navigate={navigate} api={api} />}
  </Shell>;
}
