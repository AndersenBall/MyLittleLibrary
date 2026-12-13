import { useCallback, useEffect, useState } from 'react';
import { createPortal } from 'react-dom';
import { Bar, BarChart, CartesianGrid, DefaultZIndexes, ResponsiveContainer, Tooltip, XAxis, YAxis, ZIndexLayer, usePlotArea } from 'recharts';
import type { LibraryApi } from '../api/api';
import { paths } from '../app/routes';
import { StatsBooks } from './StatsBooks';

const monthFormat = new Intl.DateTimeFormat(undefined, { month: 'short', timeZone: 'UTC' });
const fullMonthFormat = new Intl.DateTimeFormat(undefined, { month: 'long', timeZone: 'UTC' });
const months = Array.from({ length: 12 }, (_, index) => monthFormat.format(new Date(Date.UTC(2000, index, 1))));
const fullMonths = months.map((_, index) => fullMonthFormat.format(new Date(Date.UTC(2000, index, 1))));
const number = new Intl.NumberFormat();
const genreLimit = 8;
type Stats = Awaited<ReturnType<LibraryApi['getStats']>>;
type Period = { year?: number; month?: number };

function countBooksReadThisYear(stats: Stats) {
  return stats.booksReadByMonth.reduce((total, count) => total + count, 0);
}

export default function StatsPage({ api, slideshow = false }: { api: LibraryApi; slideshow?: boolean }) {
  const [period, setPeriod] = useState<Period>({});
  const [result, setResult] = useState<{ period: Period; stats: Stats }>();
  const [failedPeriod, setFailedPeriod] = useState<Period>();
  const [booksRevision, setBooksRevision] = useState(0);

  useEffect(() => {
    const controller = new AbortController();
    void api.getStats(controller.signal, slideshow ? undefined : period).then(stats => {
      if (!controller.signal.aborted) setResult({ period, stats });
    }).catch(() => {
      if (!controller.signal.aborted) setFailedPeriod(period);
    });
    return () => controller.abort();
  }, [api, period, slideshow]);

  const stats = result?.period === period ? result.stats : undefined;
  const failed = failedPeriod === period;
  const retry = () => setPeriod(current => ({ ...current }));
  const selectMonth = (month?: number) => setPeriod(current => current.month === month ? current : { ...current, month });
  const status = failed ? <div className="status-panel error" role="alert">
    <strong>We couldn’t load your stats.</strong><button className="button button-secondary" type="button" onClick={retry}>Retry</button>
  </div> : <div className="status-panel" role="status"><span className="spinner" />Loading your stats…</div>;

  if (slideshow) return <main className="stats-slideshow">
    {createPortal(<link rel="manifest" href="/stats-slideshow.webmanifest" />, document.head)}
    {stats ? <StatsSlideshow stats={stats} /> : status}
  </main>;

  // The monthly chart covers the whole year, so it can stay visible while another month loads.
  const displayedResult = result && (period.year === undefined || period.year === result.stats.year) ? result : undefined;
  return <section className="page stats-page">
    <div className="page-heading compact">
      <div><p className="eyebrow">Your reading life</p><h1>Stats</h1><p className="lede">See what you’ve read and added to your library.</p></div>
      <a className="button button-primary stats-slideshow-link" href={paths.statsSlideshow}>Play slideshow</a>
    </div>
    {result && <div className="stats-filters" role="group" aria-label="Stats period">
      <label>Year
        <select value={period.year ?? result.stats.year} onChange={event => {
          const year = Number(event.currentTarget.value);
          setPeriod(current => ({ ...current, year }));
        }}>
          {result.stats.availableYears.map(year => <option key={year} value={year}>{year}</option>)}
        </select>
      </label>
      <label>Month
        <select value={period.month ?? ''} onChange={event => selectMonth(Number(event.currentTarget.value) || undefined)}>
          <option value="">All months</option>
          {fullMonths.map((month, index) => <option key={index} value={index + 1}>{month}</option>)}
        </select>
      </label>
      {displayedResult && !stats && (failed ? <span className="stats-note" role="alert">
        Couldn’t update the stats. Showing the previous period. <button className="stats-retry" type="button" onClick={retry}>Retry</button>
      </span> : <span className="stats-note" role="status">Updating stats…</span>)}
    </div>}
    {displayedResult ? <StatsSummary stats={displayedResult.stats} month={displayedResult.period.month}
      selectedMonth={period.month} onSelectMonth={selectMonth} api={api} booksRevision={booksRevision} onBooksChange={() => {
        retry();
        setBooksRevision(current => current + 1);
      }} /> : status}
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

function StatsSummary({ stats, month, selectedMonth, onSelectMonth, api, booksRevision, onBooksChange }: {
  stats: Stats; month?: number; selectedMonth?: number; onSelectMonth: (month: number) => void;
  api: LibraryApi; booksRevision: number; onBooksChange: () => void;
}) {
  const booksReadThisYear = countBooksReadThisYear(stats);
  const booksFinished = month === undefined ? booksReadThisYear : stats.booksReadByMonth[month - 1];
  const periodLabel = month === undefined ? String(stats.year) : `${fullMonths[month - 1]} ${stats.year}`;
  const monthly = stats.booksReadByMonth.map((count, index) => ({ name: months[index], count }));
  const topGenres = stats.genresRead.slice(0, genreLimit);
  const bookListProps = { api, year: stats.year, month, periodLabel, revision: booksRevision, onChange: onBooksChange };
  return <>
    <dl className="stats-totals">
      <div><dt>Books finished in {periodLabel}</dt><dd>{number.format(booksFinished)}</dd></div>
      <div><dt>Pages read in {periodLabel}</dt><dd>{number.format(stats.pagesRead)}<small className="stats-note">From finished books with a known page count</small></dd></div>
      <div><dt>Books added to library in {periodLabel}</dt><dd>{number.format(stats.booksAddedToLibrary)}</dd>
        <dd className="stats-total-books"><StatsBooks {...bookListProps} view="library" count={stats.booksAddedToLibrary} /></dd>
      </div>
    </dl>
    <div className="stats-charts">
      <section className="stats-panel" aria-labelledby="reading-stats-heading">
        <h2 id="reading-stats-heading">Reading by month in {stats.year}</h2>
        <p className="stats-note">Books finished each month in {stats.year}, based on the finish dates you’ve entered.{booksReadThisYear > 0 && ' Select a column to filter by month.'}</p>
        {booksReadThisYear > 0 ? <>
          <div className="stats-chart stats-month-chart">
            <ResponsiveContainer width="100%" height={240}>
              <BarChart data={monthly} title="Books finished by month" margin={{ top: 8, right: 4 }}>
                <CartesianGrid vertical={false} stroke="#e6e5dd" />
                <XAxis dataKey="name" tickLine={false} tick={{ fontSize: 11 }} />
                <YAxis allowDecimals={false} width={30} tickLine={false} tick={{ fontSize: 12 }} />
                <Tooltip cursor={{ fill: '#e9eee8', pointerEvents: 'none' }} />
                <Bar dataKey="count" name="Books finished" fill="#2f5b4b" radius={[4, 4, 0, 0]} maxBarSize={32} isAnimationActive={false} />
                <MonthTargets counts={stats.booksReadByMonth} selectedMonth={selectedMonth} onSelectMonth={onSelectMonth} />
              </BarChart>
            </ResponsiveContainer>
          </div>
        </> : <p className="stats-empty">No books finished in {stats.year}. You can add finish dates from Reading History.</p>}
        {booksReadThisYear > 0 && <StatsBooks {...bookListProps} view="history" count={booksFinished} />}
        {month === undefined && stats.booksWithoutFinishDate > 0 && <p className="stats-note stats-count-note">All-time read entries without a finish date: {number.format(stats.booksWithoutFinishDate)}</p>}
      </section>
      <section className="stats-panel" aria-labelledby="genre-stats-heading">
        <h2 id="genre-stats-heading">Genres read in {periodLabel}</h2>
        <p className="stats-note">{stats.genresRead.length > genreLimit ? `Top ${genreLimit} genres. ` : ''}A finished book can count toward more than one genre.</p>
        {topGenres.length > 0 ? <>
          <div className="stats-chart">
            <ResponsiveContainer width="100%" height={Math.max(160, topGenres.length * 32 + 36)}>
              <BarChart layout="vertical" data={topGenres} title="Most common genres among finished books" margin={{ top: 8, right: 12 }}>
                <CartesianGrid horizontal={false} stroke="#e6e5dd" />
                <XAxis type="number" allowDecimals={false} tickLine={false} tick={{ fontSize: 12 }} />
                <YAxis type="category" dataKey="name" width={115} tickLine={false} tick={{ fontSize: 12 }}
                  tickFormatter={name => name.length > 15 ? `${name.slice(0, 14)}…` : name} />
                <Tooltip />
                <Bar dataKey="count" name="Books finished" fill="#a16037" radius={[0, 4, 4, 0]} maxBarSize={20} isAnimationActive={false} />
              </BarChart>
            </ResponsiveContainer>
          </div>
          <ChartCounts title="View all genre counts" entries={stats.genresRead} />
        </> : <p className="stats-empty">{booksFinished ? 'None of the books finished in this period have genre tags.' : `No books finished in ${periodLabel}.`}</p>}
        {stats.finishedBooksWithoutGenres > 0 && <p className="stats-note stats-count-note">Finished books without genre tags: {number.format(stats.finishedBooksWithoutGenres)}</p>}
      </section>
    </div>
  </>;
}

function MonthTargets({ counts, selectedMonth, onSelectMonth }: { counts: number[]; selectedMonth?: number; onSelectMonth: (month: number) => void }) {
  const plot = usePlotArea();
  if (!plot) return null;
  const columnWidth = plot.width / fullMonths.length;

  return <ZIndexLayer zIndex={DefaultZIndexes.bar + 1}>{fullMonths.map((label, index) => {
    const month = index + 1;
    return <rect key={month} className="stats-month-target" x={plot.x + index * columnWidth} y={plot.y}
      width={columnWidth} height={plot.height} role="button" tabIndex={0}
      aria-label={`Filter stats to ${label}`} aria-description={`${number.format(counts[index])} finished`} aria-pressed={month === selectedMonth}
      onClick={() => onSelectMonth(month)} onKeyDown={event => {
        if (event.key !== 'Enter' && event.key !== ' ') return;
        event.preventDefault();
        onSelectMonth(month);
      }} />;
  })}</ZIndexLayer>;
}

function ChartCounts({ title, entries }: { title: string; entries: { name: string; count: number }[] }) {
  return <details className="stats-counts"><summary>{title}</summary><dl>
    {entries.map(({ name, count }) => <div key={name}><dt>{name}</dt><dd>{number.format(count)}</dd></div>)}
  </dl></details>;
}
