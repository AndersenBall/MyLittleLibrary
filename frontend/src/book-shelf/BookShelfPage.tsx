import { useCallback, useEffect, useState } from 'react';
import { apiMessage, type BookShelfPageSummary, type LibraryApi } from '../api/api';
import { paths } from '../app/routes';
import LibraryBookPicker from './LibraryBookPicker';
import PieceArt from './PieceArt';
import { columns, dusk, isBook, label, orientBookends, place, shelfFromLayout, shelfSaveRequest, spineColors, sunrise, type Selection, type Shelf } from './shelf';
import './bookShelf.css';

const tray = { Ornaments: ['plant', 'candle', 'cat', 'mushroom'], Bookends: [sunrise, dusk] } as const;
const spotName = (index: number) => `${index < columns ? 'Upper' : 'Lower'} shelf, spot ${index % columns + 1}`;

type ShelfApi = Pick<LibraryApi, 'listBooks' | 'getBookShelf' | 'saveBookShelf'>;
const shelfFromLocation = () => new URLSearchParams(window.location.search).get('shelf') ?? 'main';
const shelfHref = (id: string) => id === 'main' ? paths.bookShelf : `${paths.bookShelf}?shelf=${encodeURIComponent(id)}`;
const minItemsForNextPage = 5;
type UpdatePage = (page: BookShelfPageSummary) => void;
const summarize = (id: string, placements: { workId?: string | null }[]): BookShelfPageSummary => ({
  id, placementCount: placements.length,
  bookWorkIds: [...new Set(placements.flatMap(piece => piece.workId ? [piece.workId] : []))],
});

export default function BookShelfPage({ api }: { api: ShelfApi & Pick<LibraryApi, 'listBookShelfPages' | 'createBookShelfPage'> }) {
  const [pages, setPages] = useState<BookShelfPageSummary[] | 'error' | null>(null);
  const [pageId, setPageId] = useState(shelfFromLocation);
  const [attempt, setAttempt] = useState(0);
  const [creating, setCreating] = useState(false);
  const [createError, setCreateError] = useState('');
  const pageIndex = Array.isArray(pages) ? pages.findIndex(page => page.id === pageId) : -1;
  const previous = Array.isArray(pages) && pageIndex > 0 ? pages[pageIndex - 1] : undefined;
  const next = Array.isArray(pages) && pageIndex >= 0 ? pages[pageIndex + 1] : undefined;
  const atEnd = Array.isArray(pages) && pageIndex === pages.length - 1 && pageIndex >= 0;
  const canCreate = atEnd && pages[pageIndex].placementCount >= minItemsForNextPage;

  const updatePage = useCallback<UpdatePage>(updated => {
    setPages(current => Array.isArray(current) ? current.map(page => page.id === updated.id ? updated : page) : current);
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    void api.listBookShelfPages(controller.signal).then(result => {
      if (!controller.signal.aborted) setPages(result);
    }).catch(() => { if (!controller.signal.aborted) setPages('error'); });
    return () => controller.abort();
  }, [api, attempt]);

  useEffect(() => {
    const update = () => setPageId(shelfFromLocation());
    window.addEventListener('popstate', update);
    return () => window.removeEventListener('popstate', update);
  }, []);

  function show(id: string) {
    if (id === shelfFromLocation()) return;
    window.history.pushState(null, '', shelfHref(id));
    setPageId(id);
    setCreateError('');
  }

  async function goNext() {
    if (next) { show(next.id); return; }
    if (!canCreate || creating) return;
    setCreating(true);
    setCreateError('');
    try {
      const page = await api.createBookShelfPage(pageId);
      if (window.location.pathname !== paths.bookShelf) return;
      setPages(current => Array.isArray(current) ? [...current, page] : current);
      if (shelfFromLocation() === pageId) show(page.id);
    } catch (error) {
      setCreateError(apiMessage(error, 'Couldn’t create the shelf.'));
    } finally { setCreating(false); }
  }

  return <section className="page shelf-page">
    <header className="shelf-heading"><p className="eyebrow">The reading nook</p><h1>Book Shelf</h1><p className="lede">Tuck a story beside a fern, or bookend a row of favorites. This little corner is yours to arrange.</p></header>
    {pages === 'error' ? <div className="status-panel error" role="alert">
      Couldn’t load your shelf pages. <button className="button button-secondary" onClick={() => { setPages(null); setAttempt(n => n + 1); }}>Retry</button>
    </div> : !pages ? <p className="status-panel" role="status">Loading your shelf pages…</p> : <>
      <div className="shelf-page-picker">
        <button className="button button-secondary" type="button" disabled={!previous} onClick={() => previous && show(previous.id)}>Previous</button>
        <nav aria-label="Shelf pages">{pages.map((page, index) => <a key={page.id} href={shelfHref(page.id)} aria-label={`Shelf page ${index + 1}`} aria-current={page.id === pageId ? 'page' : undefined}
          onClick={event => {
            if (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
            event.preventDefault();
            show(page.id);
          }}>{index + 1}</a>)}</nav>
        <button className="button button-secondary" type="button" disabled={creating || (!next && !canCreate)} onClick={() => void goNext()}>{creating ? 'Adding…' : 'Next'}</button>
        {atEnd && !canCreate && <p className="shelf-page-hint">Put at least 5 items on this shelf to unlock the next page.</p>}
        {createError && <p className="shelf-page-hint" role="alert">{createError}</p>}
      </div>
      {pageIndex >= 0 ? <ShelfLoader key={pageId} api={api} pageId={pageId} updatePage={updatePage} shelvedBookIds={pages?.flatMap(page => page.bookWorkIds) ?? []} />
        : <p className="status-panel" role="status">That shelf isn’t available. Choose one of your shelves above.</p>}
    </>}
  </section>;
}

type EditorProps = { api: ShelfApi; pageId: string; updatePage: UpdatePage; shelvedBookIds: string[] };

function ShelfLoader({ api, pageId, updatePage, shelvedBookIds }: EditorProps) {
  const [loaded, setLoaded] = useState<Shelf | 'error' | null>(null);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    void api.getBookShelf(pageId, controller.signal).then(data => {
      if (controller.signal.aborted) return;
      setLoaded(shelfFromLayout(data));
      updatePage(summarize(pageId, data.placements));
    }).catch(() => { if (!controller.signal.aborted) setLoaded('error'); });
    return () => controller.abort();
  }, [api, attempt, pageId, updatePage]);

  if (loaded && loaded !== 'error') return <ShelfEditor api={api} pageId={pageId} initialSlots={loaded} updatePage={updatePage} shelvedBookIds={shelvedBookIds} />;
  return <>
    {loaded === 'error' ? <div className="status-panel error" role="alert">
      Couldn’t load your shelf. <button className="button button-secondary" onClick={() => { setLoaded(null); setAttempt(n => n + 1); }}>Retry</button>
    </div> : <p className="status-panel" role="status">Loading your shelf…</p>}
  </>;
}

function ShelfEditor({ api, pageId, initialSlots, updatePage, shelvedBookIds }: EditorProps & { initialSlots: Shelf }) {
  const [slots, setSlots] = useState(initialSlots);
  const [selection, select] = useState<Selection | null>(null);
  const [message, setMessage] = useState('Choose a piece from the tray, or pick up one on the shelf.');
  const [saveStatus, setSaveStatus] = useState<'idle' | 'saving' | 'saved' | { error: string }>('idle');
  const saving = saveStatus === 'saving';
  const holding = selection?.from === 'tray' ? selection.piece : selection && slots[selection.index];
  const full = !slots.includes(null);
  const excludedBooks = new Set([...shelvedBookIds, ...slots.filter(isBook).map(book => book.workId)]);

  const save = useCallback(async (next: Shelf) => {
    setSaveStatus('saving');
    try {
      const body = shelfSaveRequest(next);
      await api.saveBookShelf(pageId, body);
      updatePage(summarize(pageId, body.placements));
      setSaveStatus('saved');
    } catch (error) {
      setSaveStatus({ error: apiMessage(error, 'Couldn’t save your shelf.') });
    }
  }, [api, pageId, updatePage]);

  function chooseSpot(index: number) {
    if (saving) return;
    if (!selection) {
      if (slots[index]) select({ from: 'shelf', index });
      return;
    }
    const next = place(slots, selection, index);
    if (!next) return;
    setSlots(next);
    void save(next);
    setMessage(`${label(next[index]!)} placed on the ${spotName(index).toLowerCase()}.`);
    select(null);
  }

  const removePiece = useCallback(() => {
    if (saving || selection?.from !== 'shelf') return;
    const next = orientBookends(slots.map((piece, i) => i === selection.index ? null : piece));
    setSlots(next);
    void save(next);
    setMessage('Piece removed from the shelf.');
    select(null);
  }, [save, saving, selection, slots]);

  useEffect(() => {
    if (selection?.from !== 'shelf') return;
    function onKeyDown(event: KeyboardEvent) {
      if (event.key !== 'Delete' || event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
      if (event.target instanceof HTMLElement && (event.target.isContentEditable || event.target.matches('input, textarea, select'))) return;
      event.preventDefault();
      removePiece();
    }
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [selection, removePiece]);

  return <>
    <div className="shelf-workshop">
      <section className="shelf-scene" aria-label="Your bookcase">
        <div className="shelf-cabinet">
          {[0, 1].map(row => <div key={row} className="shelf-row" role="group" aria-label={row === 0 ? 'Upper shelf' : 'Lower shelf'} style={{ gridTemplateColumns: `repeat(${columns}, minmax(0, 1fr))` }}>
            {slots.slice(row * columns, (row + 1) * columns).map((piece, col) => {
              const index = row * columns + col;
              const description = piece ? `${label(piece)}${isBook(piece) && piece.authors.length ? ` by ${piece.authors.join(', ')}` : ''}` : 'empty';
              return <button key={col} className="shelf-spot" type="button" title={description} aria-label={`${spotName(index)}: ${description}`}
                aria-pressed={selection?.from === 'shelf' && selection.index === index}
                disabled={saving || (selection ? !place(slots, selection, index) : !piece)} onClick={() => chooseSpot(index)}>
                {piece ? <PieceArt piece={piece} /> : <span className="shelf-open" aria-hidden="true">{selection ? '+' : '·'}</span>}
              </button>;
            })}
          </div>)}
        </div>
        <div className="shelf-instructions"><p role="status">{holding ? selection?.from === 'tray' ? `Place ${label(holding)} in an empty spot.` : `Holding ${label(holding)}. Choose a spot to move it, or press Delete to remove it.` : message}</p>
          {selection && <div className="shelf-actions">{selection.from === 'shelf' && <button className="button button-secondary" onClick={removePiece}>Remove from shelf</button>}<button className="button button-secondary" onClick={() => { select(null); setMessage('Nothing moved.'); }}>Cancel</button></div>}
        </div>
      </section>
      <aside className="shelf-tray" aria-label="Decorating tray"><p className="eyebrow">The collection</p><h2>Decorating tray</h2><p>{full ? 'Shelf full. Remove a piece to make room.' : 'Pick a piece, then choose its spot.'}</p>
        <LibraryBookPicker api={api} excludedBooks={excludedBooks} disabled={full || saving} selectedId={selection?.from === 'tray' && isBook(selection.piece) ? selection.piece.workId : undefined} onPick={book => select({ from: 'tray', piece: { ...book, color: spineColors[Math.floor(Math.random() * spineColors.length)] } })} />
        {Object.entries(tray).map(([group, items]) => <fieldset key={group}><legend>{group}</legend><div className="shelf-choices">{items.map(piece => <button key={label(piece)} type="button" disabled={full || saving} aria-pressed={selection?.from === 'tray' && selection.piece === piece} onClick={() => select({ from: 'tray', piece })}><PieceArt piece={piece} /><span>{label(piece)}</span></button>)}</div></fieldset>)}
      </aside>
    </div>
    {typeof saveStatus === 'object' ? <div className="status-panel error" role="alert">
      <span>{saveStatus.error} Your latest arrangement hasn’t been saved.</span>
      <button className="button button-secondary" onClick={() => void save(slots)}>Retry save</button>
    </div> : <p className="shelf-note" role="status">{saving ? 'Saving your shelf…' : saveStatus === 'saved' ? 'Shelf saved.' : 'Shelf changes save automatically.'} Your library stays unchanged.</p>}
  </>;
}
