import { useEffect, useId, useRef, useState } from 'react';
import { apiMessage, type CatalogEdition, type CopyDetails, type EditionFormat, type UpdateBookCopyRequest } from '../api/api';
import { EditableDropdown } from './EditableDropdown';

export type CopyOptions = { initial: CopyDetails; suggestions?: CatalogEdition[] };

export function copyValues(copy: CopyDetails): CopyDetails {
  return { coverUrl: copy.coverUrl ?? null, pageCount: copy.pageCount ?? null, format: copy.format ?? null, isbn: copy.isbn ?? null };
}

export function CopyFields({ value, suggestions = [], onChange, disabled }: {
  value: CopyDetails; suggestions?: CatalogEdition[]; onChange: (value: CopyDetails) => void; disabled: boolean;
}) {
  const [originalCover] = useState(value.coverUrl);
  const [pageText, setPageText] = useState(() => value.pageCount?.toString() ?? '');
  const covers = [...new Set([originalCover, ...suggestions.map(edition => edition.coverUrl)]
    .filter((url): url is string => !!url))];
  const pages = [...new Set(suggestions.flatMap(edition => edition.pageCount == null ? [] : [edition.pageCount]))].sort((a, b) => a - b);
  const isbns = [...new Set(suggestions.flatMap(edition => [...edition.isbn13, ...edition.isbn10]))];
  return <fieldset className="copy-fields" disabled={disabled}>
    <legend>Copy details (optional)</legend>
    {covers.length ? <div className="copy-cover-options" role="group" aria-label="Cover picture">
      {covers.map((url, index) => <button key={url} type="button" className="button button-secondary"
        aria-pressed={value.coverUrl === url}
        onClick={() => onChange({ ...value, coverUrl: url })}>
        <img src={url} loading="lazy" referrerPolicy="no-referrer" alt="" />
        <span>Cover {index + 1}{value.coverUrl === url ? ' · Selected' : ''}</span>
      </button>)}
      <button type="button" className="button button-secondary" aria-pressed={!value.coverUrl}
        onClick={() => onChange({ ...value, coverUrl: null })}>No cover{!value.coverUrl ? ' · Selected' : ''}</button>
    </div> : <p>No cover available.</p>}
    <EditableDropdown label="Page count" numeric value={pageText} options={pages.map(String)}
        onChange={(text, input) => {
          const count = Number(text);
          const valid = /^[0-9]+$/.test(text) && count > 0 && count <= 2_147_483_647;
          input.setCustomValidity(!text || valid ? '' : 'Enter a positive whole number up to 2,147,483,647.');
          setPageText(text);
          onChange({ ...value, pageCount: valid ? count : null });
        }} />

    <label className="review-field">Format
      <select value={value.format ?? ''} onChange={event => onChange({ ...value, format: (event.currentTarget.value || null) as EditionFormat | null })}>
        <option value="">Unknown</option><option>Print</option><option>Ebook</option><option>Audiobook</option>
      </select>
    </label>
    <EditableDropdown label="ISBN" value={value.isbn ?? ''} maxLength={32} options={isbns}
      onChange={isbn => onChange({ ...value, isbn: isbn || null })} />
  </fieldset>;
}

export function CopyDetailsDialog({ title, heading, initial, suggestions, initialLibraryDate, onClose, onSave }: CopyOptions & {
  title: string; heading: string; initialLibraryDate?: string; onClose: () => void; onSave: (copy: UpdateBookCopyRequest) => Promise<void>;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  const id = useId();
  const [copy, setCopy] = useState(() => copyValues(initial));
  const [libraryAddedDate, setLibraryAddedDate] = useState(initialLibraryDate ?? '');
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => {
    const modal = dialog.current!;
    modal.showModal();
    return () => modal.close();
  }, []);
  function close() {
    dialog.current?.close();
    onClose();
  }
  return <dialog ref={dialog} className="rating-dialog" aria-labelledby={id} onCancel={event => {
    event.preventDefault();
    if (!saving) close();
  }}>
    <form onSubmit={async event => {
      event.preventDefault();
      if (saving) return;
      setSaving(true); setError('');
      try {
        await onSave(libraryAddedDate && libraryAddedDate !== initialLibraryDate ? { ...copy, libraryAddedDate } : copy);
        close();
      }
      catch (error) { setError(apiMessage(error, 'Couldn’t save your copy. Please try again.')); setSaving(false); }
    }}>
      <h2 id={id}>{heading}</h2><p className="rating-book-title">{title}</p>
      {initialLibraryDate !== undefined && <label className="review-field">Date added to library
        <input type="date" value={libraryAddedDate} min="0001-01-01" max="9999-12-31" required disabled={saving}
          onChange={event => setLibraryAddedDate(event.currentTarget.value)} />
      </label>}
      <CopyFields value={copy} suggestions={suggestions} onChange={setCopy} disabled={saving} />
      {error && <p className="form-message" role="alert">{error}</p>}
      <div className="rating-actions"><button className="button button-secondary" type="button" disabled={saving} onClick={close}>Cancel</button>
        <button className="button button-primary" type="submit" disabled={saving}>{saving ? 'Saving…' : 'Save copy'}</button></div>
    </form>
  </dialog>;
}
