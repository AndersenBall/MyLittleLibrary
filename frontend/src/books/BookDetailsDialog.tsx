import { useEffect, useRef, useState } from 'react';
import { apiMessage, type BookDetails, type LibraryApi, type ReadingState } from '../api/api';
import { ReadingHistoryDialog, Stars, allowsReview, readingStateLabels } from './BookRating';
import { editionFormatLabel } from './editionFormatLabel';

export type BookCollection = 'library' | 'reading history';

type BookAction =
  | { kind: 'details' | 'edit' | 'update-state' | 'mark-read' | 'add-library' }
  | { kind: 'menu'; error?: string }
  | { kind: 'remove'; target: BookCollection; pending?: boolean; error?: string };

export function BookDetailsDialog({ editionId, title, api, collection, onClose, onRemove, onReadingHistoryChange }: {
  editionId: string;
  title: string;
  api: LibraryApi;
  collection: BookCollection;
  onClose: () => void;
  onRemove: () => void;
  onReadingHistoryChange: (state: ReadingState, rating: number | null) => void;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  const closeButton = useRef<HTMLButtonElement>(null);
  const actionsButton = useRef<HTMLButtonElement>(null);
  const readingStateButton = useRef<HTMLButtonElement>(null);
  const [details, setDetails] = useState<BookDetails>();
  const [error, setError] = useState('');
  const [attempt, setAttempt] = useState(0);
  const [summary, setSummary] = useState<'work' | 'edition'>('work');
  const [action, setAction] = useState<BookAction>({ kind: 'details' });
  const removing = action.kind === 'remove' && action.pending === true;
  const adding = action.kind === 'add-library';
  const actionsOpen = action.kind === 'menu' || adding;
  const pending = adding || removing;
  const ratingOpen = action.kind === 'edit' || action.kind === 'update-state' || action.kind === 'mark-read';
  const readingState = details?.readingState;

  useEffect(() => {
    const element = dialog.current!;
    element.showModal();
    return () => element.close();
  }, []);
  useEffect(() => {
    const controller = new AbortController();
    setError('');
    api.getBookDetails(editionId, controller.signal).then(setDetails).catch(error => {
      if (!controller.signal.aborted) setError(apiMessage(error, 'Couldn’t load book details. Please try again.'));
    });
    return () => controller.abort();
  }, [api, editionId, attempt]);

  const value = (item: string | number | null | undefined | string[]) =>
    Array.isArray(item) ? item.join(', ') || 'Not available' : item ?? 'Not available';
  function close() {
    dialog.current?.close();
    onClose();
  }
  function dismissAction() {
    setAction({ kind: 'details' });
    actionsButton.current?.focus();
  }
  async function addToLibrary() {
    if (!details || details.inLibrary || pending) return;
    setAction({ kind: 'add-library' });
    try {
      await api.addLibraryBook(details.work.workId, editionId);
      setDetails({ ...details, inLibrary: true });
      dismissAction();
    } catch (error) {
      setAction({ kind: 'menu', error: apiMessage(error, 'Couldn’t add this book to your library. Please try again.') });
    }
  }
  async function remove() {
    if (!details || action.kind !== 'remove' || action.pending) return;
    const { target } = action;
    setAction({ kind: 'remove', target, pending: true });
    try {
      if (target === 'library') await api.removeLibraryBook(editionId);
      else await api.removeReadBook(editionId);
      if (target === collection) {
        close();
        onRemove();
      } else {
        setDetails(target === 'library' ? { ...details, inLibrary: false }
          : { ...details, readingState: null, rating: null, reviewComment: null, startDate: null, finishDate: null });
        setAction({ kind: 'details' });
        closeButton.current?.focus();
      }
    } catch (error) {
      setAction({ kind: 'remove', target, error: apiMessage(error, 'Couldn’t remove this book. Please try again.') });
    }
  }

  return <><dialog ref={dialog} className="rating-dialog book-details-dialog" aria-labelledby="book-details-title" onCancel={event => {
    event.preventDefault();
    if (ratingOpen || pending) return;
    if (action.kind === 'details') close();
    else dismissAction();
  }}>
    <header className="book-details-header">
      <h2 id="book-details-title">{title}</h2>
      <div className="book-details-controls" onBlur={event => {
        if (event.relatedTarget && !event.currentTarget.contains(event.relatedTarget)) {
          setAction(current => current.kind === 'menu' ? { kind: 'details' } : current);
        }
      }}>
        {details && <>
          <button ref={actionsButton} className="button button-secondary book-details-icon" type="button" aria-label="Book actions" aria-expanded={actionsOpen} aria-controls="book-details-actions" aria-disabled={pending} onClick={() => { if (!pending) setAction({ kind: actionsOpen ? 'details' : 'menu' }); }}>⋯</button>
          <div id="book-details-actions" className="book-details-menu" hidden={!actionsOpen}>
            {details.inLibrary && <button className="button button-secondary" type="button" disabled={pending} onClick={() => setAction({ kind: 'remove', target: 'library' })}>Remove from My Library</button>}
            {readingState && <button className="button button-secondary" type="button" disabled={pending} onClick={() => setAction({ kind: 'remove', target: 'reading history' })}>Remove from Reading History</button>}
            {!details.inLibrary && <button className="button button-secondary" type="button" aria-disabled={adding} onClick={() => void addToLibrary()}>{adding ? 'Adding…' : 'Add to Library'}</button>}
            {!readingState && <button className="button button-secondary" type="button" disabled={pending} onClick={() => setAction({ kind: 'mark-read' })}>Mark as read</button>}
            {action.kind === 'menu' && action.error && <p className="form-message" role="alert">{action.error}</p>}
          </div>
        </>}
        <button ref={closeButton} className="button button-secondary book-details-icon" type="button" aria-label="Close book details" aria-disabled={pending} onClick={() => { if (!pending) close(); }}>×</button>
      </div>
    </header>
    {action.kind === 'remove' && <section key={action.target} className="remove-confirmation" aria-labelledby="remove-book-title">
      <h3 id="remove-book-title">Remove from {action.target === 'library' ? 'My Library' : 'Reading History'}?</h3>
      <p>{action.target === 'reading history'
        ? 'This removes your reading state and any rating, review, or dates. It won’t remove the book from your library.'
        : 'This won’t remove the book from your reading history or delete your review.'}</p>
      {action.error && <p className="form-message" role="alert">{action.error}</p>}
      <div className="rating-actions">
        <button autoFocus className="button button-secondary" type="button" disabled={removing} onClick={dismissAction}>Cancel</button>
        <button className="button button-danger" type="button" disabled={removing} onClick={() => void remove()}>{removing ? 'Removing…' : 'Confirm removal'}</button>
      </div>
    </section>}
    {!details && !error && <p role="status">Loading book details…</p>}
    {error && <div role="alert"><p className="form-message">{error}</p><button className="button button-secondary" type="button" onClick={() => setAttempt(current => current + 1)}>Retry</button></div>}
    {details && <>
      <p className="book-details-author">{details.work.authors.join(', ') || 'Unknown author'}</p>
      <dl className="book-details-list">
        <dt>In your library</dt><dd>{details.inLibrary ? 'Yes' : 'No'}</dd>
        <dt>Reading state</dt><dd><button ref={readingStateButton} className="button button-secondary" type="button"
          disabled={pending} aria-haspopup="dialog" aria-label={`Reading state: ${readingState ? readingStateLabels[readingState] : 'Not recorded'}`}
          onClick={() => setAction({ kind: readingState ? 'update-state' : 'mark-read' })}>
          {readingState ? readingStateLabels[readingState] : 'Not recorded'}
        </button></dd>
        {allowsReview(readingState) && <><dt>Rating</dt><dd className="book-details-rating">
          {details.rating == null ? 'Not rated' : <Stars rating={details.rating} />}
          <span aria-hidden="true">·</span><button className="button button-secondary" type="button" disabled={pending} onClick={() => setAction({ kind: 'edit' })}>Edit review</button>
        </dd></>}
        {details.startDate && <><dt>Start date</dt><dd><time dateTime={details.startDate}>{details.startDate}</time></dd></>}
        {details.finishDate && <><dt>Finish date</dt><dd><time dateTime={details.finishDate}>{details.finishDate}</time></dd></>}
      </dl>
      <p className="book-details-pages">{[editionFormatLabel(details.edition.format), details.edition.pageCount == null ? 'Page count not available' : `${details.edition.pageCount} pages`].filter(Boolean).join(' · ')}</p>
      <div className="summary-heading">
        <button className="button button-secondary summary-toggle" type="button" onClick={() => setSummary(current => current === 'work' ? 'edition' : 'work')} aria-label={`Show ${summary === 'work' ? 'edition' : 'book'} summary`} aria-controls="book-summary">↔</button>
        <h3>Summary: <span>{summary === 'work' ? 'Book' : 'Edition'}</span></h3>
      </div>
      <p id="book-summary" className="book-description" aria-live="polite">{summary === 'work'
        ? details.work.description || 'No book description available.'
        : details.edition.description || 'No edition description available.'}</p>
      <dl className="book-details-list">
        <dt>Series</dt><dd>{value(details.work.series)}</dd>
        {!!details.work.genres?.length && <><dt>Genre</dt><dd>{value(details.work.genres)}</dd></>}
        <dt>First publication year</dt><dd>{value(details.work.firstPublicationYear)}</dd>
        <dt>Publishers</dt><dd>{value(details.edition.publishers)}</dd>
        <dt>Publication date</dt><dd>{value(details.edition.publicationDate)}</dd>
        <dt>ISBN-10</dt><dd>{value(details.edition.isbn10)}</dd>
        <dt>ISBN-13</dt><dd>{value(details.edition.isbn13)}</dd>
      </dl>
      {details.reviewComment && <dl className="book-details-list"><dt>Your review</dt><dd className="review-text">{details.reviewComment}</dd></dl>}
    </>}
  </dialog>
  {ratingOpen && details && <ReadingHistoryDialog title={title} reviewOnly={action.kind === 'edit'}
    initialEntry={readingState ? { ...details, state: readingState } : undefined} onClose={() => {
    setAction({ kind: 'details' });
    if (action.kind !== 'edit') readingStateButton.current?.focus();
  }} onSave={async ({ state, ...review }) => {
    if (action.kind === 'edit') await api.updateBookReview(editionId, review);
    else if (action.kind === 'update-state') await api.updateBookReadingState(editionId, { state, ...review });
    else {
      await api.markBookAsRead(details.work.workId, editionId, { state, ...review });
      if (!review.finishDate && allowsReview(state)) setAttempt(current => current + 1);
    }
    const rating = review.rating ?? null;
    setDetails({ ...details, readingState: state, rating, reviewComment: review.reviewComment ?? null,
      startDate: review.startDate ?? null, finishDate: review.finishDate ?? null });
    onReadingHistoryChange(state, rating);
  }} />}</>;
}
