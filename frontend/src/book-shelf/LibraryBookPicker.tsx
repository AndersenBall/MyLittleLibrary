import { useEffect, useState } from 'react';
import type { LibraryApi } from '../api/api';
import type { LibrarySpine } from './shelf';

type Props = { api: Pick<LibraryApi, 'listBooks'>; disabled: boolean; onPick: (book: LibrarySpine) => void };
const pageSize = 25;

export default function LibraryBookPicker({ api, disabled, onPick }: Props) {
  const [page, setPage] = useState(0);
  const [result, setResult] = useState<Awaited<ReturnType<LibraryApi['listBooks']>> | 'error' | null>(null);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    if (!page) return;
    const controller = new AbortController();
    void api.listBooks({ view: 'library', page, pageSize }, controller.signal).then(data => {
      if (controller.signal.aborted) return;
      const last = Math.max(1, Math.ceil(data.totalCount / data.pageSize));
      if (page > last) setPage(last);
      else setResult(data);
    }).catch(() => { if (!controller.signal.aborted) setResult('error'); });
    return () => controller.abort();
  }, [api, page, attempt]);

  function browse(next: number) { setResult(null); setPage(next); }
  const pages = result && result !== 'error' ? Math.ceil(result.totalCount / result.pageSize) : 0;
  return <fieldset className="library-book-picker" disabled={disabled}><legend>My Library</legend>
    {!page ? <button className="button button-secondary" onClick={() => browse(1)}>Browse my books</button>
      : result === 'error' ? <div role="alert">Couldn’t load your library. <button onClick={() => { setResult(null); setAttempt(n => n + 1); }}>Retry</button></div>
      : !result ? <p role="status">Loading your books…</p>
      : !result.items.length ? <p>Your library is empty. You can still decorate with the tray below.</p>
      : <><label>Choose a library book<select value="" onChange={event => {
        const book = result.items.find(item => item.workId === event.target.value);
        if (book) onPick({ workId: book.workId, title: book.title, authors: book.authors });
      }}><option value="" disabled>Select a title</option>{result.items.map(book => <option key={book.workId} value={book.workId}>{book.title}{book.authors.length ? ` — ${book.authors.join(', ')}` : ''}</option>)}</select></label>
        {pages > 1 && <div className="shelf-library-pages"><button disabled={page === 1} onClick={() => browse(page - 1)}>Previous</button><span>Page {page} of {pages}</span><button disabled={page >= pages} onClick={() => browse(page + 1)}>Next</button></div>}
      </>}
  </fieldset>;
}
