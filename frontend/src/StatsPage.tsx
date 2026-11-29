import { useEffect, useState } from 'react';
import { Bar, BarChart, CartesianGrid, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts';
import type { LibraryApi } from './api';

const monthFormat = new Intl.DateTimeFormat(undefined, { month: 'short', timeZone: 'UTC' });
const months = Array.from({ length: 12 }, (_, index) => monthFormat.format(new Date(Date.UTC(2000, index, 1))));
const number = new Intl.NumberFormat();
const genreLimit = 8;
type Stats = Awaited<ReturnType<LibraryApi['getStats']>>;

export default function StatsPage({ api }: { api: LibraryApi }) {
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

  return <section className="page stats-page">
    <div className="page-heading compact"><div><p className="eyebrow">Your reading life</p><h1>Stats</h1><p className="lede">See what you’ve read this year and what’s on your shelf.</p></div></div>
    {failed ? <div className="status-panel error" role="alert"><strong>We couldn’t load your stats.</strong><button className="button button-secondary" type="button" onClick={() => { setFailed(false); setAttempt(value => value + 1); }}>Retry</button></div>
      : stats ? <StatsSummary stats={stats} /> : <div className="status-panel" role="status"><span className="spinner" />Loading your stats…</div>}
  </section>;
}

function StatsSummary({ stats }: { stats: Stats }) {
  const monthly = stats.booksReadByMonth.map((count, index) => ({ name: months[index], count }));
  const topGenres = stats.genres.slice(0, genreLimit);
  return <>
    <dl className="stats-totals">
      <div><dt>Books finished in {stats.year}</dt><dd>{number.format(stats.booksRead)}</dd></div>
      <div><dt>Pages read in {stats.year}</dt><dd>{number.format(stats.pagesRead)}<small className="stats-note">From finished books with a known page count</small></dd></div>
      <div><dt>Books on your shelf</dt><dd>{number.format(stats.libraryBooks)}</dd></div>
    </dl>
    <div className="stats-charts">
      <section className="stats-panel" aria-labelledby="reading-stats-heading">
        <h2 id="reading-stats-heading">Reading by month</h2>
        <p className="stats-note">Books finished each month in {stats.year}, based on the finish dates you’ve entered.</p>
        {stats.booksRead > 0 ? <>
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
        </> : <p className="stats-empty">No books with a finish date this year yet. You can add one from Read Books.</p>}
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
