import { useEffect, useRef, useState, type FormEvent } from 'react';
import { apiMessage, type LibraryApi } from '../api/api';
import { countImportResults, importStatusLabels, importStoryGraph, parseStoryGraph, type ImportProgress, type ImportResponse, type ImportResult } from './storyGraphImport';

function bookName({ title, isbn }: Pick<ImportResult, 'title' | 'isbn'>) {
  return title ? (isbn ? `${title} (ISBN ${isbn})` : title) : isbn ? `ISBN ${isbn}` : 'Untitled row';
}

function ApiResponses({ responses }: { responses: ImportResponse[] }) {
  if (!responses.length) return null;
  return <ul>{responses.map(({ operation, httpStatus, message, failed }, index) => <li key={index}>
    {operation}{httpStatus === undefined ? '' : ` — HTTP ${httpStatus}`}: {failed && <strong>Failed: </strong>}{message}
  </li>)}</ul>;
}

export default function ImportExportPage({ api }: { api: LibraryApi }) {
  const request = useRef<AbortController | null>(null);
  const [file, setFile] = useState<File | null>(null);
  const [running, setRunning] = useState(false);
  const [total, setTotal] = useState(0);
  const [processed, setProcessed] = useState(0);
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
    setRunning(true); setTotal(0); setProcessed(0); setResults([]); setBatch(null); setCurrent(null); setErrorsOnly(false); setError('');
    try {
      const rows = parseStoryGraph(await file.text());
      signal.throwIfAborted();
      if (!rows.length) throw new Error('This CSV has no books to import.');
      setTotal(rows.length);
      await importStoryGraph(rows, api, signal, result => {
        setCurrent(null);
        setResults(previous => [...previous, result]);
      }, progress => {
        setProcessed(progress.completed);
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

  const complete = !running && total > 0 && processed === total;
  const counts = countImportResults(results);
  const issues = results.filter(({ status }) => status === 'failed' || status === 'needsLookup');
  const visibleResults = errorsOnly ? issues : results;

  return <section className="page import-page">
    <div className="page-heading compact"><div><p className="eyebrow">Move your books</p><h1>Import / Export</h1><p className="lede">Bring your books from StoryGraph into My Little Library.</p></div></div>
    <form className="stats-panel import-form" onSubmit={start}>
      <h2>Import from StoryGraph</h2>
      <p>Books marked Owned in StoryGraph are added to My Library. Every supported reading status is preserved in Reading History, including books you don’t own; unowned rows are never added to My Library.</p>
      <p>We use the first work with an exact ISBN match. If no work matches, we try the exact title and a matching author. Unresolved rows are listed for review. Existing shelf and reading entries stay unchanged. StoryGraph ratings are kept when they’re 1–5 stars in half-star increments.</p>
      <label htmlFor="storygraph-file">StoryGraph CSV</label>
      <input id="storygraph-file" type="file" accept=".csv,text/csv" required disabled={running} onChange={event => {
        setFile(event.target.files?.[0] ?? null); setTotal(0); setProcessed(0); setResults([]); setBatch(null); setCurrent(null); setErrorsOnly(false); setError('');
      }} />
      <button className="button button-primary" type="submit" disabled={!file || running}>{running ? 'Importing…' : 'Start import'}</button>
      {running && <p role="status">{total === 0 ? 'Reading your CSV…' : 'Keep this page open while your books are imported.'}</p>}
      {error && <p className="form-message" role="alert"><strong>Failed: </strong>{error}</p>}
    </form>
    {total > 0 && <div className="stats-panel import-form">
      <label htmlFor="storygraph-progress">Import progress</label>
      <progress id="storygraph-progress" value={processed} max={total} />
      <p>{processed} of {total} rows processed</p>
      {complete && <>
        <p role="status">Import complete: {counts.library} added to the library, {counts.history} saved to Reading History, {counts.failed ?? 0} failed, {counts.needsLookup ?? 0} need review.</p>
        <p>Already present: {counts.existing ?? 0}. Rows are matched by ISBN first, then by exact title and compatible author.</p>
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
          <strong>{bookName(result)}</strong> — {result.status === 'failed' || result.status === 'needsLookup'
            ? <><strong>Failed: </strong>{result.message || [...result.responses].reverse().find(response => response.failed)?.message || importStatusLabels[result.status]}</>
            : <>{importStatusLabels[result.status]}{result.message && `: ${result.message}`}</>}
          <ApiResponses responses={result.responses} />
        </li>).reverse()}</ol>}
      </details>}
    </section>}
  </section>;
}
