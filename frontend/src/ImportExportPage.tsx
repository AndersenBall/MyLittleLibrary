import { useEffect, useRef, useState, type FormEvent } from 'react';
import { apiMessage, type LibraryApi } from './api';
import { importStoryGraph, parseStoryGraph, type ImportResult } from './storyGraphImport';

export default function ImportExportPage({ api }: { api: LibraryApi }) {
  const request = useRef<AbortController | null>(null);
  const [file, setFile] = useState<File | null>(null);
  const [running, setRunning] = useState(false);
  const [total, setTotal] = useState(0);
  const [results, setResults] = useState<ImportResult[]>([]);
  const [error, setError] = useState('');

  useEffect(() => () => request.current?.abort(), []);

  async function start(event: FormEvent) {
    event.preventDefault();
    if (!file || request.current) return;
    const controller = new AbortController();
    const { signal } = controller;
    request.current = controller;
    setRunning(true); setTotal(0); setResults([]); setError('');
    try {
      const rows = parseStoryGraph(await file.text());
      signal.throwIfAborted();
      if (!rows.length) throw new Error('This CSV has no books to import.');
      setTotal(rows.length);
      await importStoryGraph(rows, api, signal, result => {
        if (!signal.aborted) setResults(current => [...current, result]);
      });
    } catch (error) {
      if (!signal.aborted) setError(error instanceof Error ? error.message : apiMessage(error, 'Couldn’t import this file.'));
    } finally {
      request.current = null;
      if (!signal.aborted) setRunning(false);
    }
  }

  const complete = !running && total > 0 && results.length === total;
  const counts = results.reduce<Partial<Record<ImportResult['status'], number>>>((counts, { status }) => {
    counts[status] = (counts[status] ?? 0) + 1;
    return counts;
  }, {});
  const added = (counts.added ?? 0) + (counts.markedRead ?? 0) + (counts.needsRating ?? 0) + (counts.readFailed ?? 0);
  const issues = complete ? results.filter(({ status }) => status === 'failed' || status === 'needsRating' || status === 'readFailed') : [];

  return <section className="page import-page">
    <div className="page-heading compact"><div><p className="eyebrow">Move your books</p><h1>Import / Export</h1><p className="lede">Bring your books from StoryGraph into My Little Library.</p></div></div>
    <form className="stats-panel import-form" onSubmit={start}>
      <h2>Import from StoryGraph</h2>
      <p>Books are matched by ISBN. Audiobooks, rows without a valid ISBN, and editions already in your library are skipped.</p>
      <p>Newly added books marked as finished also go to Read Books if they have a supported rating (1–5 stars in half-star increments).</p>
      <label htmlFor="storygraph-file">StoryGraph CSV</label>
      <input id="storygraph-file" type="file" accept=".csv,text/csv" required disabled={running} onChange={event => {
        setFile(event.target.files?.[0] ?? null); setTotal(0); setResults([]); setError('');
      }} />
      <button className="button button-primary" type="submit" disabled={!file || running}>{running ? 'Importing…' : 'Start import'}</button>
      {running && <p role="status">{total === 0 ? 'Reading your CSV…' : 'Keep this page open while your books are imported.'}</p>}
      {error && <p className="form-message" role="alert">{error}</p>}
    </form>
    {total > 0 && <div className="stats-panel import-form">
      <label htmlFor="storygraph-progress">Import progress</label>
      <progress id="storygraph-progress" value={results.length} max={total} />
      <p>{results.length} of {total} rows processed</p>
      {complete && <>
        <p role="status">Import complete: {added} added to the library, {counts.markedRead ?? 0} marked as read, {counts.failed ?? 0} could not be added.</p>
        <p>Skipped: {counts.audio ?? 0} audiobooks, {counts.invalidIsbn ?? 0} missing or invalid ISBNs, {counts.existing ?? 0} already in the library or duplicated.</p>
        {issues.length > 0 && <details>
          <summary>{issues.length} rows need attention</summary>
          <ul>{issues.map(({ title, isbn, status, message }, index) => <li key={index}>
            <strong>{title || isbn}</strong>{title && ` (ISBN ${isbn})`}: {status === 'needsRating'
              ? 'Added to the library only. No supported rating was provided.' : status === 'readFailed'
              ? 'Added to the library, but couldn’t mark as read.' : message}
          </li>)}</ul>
        </details>}
      </>}
    </div>}
  </section>;
}
