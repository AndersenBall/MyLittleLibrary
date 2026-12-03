import { useEffect, useRef, useState, type FormEvent } from 'react';
import { apiMessage, type LibraryApi } from '../api/api';
import { importStatusLabels, importStoryGraph, parseStoryGraph, type ImportProgress, type ImportResponse, type ImportResult } from './storyGraphImport';

function bookName({ title, isbn }: Pick<ImportResult, 'title' | 'isbn'>) {
  return title ? (isbn ? `${title} (ISBN ${isbn})` : title) : isbn ? `ISBN ${isbn}` : 'Untitled row';
}

function ApiResponses({ responses }: { responses: ImportResponse[] }) {
  if (!responses.length) return null;
  return <ul>{responses.map(({ operation, httpStatus, message, failed }, index) => <li key={index}>
    {operation}{httpStatus === undefined ? '' : ` — HTTP ${httpStatus}`}: {failed && <strong>Error: </strong>}{message}
  </li>)}</ul>;
}

export default function ImportExportPage({ api }: { api: LibraryApi }) {
  const request = useRef<AbortController | null>(null);
  const [file, setFile] = useState<File | null>(null);
  const [running, setRunning] = useState(false);
  const [total, setTotal] = useState(0);
  const [results, setResults] = useState<ImportResult[]>([]);
  const [batch, setBatch] = useState<ImportProgress | null>(null);
  const [current, setCurrent] = useState<ImportProgress | null>(null);
  const [errorsOnly, setErrorsOnly] = useState(false);
  const [error, setError] = useState('');

  useEffect(() => () => request.current?.abort(), []);

  async function start(event: FormEvent) {
    event.preventDefault();
    if (!file || request.current) return;
    const controller = new AbortController();
    const { signal } = controller;
    request.current = controller;
    setRunning(true); setTotal(0); setResults([]); setBatch(null); setCurrent(null); setErrorsOnly(false); setError('');
    try {
      const rows = parseStoryGraph(await file.text());
      signal.throwIfAborted();
      if (!rows.length) throw new Error('This CSV has no books to import.');
      setTotal(rows.length);
      await importStoryGraph(rows, api, signal, result => {
        setCurrent(null);
        setResults(previous => [...previous, result]);
      }, progress => {
        if (progress.book) setCurrent(progress);
        else setBatch(progress);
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
  const added = (counts.added ?? 0) + (counts.markedRead ?? 0) + (counts.readFailed ?? 0);
  const issues = results.filter(({ status }) => status === 'failed' || status === 'readFailed');
  const visibleResults = errorsOnly ? issues : results;

  return <section className="page import-page">
    <div className="page-heading compact"><div><p className="eyebrow">Move your books</p><h1>Import / Export</h1><p className="lede">Bring your books from StoryGraph into My Little Library.</p></div></div>
    <form className="stats-panel import-form" onSubmit={start}>
      <h2>Import from StoryGraph</h2>
      <p>Books marked Owned in StoryGraph are added to My Library. Every supported reading status is preserved in Reading History, including books you don’t own; unowned rows are never added to My Library.</p>
      <p>Audiobooks, rows without a valid ISBN, and editions already in your library or reading history are skipped. StoryGraph ratings are kept when they’re 1–5 stars in half-star increments.</p>
      <label htmlFor="storygraph-file">StoryGraph CSV</label>
      <input id="storygraph-file" type="file" accept=".csv,text/csv" required disabled={running} onChange={event => {
        setFile(event.target.files?.[0] ?? null); setTotal(0); setResults([]); setBatch(null); setCurrent(null); setErrorsOnly(false); setError('');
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
        <p role="status">Import complete: {added} added to the library, {(counts.markedRead ?? 0) + (counts.readOnly ?? 0)} marked as read, {counts.failed ?? 0} could not be imported.</p>
        {!!counts.readFailed && <p>Added to the library but could not mark as read: {counts.readFailed}.</p>}
        <p>Skipped: {counts.audio ?? 0} audiobooks, {counts.invalidIsbn ?? 0} missing or invalid ISBNs, {counts.notOwned ?? 0} not owned and not finished, {counts.existing ?? 0} already in your lists or duplicated.</p>
      </>}
    </div>}
    {total > 0 && <section className="stats-panel import-form import-activity" aria-labelledby="import-activity-heading">
      <h2 id="import-activity-heading">Import activity</h2>
      {batch?.pending && <p role="status">{batch.pending}: Checking stored editions…</p>}
      {current?.book && <div>
        <p role="status"><strong>Current book: {bookName(current.book)}</strong>{current.pending && ` — ${current.pending}…`}</p>
        <ApiResponses responses={current.responses} />
      </div>}
      {batch && <ApiResponses responses={batch.responses} />}
      {results.length > 0 && <details open>
        <summary>Book results ({results.length}, newest first)</summary>
        <label><input type="checkbox" checked={errorsOnly} onChange={event => setErrorsOnly(event.target.checked)} /> Errors only ({issues.length})</label>
        {visibleResults.length === 0 ? <p>No book errors reported.</p> : <ol reversed>{visibleResults.map((result, index) => <li key={index}>
          <strong>{bookName(result)}</strong> — {importStatusLabels[result.status]}{result.message && `: ${result.message}`}
          <ApiResponses responses={result.responses} />
        </li>).reverse()}</ol>}
      </details>}
    </section>}
  </section>;
}
