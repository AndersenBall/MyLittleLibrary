import { useCallback, useEffect, useState } from 'react';
import { createPortal } from 'react-dom';
import { Bar, BarChart, CartesianGrid, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import type { LibraryApi } from '../api/api';
import { paths } from '../app/routes';

const monthFormat = new Intl.DateTimeFormat(undefined, { month: 'short', timeZone: 'UTC' });
const months = Array.from({ length: 12 }, (_, index) => monthFormat.format(new Date(Date.UTC(2000, index, 1))));
const number = new Intl.NumberFormat();
const genreLimit = 8;
type Stats = Awaited<ReturnType<LibraryApi['getStats']>>;

function countBooksReadThisYear(stats: Stats) {
  return stats.booksReadByMonth.reduce((total, count) => total + count, 0);
}

export default function StatsPage({ api, slideshow = false }: { api: LibraryApi; slideshow?: boolean }) {
  const [stats, setStats] = useState<Stats>();
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    void api.getStats(controller.signal).then(data => {
      if (!controller.signal.aborted) setStats(data);
    }).catch(() => {
      if (!controller.signal.aborted) setFailed(true);
    });
    return () => controller.abort();
  }, [api, attempt]);

  const status = failed ? <div className="status-panel error" role="alert">
    <strong>We couldn’t load your stats.</strong><button className="button button-secondary" type="button" onClick={() => { setFailed(false); setAttempt(value => value + 1); }}>Retry</button>
  </div> : <div className="status-panel" role="status"><span className="spinner" />Loading your stats…</div>;

  if (slideshow) return <main className="stats-slideshow">
    {createPortal(<link rel="manifest" href="/stats-slideshow.webmanifest" />, document.head)}
    {stats ? <StatsSlideshow stats={stats} /> : status}
  </main>;

  return <section className="page stats-page">
    <div className="page-heading compact">
      <div><p className="eyebrow">Your reading life</p><h1>Stats</h1><p className="lede">See what you’ve read this year and what’s on your shelf.</p></div>
      <a className="button button-primary stats-slideshow-link" href={paths.statsSlideshow}>Play slideshow</a>
    </div>
    {stats ? <StatsSummary stats={stats} /> : status}
  </section>;
}

const slideDuration = 8000;
const slides = ['finished', 'pages', 'shelf', 'months', 'genres'] as const;

function StatsSlideshow({ stats }: { stats: Stats }) {
  const [index, setIndex] = useState(0);
  const slide = slides[index];
  const advance = useCallback(() => setIndex(current => (current + 1) % slides.length), []);

  useEffect(() => {
    const timer = window.setTimeout(advance, slideDuration);
    return () => window.clearTimeout(timer);
  }, [advance, index]);

  useEffect(() => {
    const wakeLock = navigator.wakeLock;
    if (!wakeLock) return;
    let active = true;
    let lock: WakeLockSentinel | undefined;
    async function keepScreenOn() {
      if (document.hidden || (lock && !lock.released)) return;
      try {
        const next = await wakeLock.request('screen');
        if (!active || document.hidden || (lock && !lock.released)) await next.release();
        else lock = next;
      } catch {
        // The slideshow still runs if the device declines the wake lock.
      }
    }
    void keepScreenOn();
    document.addEventListener('visibilitychange', keepScreenOn);
    return () => {
      active = false;
      document.removeEventListener('visibilitychange', keepScreenOn);
      if (lock && !lock.released) void lock.release().catch(() => {});
    };
  }, []);

  const booksReadThisYear = countBooksReadThisYear(stats);
  const metric = {
    finished: { label: 'Books finished', value: booksReadThisYear, detail: `Reading in ${stats.year}`, mark: '✦' },
    pages: { label: 'Pages read', value: stats.pagesRead, detail: `Finished books with known page counts in ${stats.year}`, mark: '❧' },
    shelf: { label: 'Books on your shelf', value: stats.libraryBooks, detail: 'Your library', mark: '✧' },
  };
  const peakMonth = Math.max(1, ...stats.booksReadByMonth);
  const peakGenre = stats.genres[0]?.count || 1;

  return <><section key={slide} className={`stat-slide stat-slide-${slide}`}>
    {slide === 'months' ? <>
      <p className="stat-slide-kicker">Reading in {stats.year}</p>
      <h1>Reading by month</h1>
      {booksReadThisYear > 0 ? <ol className="stat-months-chart" role="list" aria-label="Books finished each month">
        {stats.booksReadByMonth.map((count, month) => <li key={month}>
          <span className="stat-month-label">{months[month]}</span>
          <span className="stat-month-track">
            <span className="stat-month-count">{number.format(count)}</span>
            <span className="stat-month-bar" aria-hidden="true" style={{ height: `${count / peakMonth * 100}%` }} />
          </span>
        </li>)}
      </ol> : <p className="stat-slide-note">No books with a finish date this year yet.</p>}
    </> : slide === 'genres' ? <>
      <p className="stat-slide-kicker">Your library</p>
      <h1>Top genres</h1>
      {stats.genres.length > 0 ? <>
        <ol className="stat-genres-chart" role="list" aria-label="Books on your shelf by genre">
          {stats.genres.slice(0, 5).map(({ name, count }) => <li key={name}>
            <span>{name}</span><strong>{number.format(count)}</strong>
            <span className="stat-genre-track" aria-hidden="true"><span style={{ width: `${count / peakGenre * 100}%` }} /></span>
          </li>)}
        </ol>
        <p className="stat-slide-note">A book can count toward more than one genre.</p>
      </> : <p className="stat-slide-note">{stats.libraryBooks ? 'None of your shelf books have genre tags yet.' : 'Add books to your library to see its genres here.'}</p>}
    </> : <>
      <span className="stat-slide-mark" aria-hidden="true">{metric[slide].mark}</span>
      <h1>{metric[slide].label}</h1>
      <p className="stat-slide-number">{number.format(metric[slide].value)}</p>
      <p className="stat-slide-note">{metric[slide].detail}</p>
    </>}
  </section><button type="button" className="stat-slide-next" aria-label="Next stat" onClick={advance} /></>;
}

function StatsSummary({ stats }: { stats: Stats }) {
  const booksReadThisYear = countBooksReadThisYear(stats);
  const monthly = stats.booksReadByMonth.map((count, index) => ({ name: months[index], count }));
  const topGenres = stats.genres.slice(0, genreLimit);
  return <>
    <dl className="stats-totals">
      <div><dt>Books finished in {stats.year}</dt><dd>{number.format(booksReadThisYear)}</dd></div>
      <div><dt>Pages read in {stats.year}</dt><dd>{number.format(stats.pagesRead)}<small className="stats-note">From finished books with a known page count</small></dd></div>
      <div><dt>Books on your shelf</dt><dd>{number.format(stats.libraryBooks)}</dd></div>
    </dl>
    <div className="stats-charts">
      <section className="stats-panel" aria-labelledby="reading-stats-heading">
        <h2 id="reading-stats-heading">Reading by month</h2>
        <p className="stats-note">Books finished each month in {stats.year}, based on the finish dates you’ve entered.</p>
        {booksReadThisYear > 0 ? <>
          <div className="stats-chart">
            <ResponsiveContainer width="100%" height={240}>
              <BarChart data={monthly} title="Books finished by month" margin={{ top: 8, right: 4 }}>
                <CartesianGrid vertical={false} stroke="#e6e5dd" />
                <XAxis dataKey="name" tickLine={false} tick={{ fontSize: 11 }} />
                <YAxis allowDecimals={false} width={30} tickLine={false} tick={{ fontSize: 12 }} />
                <Tooltip />
                <Bar dataKey="count" name="Books finished" fill="#2f5b4b" radius={[4, 4, 0, 0]} maxBarSize={32} isAnimationActive={false} />
              </BarChart>
            </ResponsiveContainer>
          </div>
          <ChartCounts title="View monthly counts" entries={monthly} />
        </> : <p className="stats-empty">No books with a finish date this year yet. You can add one from Reading History.</p>}
        {stats.booksWithoutFinishDate > 0 && <p className="stats-note stats-count-note">Read entries without a finish date: {number.format(stats.booksWithoutFinishDate)}</p>}
      </section>
      <section className="stats-panel" aria-labelledby="genre-stats-heading">
        <h2 id="genre-stats-heading">Library genres</h2>
        <p className="stats-note">{stats.genres.length > genreLimit ? `Top ${genreLimit} genres on your shelf. ` : ''}A book can count toward more than one genre.</p>
        {topGenres.length > 0 ? <>
          <div className="stats-chart">
            <ResponsiveContainer width="100%" height={Math.max(160, topGenres.length * 32 + 36)}>
              <BarChart layout="vertical" data={topGenres} title="Most common genres on your shelf" margin={{ top: 8, right: 12 }}>
                <CartesianGrid horizontal={false} stroke="#e6e5dd" />
                <XAxis type="number" allowDecimals={false} tickLine={false} tick={{ fontSize: 12 }} />
                <YAxis type="category" dataKey="name" width={115} tickLine={false} tick={{ fontSize: 12 }}
                  tickFormatter={name => name.length > 15 ? `${name.slice(0, 14)}…` : name} />
                <Tooltip />
                <Bar dataKey="count" name="Books on shelf" fill="#a16037" radius={[0, 4, 4, 0]} maxBarSize={20} isAnimationActive={false} />
              </BarChart>
            </ResponsiveContainer>
          </div>
          <ChartCounts title="View all genre counts" entries={stats.genres} />
        </> : <p className="stats-empty">{stats.libraryBooks ? 'None of your shelf books have genre tags yet.' : 'Add books to your library to see its genres here.'}</p>}
        {stats.booksWithoutGenres > 0 && <p className="stats-note stats-count-note">Shelf books without genre tags: {number.format(stats.booksWithoutGenres)}</p>}
      </section>
    </div>
  </>;
}

function ChartCounts({ title, entries }: { title: string; entries: { name: string; count: number }[] }) {
  return <details className="stats-counts"><summary>{title}</summary><dl>
    {entries.map(({ name, count }) => <div key={name}><dt>{name}</dt><dd>{number.format(count)}</dd></div>)}
  </dl></details>;
}
