import { useEffect, useRef, useState } from 'react';
import { apiMessage, type CopyDetails, type ReadingHistoryInput, type ReadingState } from '../api/api';
import { CopyFields, copyValues, type CopyOptions } from './CopyDetailsDialog';

export const readingStateLabels: Record<ReadingState, string> = {
  ToBeRead: 'To Be Read',
  CurrentlyReading: 'Currently Reading',
  Read: 'Read',
  DidNotFinish: 'Did Not Finish',
};

export function allowsReview(state: ReadingState | null | undefined) {
  return state === 'Read' || state === 'DidNotFinish';
}

const ratings = [1, 1.5, 2, 2.5, 3, 3.5, 4, 4.5, 5];
const star = '12,2 15,8.6 22.2,9.5 16.9,14.5 18.3,21.8 12,18.1 5.7,21.8 7.1,14.5 1.8,9.5 9,8.6';

export function Stars({ rating }: { rating: number }) {
  return <span className="stars" role="img" aria-label={`${rating} out of 5 stars`}>
    {[0, 1, 2, 3, 4].map(index => <svg key={index} viewBox="0 0 24 24" aria-hidden="true">
      <polygon points={star} className="star-empty" />
      {rating > index && <polygon points={star} className="star-filled" style={{ clipPath: rating < index + 1 ? 'inset(0 50% 0 0)' : undefined }} />}
    </svg>)}
  </span>;
}

export function ReadingHistoryDialog({ title, initialEntry, reviewOnly = false, copy, onClose, onSave }: {
  title: string;
  initialEntry?: ReadingHistoryInput;
  reviewOnly?: boolean;
  copy?: CopyOptions;
  onClose: () => void;
  onSave: (entry: ReadingHistoryInput, copy: CopyDetails) => Promise<void>;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  const [state, setState] = useState<ReadingState>(initialEntry?.state ?? 'Read');
  const [rating, setRating] = useState(initialEntry?.rating ?? null);
  const [reviewComment, setReviewComment] = useState(initialEntry?.reviewComment ?? '');
  const [startDate, setStartDate] = useState(initialEntry?.startDate ?? '');
  const [finishDate, setFinishDate] = useState(() => initialEntry ? initialEntry.finishDate ?? '' : new Date().toISOString().slice(0, 10));
  const [copyDetails, setCopyDetails] = useState(() => copy ? copyValues(copy.initial) : {});
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const editing = initialEntry !== undefined;
  const showReview = allowsReview(state);

  useEffect(() => {
    const element = dialog.current!;
    element.showModal();
    return () => element.close();
  }, []);

  function close() {
    dialog.current?.close();
    onClose();
  }

  return <dialog ref={dialog} className="rating-dialog" aria-labelledby="rating-title" onCancel={event => {
    event.preventDefault();
    if (!saving) close();
  }}>
    <form onSubmit={async event => {
      event.preventDefault();
      if (saving) return;
      setSaving(true); setError('');
      try {
        await onSave({
          state,
          ...(state !== 'ToBeRead' && { startDate: startDate || null }),
          ...(showReview && { rating, reviewComment: reviewComment.trim() || null, finishDate: finishDate || null }),
        }, copyDetails);
        close();
      }
      catch (error) {
        setError(apiMessage(error, reviewOnly ? 'Couldn’t save your review. Please try again.' : 'Couldn’t save your reading state. Please try again.'));
        setSaving(false);
      }
    }}>
      <h2 id="rating-title">{reviewOnly ? 'Edit review' : editing ? 'Update reading state' : 'Mark as read'}</h2>
      <p className="rating-book-title">{title}</p>
      {!reviewOnly && <label className="review-field">
        Reading state
        <select value={state} disabled={saving} onChange={event => setState(event.target.value as ReadingState)}>
          {Object.entries(readingStateLabels).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
        </select>
      </label>}
      {initialEntry && !reviewOnly && ((!showReview && (initialEntry.rating != null || initialEntry.reviewComment || initialEntry.finishDate))
        || (state === 'ToBeRead' && initialEntry.startDate)) && <p>Saving will clear details that don’t apply to this reading state.</p>}
      {showReview && <fieldset className="rating-field" disabled={saving}>
        <legend>Rating (optional). Half stars are allowed.</legend>
        <div className="rating-picker">
          <div aria-hidden="true"><Stars rating={rating ?? 0} /></div>
          <div className="rating-options">
            {ratings.map(value => <label key={value} title={`${value} out of 5 stars`}>
              <input type="radio" name="rating" value={value} aria-label={`${value} out of 5 stars`} checked={rating === value} onChange={() => setRating(value)} />
            </label>)}
          </div>
        </div>
        <p className="rating-selection">{rating === null ? 'No rating selected' : `${rating} out of 5 stars`}</p>
        {rating !== null && <button className="button button-secondary" type="button" onClick={() => setRating(null)}>Clear rating</button>}
      </fieldset>}
      {state !== 'ToBeRead' && <label className="review-field">
        Start date (optional)
        <input type="date" value={startDate} max="9999-12-31" disabled={saving} onChange={event => setStartDate(event.target.value)} />
      </label>}
      {showReview && <>
        <label className="review-field">
          Finish date (optional)
          <input type="date" value={finishDate} min={startDate || undefined} max="9999-12-31" disabled={saving} onChange={event => setFinishDate(event.target.value)} />
        </label>
        <label className="review-field">
          Review comment (optional)
          <textarea rows={3} maxLength={2000} value={reviewComment} disabled={saving} onChange={event => setReviewComment(event.target.value)} />
        </label>
      </>}
      {copy && <CopyFields value={copyDetails} suggestions={copy.suggestions} onChange={setCopyDetails} disabled={saving} />}
      {error && <p className="form-message" role="alert">{error}</p>}
      <div className="rating-actions">
        <button className="button button-secondary" type="button" disabled={saving} onClick={close}>Cancel</button>
        <button className="button button-primary" type="submit" disabled={saving}>{saving ? 'Saving…' : reviewOnly ? 'Save review' : 'Save reading state'}</button>
      </div>
    </form>
  </dialog>;
}
