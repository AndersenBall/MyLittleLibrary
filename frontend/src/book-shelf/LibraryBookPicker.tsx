import { useEffect, useState } from 'react';
import type { LibraryApi } from '../api/api';
import { Cover } from '../books/Cover';
import type { LibrarySpine } from './shelf';

type Props = { api: Pick<LibraryApi, 'listBooks'>; disabled: boolean; selectedId?: string; onPick: (book: LibrarySpine) => void };
const pageSize = 25;

export default function LibraryBookPicker({ api, disabled, selectedId, onPick }: Props) {
  const [page, setPage] = useState(1);
  const [result, setResult] = useState<Awaited<ReturnType<LibraryApi['listBooks']>> | 'error' | null>(null);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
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
  return <details className="library-book-picker" open><summary>My books</summary>
    {result === 'error' ? <div role="alert">Couldn’t load your library. <button onClick={() => { setResult(null); setAttempt(n => n + 1); }}>Retry</button></div>
      : !result ? <p role="status">Loading your books…</p>
      : !result.items.length ? <p>Your library is empty. You can still decorate with the tray below.</p>
      : <><ul className="shelf-library-list" aria-label="Books in My Library">
          {result.items.map(({ workId, title, authors, coverUrl }) => <li key={workId}>
            <button type="button" disabled={disabled} aria-label={[title, ...authors].join(' — ')} aria-pressed={selectedId === workId} onClick={() => onPick({ workId, title, authors })}>
              <Cover src={coverUrl} title={title} authors={authors} className="shelf-mini-cover" lazy />
              <strong>{title}</strong>{authors.length > 0 && <small>{authors.join(', ')}</small>}
            </button>
          </li>)}
        </ul>
        {pages > 1 && <div className="shelf-library-pages"><button disabled={page === 1} onClick={() => browse(page - 1)}>Previous</button><span>Page {page} of {pages}</span><button disabled={page >= pages} onClick={() => browse(page + 1)}>Next</button></div>}
      </>}
  </details>;
}
