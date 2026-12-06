import { useEffect, useRef, useState, type FormEvent } from 'react';
import { apiMessage, type CatalogEdition, type CatalogWork, type LibraryApi } from '../api/api';
import { Cover } from '../books/Cover';
import { CopyDetailsDialog, type CopyOptions } from '../books/CopyDetailsDialog';
import { ReadingHistoryDialog, readingStateLabels } from '../books/BookRating';
import { editionFormatLabel } from '../books/editionFormatLabel';
import type { Route } from './routes';

function WorkResult({ work: initialWork, api, isbn }: { work: CatalogWork; api: LibraryApi; isbn: string }) {
  const [work, setWork] = useState(initialWork);
  const exact = initialWork.editions.find(edition => [...edition.isbn13, ...edition.isbn10].includes(isbn));
  const [selectedId, setSelectedId] = useState(exact?.editionId ?? '');
  const [editions, setEditions] = useState(initialWork.editions);
  const [offset, setOffset] = useState<number | null>(initialWork.usesStoredEditions ? null : 0);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [action, setAction] = useState<'library' | 'reading'>();
  const [membershipSave, setMembershipSave] = useState<'library' | undefined>();
  const [membershipError, setMembershipError] = useState('');
  const browseRequest = useRef<AbortController | null>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const focusHeading = useRef(false);
  useEffect(() => () => browseRequest.current?.abort(), []);
  useEffect(() => {
    if (!action && focusHeading.current) {
      focusHeading.current = false;
      heading.current?.focus();
    }
  }, [action]);

  const selected = editions.find(edition => edition.editionId === selectedId);
  const distinctSuggestions = new Map<string, CatalogEdition>();
  for (const edition of editions) {
    const fingerprint = JSON.stringify([edition.coverUrl, edition.pageCount, edition.format, [...edition.isbn13].sort(), [...edition.isbn10].sort()]);
    if (!distinctSuggestions.has(fingerprint) || edition.editionId === selectedId) distinctSuggestions.set(fingerprint, edition);
  }
  const suggestions = [...distinctSuggestions.values()];
  const options: CopyOptions = {
    initial: { coverUrl: selected?.coverUrl ?? suggestions.find(edition => edition.coverUrl)?.coverUrl, pageCount: selected?.pageCount, format: selected?.format ?? 'Print' },
    suggestions,
  };

  async function loadMore() {
    if (offset === null || browseRequest.current) return;
    const request = new AbortController();
    browseRequest.current = request;
    setLoading(true); setError('');
    try {
      const page = await api.getCatalogEditions(work.workId, offset, request.signal);
      if (request.signal.aborted) return;
      setEditions(current => [...new Map([...current, ...page.editions].map(edition => [edition.editionId, edition])).values()]);
      setOffset(page.nextOffset ?? null);
    } catch (error) {
      if (!request.signal.aborted) setError(apiMessage(error, 'Couldn’t load editions. Please try again.'));
    } finally {
      if (!request.signal.aborted) { browseRequest.current = null; setLoading(false); }
    }
  }

  async function addExistingReadingBookToLibrary() {
    if (membershipSave) return;
    setMembershipSave('library'); setMembershipError('');
    try {
      const saved = await api.saveBook({ workId: work.workId, inLibrary: true, state: null });
      setWork(current => ({ ...current, inLibrary: saved.addedToLibraryAt !== null, readingState: saved.readingState }));
      heading.current?.focus();
    } catch (error) {
      setMembershipError(apiMessage(error, 'Couldn’t add this book to your library. Please try again.'));
    } finally {
      setMembershipSave(undefined);
    }
  }

  function beginLibrarySave() {
    setMembershipError('');
    if (work.readingState !== null) {
      void addExistingReadingBookToLibrary();
    } else {
      setAction('library');
    }
  }

  return <article className="work-group">
    <div className="work-result-heading">
      <h2 ref={heading} tabIndex={-1}>{work.title}</h2>
      <p>{[work.authors.join(', ') || 'Unknown author', work.firstPublicationYear].filter(Boolean).join(' · ')}</p>
      <div className="edition-actions">
        <button className={`button ${work.inLibrary ? 'button-added' : 'button-primary'}`} type="button" disabled={work.inLibrary || !!membershipSave} onClick={beginLibrarySave}>
          {membershipSave === 'library' ? 'Adding…' : work.inLibrary ? '✓ In your library' : 'Add to Library'}
        </button>
        <button className={`button ${work.readingState ? 'button-added' : 'button-secondary'}`} type="button" disabled={!!work.readingState || !!membershipSave} onClick={() => { setMembershipError(''); setAction('reading'); }}>
          {work.readingState ? `✓ ${readingStateLabels[work.readingState]}` : 'Mark as read'}
        </button>
      </div>
      {membershipError && <p className="form-message" role="alert">{membershipError}</p>}
      {selected && <p className="edition-details">{selected.editionId === exact?.editionId ? 'Exact ISBN suggestion' : 'Selected suggestion'}: {selected.title}{selected.pageCount != null && ` · ${selected.pageCount} pages`}. You can change or clear any field.</p>}
    </div>
    <details className="work-edition-picker" onToggle={event => {
      if (event.currentTarget.open && offset === 0 && !error) void loadMore();
    }}>
      <summary>Choose edition (optional)</summary>
      <div className="work-editions">
        {selected && <button className="button button-secondary" type="button" onClick={() => setSelectedId('')}>Clear edition suggestion</button>}
        {suggestions.map(edition => <div className="edition-row" key={edition.editionId}>
          <Cover className="result-cover" src={edition.coverUrl} title={edition.title} authors={work.authors} lazy />
          <div className="result-details">
            <h3>{edition.title}</h3>
            <p className="edition-details">{[editionFormatLabel(edition.format), edition.publicationDate, edition.publishers[0],
              edition.pageCount != null && `${edition.pageCount} pages`, edition.isbn13[0] ?? edition.isbn10[0]].filter(Boolean).join(' · ')}{' '}
              <a href={edition.editionUrl} target="_blank" rel="noreferrer">Open Library edition</a>
            </p>
            <button type="button" className={`button ${edition.editionId === selectedId ? 'button-added' : 'button-secondary'}`}
              aria-pressed={edition.editionId === selectedId} onClick={() => setSelectedId(edition.editionId)}>
              {edition.editionId === selectedId ? 'Selected suggestion' : 'Use this suggestion'}
            </button>
          </div>
        </div>)}
        {offset === null && editions.length === 0 && <p>No edition suggestions found. You can still add this work.</p>}
        {loading && <p className="edition-loading" role="status">Loading editions…</p>}
        {error && <p role="alert" className="form-message">{error}</p>}
        {offset !== null && !loading && <button type="button" className="button button-secondary" onClick={() => void loadMore()}>{error ? 'Retry' : 'Load more editions'}</button>}
      </div>
    </details>
    {action === 'library' && <CopyDetailsDialog title={work.title} heading="Add to Library" {...options}
      onClose={() => setAction(undefined)} onSave={async copy => {
        const saved = await api.saveBook({ ...copy, workId: work.workId, inLibrary: true, state: null,
          ...(selected?.editionId ? { editionId: selected.editionId } : {}) });
        setWork(current => ({ ...current, inLibrary: saved.addedToLibraryAt !== null, readingState: saved.readingState }));
        focusHeading.current = true;
      }} />}
    {action === 'reading' && <ReadingHistoryDialog title={work.title} copy={work.inLibrary ? undefined : options}
      onClose={() => setAction(undefined)} onSave={async (entry, copy) => {
        const saved = await api.saveBook({
          ...(work.inLibrary ? {} : copy),
          ...entry,
          workId: work.workId,
          inLibrary: false,
          ...(!work.inLibrary && selected?.editionId ? { editionId: selected.editionId } : {}),
        });
        setWork(current => ({ ...current, inLibrary: saved.addedToLibraryAt !== null, readingState: saved.readingState }));
        focusHeading.current = true;
      }} />}
  </article>;
}

export default function AddBooks({ navigate, api }: { navigate: (route: Route) => void; api: LibraryApi }) {
  const [query, setQuery] = useState('');
  const [submitted, setSubmitted] = useState('');
  const [results, setResults] = useState<CatalogWork[]>([]);
  const [state, setState] = useState<'idle' | 'loading' | 'ready' | 'error'>('idle');
  const [message, setMessage] = useState('');
  const searchRequest = useRef<AbortController | null>(null);
  useEffect(() => () => searchRequest.current?.abort(), []);

  async function submit(event?: FormEvent) {
    event?.preventDefault();
    const value = query.trim();
    if (!value) { setMessage('Enter a title, author, or ISBN to search.'); return; }
    searchRequest.current?.abort();
    const request = new AbortController();
    searchRequest.current = request;
    setState('loading'); setMessage('');
    try {
      const found = await api.searchCatalog(value, request.signal);
      if (!request.signal.aborted) {
        setSubmitted(value.replace(/[\s-]/g, '').toUpperCase());
        setResults(found); setState('ready');
      }
    } catch (error) {
      if (!request.signal.aborted) { setState('error'); setMessage(apiMessage(error, 'Catalog search is unavailable right now. Please try again.')); }
    }
  }

  return <section className="page add-page">
    <div className="page-heading compact"><div><p className="eyebrow">Grow your collection</p><h1>Add Books</h1><p className="lede">Find a book by title, author, or ISBN. Choosing an edition is optional.</p></div></div>
    <form className="search-form" onSubmit={submit}><label htmlFor="catalog-search">Search the catalog</label><div className="search-row"><input id="catalog-search" value={query} onChange={event => setQuery(event.target.value)} placeholder="Try “The Hobbit” or an ISBN" maxLength={200} autoComplete="off" /><button className="button button-primary" type="submit">Search</button></div></form>
    {state === 'loading' && <p role="status">Searching the catalog…</p>}
    {message && state !== 'error' && <p className="form-message" role="alert">{message}</p>}
    {state === 'idle' && <div className="search-hint"><span className="hint-icon">⌕</span><h2>What will you read next?</h2><p>Search millions of books to find your next read.</p></div>}
    {state === 'ready' && results.length === 0 && <div className="status-panel"><strong>No books found.</strong><span>Try a different title, author, or ISBN.</span></div>}
    {state === 'error' && <div className="status-panel error" role="alert"><strong>Search failed.</strong><span>{message}</span><button className="button button-secondary" type="button" onClick={() => void submit()}>Retry</button></div>}
    {state === 'ready' && results.length > 0 && <div className="results-list">{results.map(work => <WorkResult key={work.workId} work={work} api={api} isbn={submitted} />)}</div>}
    <div className="add-page-action"><button className="button button-secondary" type="button" onClick={() => navigate('importExport')}>Import / Export →</button></div>
  </section>;
}