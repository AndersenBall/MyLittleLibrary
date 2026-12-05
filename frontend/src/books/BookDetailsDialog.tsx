import { useEffect, useRef, useState } from 'react';
import { apiMessage, type BookCollection, type BookDetails, type CopyDetails, type LibraryApi, type ReadGalleryBook } from '../api/api';
import { ReadingHistoryDialog, Stars, allowsReview, readingStateLabels } from './BookRating';
import { CopyDetailsDialog, copyValues } from './CopyDetailsDialog';
import { Cover } from './Cover';
import { editionFormatLabel } from './editionFormatLabel';

export type GalleryUpdate = CopyDetails & Partial<Pick<ReadGalleryBook, 'state' | 'rating'>>;

type BookAction =
  | { kind: 'details' | 'menu' | 'edit-review' | 'update-state' | 'mark-read' | 'add-library' | 'edit-copy' }
  | { kind: 'remove'; target: BookCollection; pending?: boolean; error?: string };

export function BookDetailsDialog({ workId, title, api, collection, onClose, onRemove, onChange }: {
  workId: string; title: string; api: LibraryApi; collection: BookCollection;
  onClose: () => void; onRemove: () => void; onChange: (update?: GalleryUpdate) => void;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  const actionsButton = useRef<HTMLButtonElement>(null);
  const nestedOpener = useRef<HTMLElement | null>(null);
  const [details, setDetails] = useState<BookDetails>();
  const [error, setError] = useState('');
  const [attempt, setAttempt] = useState(0);
  const [action, setAction] = useState<BookAction>({ kind: 'details' });
  const removing = action.kind === 'remove' && action.pending === true;
  const ratingOpen = action.kind === 'edit-review' || action.kind === 'update-state' || action.kind === 'mark-read';
  const copyOpen = action.kind === 'edit-copy' || action.kind === 'add-library';
  const readingState = details?.readingState;

  useEffect(() => {
    const modal = dialog.current!;
    modal.showModal();
    return () => modal.close();
  }, []);
  useEffect(() => {
    const controller = new AbortController();
    setError('');
    api.getBookDetails(collection, workId, controller.signal).then(result => {
      if (!controller.signal.aborted) setDetails(result);
    }).catch(error => {
      if (!controller.signal.aborted) setError(apiMessage(error, 'Couldn’t load book details. Please try again.'));
    });
    return () => controller.abort();
  }, [api, collection, workId, attempt]);

  const value = (item: string | number | null | undefined | string[]) =>
    Array.isArray(item) ? item.join(', ') || 'Not available' : item ?? 'Not available';
  function close() {
    dialog.current?.close();
    onClose();
  }
  function dismissAction() {
    setAction({ kind: 'details' });
    (nestedOpener.current ?? actionsButton.current)?.focus();
    nestedOpener.current = null;
  }
  function openEditor(kind: 'edit-review' | 'update-state' | 'mark-read' | 'add-library' | 'edit-copy', opener: HTMLElement | null) {
    nestedOpener.current = opener;
    setAction({ kind });
  }
  async function remove() {
    if (!details || action.kind !== 'remove' || action.pending) return;
    const { target } = action;
    setAction({ kind: 'remove', target, pending: true });
    try {
      if (target === 'library') await api.removeLibraryBook(workId);
      else await api.removeReadBook(workId);
      if (target === collection) {
        close();
        onRemove();
      } else {
        setDetails(target === 'library' ? { ...details, inLibrary: false }
          : { ...details, readingState: null, rating: null, reviewComment: null, startDate: null, finishDate: null });
        dismissAction();
        onChange();
      }
    } catch (error) {
      setAction({ kind: 'remove', target, error: apiMessage(error, 'Couldn’t remove this book. Please try again.') });
    }
  }

  return <><dialog ref={dialog} className="rating-dialog book-details-dialog" aria-labelledby="book-details-title" onCancel={event => {
    event.preventDefault();
    if (ratingOpen || copyOpen || removing) return;
    if (action.kind === 'details') close();
    else dismissAction();
  }}>
    <header className="book-details-header">
      <h2 id="book-details-title">{title}</h2>
      <div className="book-details-controls" onBlur={event => {
        if (event.relatedTarget && !event.currentTarget.contains(event.relatedTarget))
          setAction(current => current.kind === 'menu' ? { kind: 'details' } : current);
      }}>
        {details && <>
          <button ref={actionsButton} className="button button-secondary book-details-icon" type="button" aria-label="Book actions"
            aria-expanded={action.kind === 'menu'} aria-controls="book-details-actions" disabled={removing}
            onClick={() => setAction({ kind: action.kind === 'menu' ? 'details' : 'menu' })}>⋯</button>
          <div id="book-details-actions" className="book-details-menu" hidden={action.kind !== 'menu'}>
            <button className="button button-secondary" type="button" onClick={() => openEditor('edit-copy', actionsButton.current)}>Edit copy details</button>
            {details.inLibrary && <button className="button button-secondary" type="button" onClick={() => setAction({ kind: 'remove', target: 'library' })}>Remove from My Library</button>}
            {readingState && <button className="button button-secondary" type="button" onClick={() => setAction({ kind: 'remove', target: 'reading history' })}>Remove from Reading History</button>}
            {!details.inLibrary && <button className="button button-secondary" type="button" onClick={() => openEditor('add-library', actionsButton.current)}>Add to Library</button>}
            {!readingState && <button className="button button-secondary" type="button" onClick={() => openEditor('mark-read', actionsButton.current)}>Mark as read</button>}
          </div>
        </>}
        <button className="button button-secondary book-details-icon" type="button" aria-label="Close book details" disabled={removing} onClick={close}>×</button>
      </div>
    </header>
    {action.kind === 'remove' && <section key={action.target} className="remove-confirmation" aria-labelledby="remove-book-title">
      <h3 id="remove-book-title">Remove from {action.target === 'library' ? 'My Library' : 'Reading History'}?</h3>
      <p>{action.target === 'reading history' ? 'This removes your reading entry and its copy details, but won’t remove the book from your library.'
        : 'This removes your shelf copy, but won’t change your reading history or review.'}</p>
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
        <dt>Reading state</dt><dd><button className="button button-secondary" type="button" disabled={removing} aria-haspopup="dialog"
          aria-label={`Reading state: ${readingState ? readingStateLabels[readingState] : 'Not recorded'}`}
          onClick={event => openEditor(readingState ? 'update-state' : 'mark-read', event.currentTarget)}>
          {readingState ? readingStateLabels[readingState] : 'Not recorded'}
        </button></dd>
        {allowsReview(readingState) && <><dt>Rating</dt><dd className="book-details-rating">
          {details.rating == null ? 'Not rated' : <Stars rating={details.rating} />}
          <span aria-hidden="true">·</span><button className="button button-secondary" type="button" disabled={removing}
            onClick={event => openEditor('edit-review', event.currentTarget)}>Edit review</button>
        </dd></>}
        {details.startDate && <><dt>Start date</dt><dd><time dateTime={details.startDate}>{details.startDate}</time></dd></>}
        {details.finishDate && <><dt>Finish date</dt><dd><time dateTime={details.finishDate}>{details.finishDate}</time></dd></>}
      </dl>
      <section className="book-copy-preview" aria-label={collection === 'library' ? 'Shelf copy' : 'Reading copy'}>
        <Cover src={details.coverUrl} title={title} authors={details.work.authors} />
        <div><h3>{collection === 'library' ? 'Shelf copy' : 'Reading copy'}</h3>
          <p className="book-details-pages">{[editionFormatLabel(details.format), details.pageCount == null ? 'Page count not available' : `${details.pageCount} pages`].filter(Boolean).join(' · ')}</p>
          {details.isbn && <p className="book-details-pages">ISBN {details.isbn}</p>}
        </div>
      </section>
      <h3>Summary</h3>
      <p className="book-description">{details.work.description || 'No book description available.'}</p>
      <dl className="book-details-list">
        <dt>Series</dt><dd>{value(details.work.series)}</dd>
        <dt>Subjects</dt><dd>{value(details.work.subjects)}</dd>
        {!!details.work.genres?.length && <><dt>Genre</dt><dd>{value(details.work.genres)}</dd></>}
        <dt>First publication year</dt><dd>{value(details.work.firstPublicationYear)}</dd>
      </dl>
      {details.reviewComment && <dl className="book-details-list"><dt>Your review</dt><dd className="review-text">{details.reviewComment}</dd></dl>}
    </>}
  </dialog>
  {copyOpen && details && <CopyDetailsDialog title={title} heading={action.kind === 'edit-copy' ? 'Edit copy details' : 'Add to Library'}
    initial={action.kind === 'add-library' ? { ...details, format: details.format ?? 'Print' } : details}
    suggestions={details.editions} onClose={dismissAction} onSave={async copy => {
      if (action.kind === 'add-library') {
        await api.addLibraryBook(workId, copy);
        setDetails({ ...details, inLibrary: true });
        onChange();
      } else {
        const saved = copyValues(await api.updateBookCopy(collection, workId, copy));
        setDetails({ ...details, ...saved });
        onChange(saved);
      }
    }} />}
  {ratingOpen && details && <ReadingHistoryDialog title={title} reviewOnly={action.kind === 'edit-review'}
    copy={action.kind === 'mark-read' ? { initial: { ...details, format: details.format ?? 'Print' }, suggestions: details.editions } : undefined}
    initialEntry={readingState ? { ...details, state: readingState } : undefined} onClose={dismissAction}
    onSave={async ({ state, ...review }, copy) => {
      if (action.kind === 'mark-read') {
        const saved = await api.markBookAsRead(workId, { state, ...review }, copy);
        setDetails({ ...details, readingState: saved.state, rating: saved.rating, reviewComment: saved.reviewComment,
          startDate: saved.startDate, finishDate: saved.finishDate });
        onChange();
        return;
      }
      if (action.kind === 'edit-review') await api.updateBookReview(workId, review);
      else await api.updateBookReadingState(workId, { state, ...review });
      const rating = review.rating ?? null;
      setDetails({ ...details, readingState: state, rating, reviewComment: review.reviewComment ?? null,
        startDate: review.startDate ?? null, finishDate: review.finishDate ?? null });
      onChange({ state, rating });
    }} />}</>;
}
