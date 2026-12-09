import { useState } from 'react';
import type { LibraryApi } from '../api/api';
import LibraryBookPicker from './LibraryBookPicker';
import PieceArt from './PieceArt';
import { columns, covered, label, place, starter, width, type Piece, type Selection } from './shelf';
import './bookShelf.css';

const tray = { Ornaments: ['plant', 'candle'], Bookends: ['dawn', 'dusk'] } as const;
const spotName = (index: number) => `${index < columns ? 'Upper' : 'Lower'} shelf, spot ${index % columns + 1}`;

export default function BookShelfPage({ api }: { api: Pick<LibraryApi, 'listBooks'> }) {
  const [slots, setSlots] = useState(starter);
  const [selection, select] = useState<Selection | null>(null);
  const [message, setMessage] = useState('Choose a piece from the tray, or pick up one on the shelf.');
  const holding = selection?.from === 'tray' ? selection.piece : selection && slots[selection.index];
  const hasRoom = (piece: Piece) => slots.some((_, index) => place(slots, { from: 'tray', piece }, index) !== null);
  const full = !slots.some((piece, index) => !piece && !covered(slots, index));

  function chooseSpot(index: number) {
    if (!selection) {
      if (slots[index]) select({ from: 'shelf', index });
      return;
    }
    const next = place(slots, selection, index);
    if (!next) return;
    setSlots(next);
    setMessage(`${label(next[index]!)} placed on the ${spotName(index).toLowerCase()}.`);
    select(null);
  }

  function removePiece() {
    if (selection?.from !== 'shelf') return;
    setSlots(slots.map((piece, i) => i === selection.index ? null : piece));
    setMessage('Piece removed from the shelf.');
    select(null);
  }

  return <section className="page shelf-page">
    <header className="shelf-heading"><p className="eyebrow">The reading nook</p><h1>Book Shelf</h1><p className="lede">Tuck a story beside a fern, or bookend a row of favorites. This little corner is yours to arrange.</p></header>
    <div className="shelf-workshop">
      <section className="shelf-scene" aria-label="Your bookcase">
        <div className="shelf-cabinet">
          {[0, 1].map(row => <div key={row} className="shelf-row" role="group" aria-label={row === 0 ? 'Upper shelf' : 'Lower shelf'} style={{ gridTemplateColumns: `repeat(${columns}, minmax(0, 1fr))` }}>
            {slots.slice(row * columns, (row + 1) * columns).map((piece, col) => {
              const index = row * columns + col;
              if (covered(slots, index)) return null;
              const span = piece ? width(piece) : 1;
              const description = piece ? `${label(piece)}${typeof piece !== 'string' && piece.authors.length ? ` by ${piece.authors.join(', ')}` : ''}${span > 1 ? ' (2 slots)' : ''}` : 'empty';
              return <button key={col} className="shelf-spot" type="button" title={description} aria-label={`${spotName(index)}: ${description}`} style={{ gridColumn: `span ${span}` }}
                aria-pressed={selection?.from === 'shelf' && selection.index === index}
                disabled={selection ? !place(slots, selection, index) : !piece} onClick={() => chooseSpot(index)}>
                {piece ? <PieceArt piece={piece} /> : <span className="shelf-open" aria-hidden="true">{selection ? '+' : '·'}</span>}
              </button>;
            })}
          </div>)}
        </div>
        <div className="shelf-instructions"><p role="status">{holding ? selection?.from === 'tray' ? `Place ${label(holding)} ${width(holding) === 2 ? 'in two adjacent empty spots' : 'in an empty spot'}.` : `Holding ${label(holding)}. Choose another spot to move or swap.` : message}</p>
          {selection && <div className="shelf-actions">{selection.from === 'shelf' && <button className="button button-secondary" onClick={removePiece}>Remove from shelf</button>}<button className="button button-secondary" onClick={() => { select(null); setMessage('Nothing moved.'); }}>Cancel</button></div>}
        </div>
      </section>
      <aside className="shelf-tray" aria-label="Decorating tray"><p className="eyebrow">The collection</p><h2>Decorating tray</h2><p>{full ? 'Shelf full. Remove a piece to make room.' : 'Pick a piece, then choose its spot.'}</p>
        <LibraryBookPicker api={api} disabled={full} selectedId={selection?.from === 'tray' && typeof selection.piece !== 'string' ? selection.piece.workId : undefined} onPick={piece => select({ from: 'tray', piece })} />
        {Object.entries(tray).map(([group, items]) => <fieldset key={group}><legend>{group}{group === 'Bookends' && ' · 2 slots each'}</legend><div className="shelf-choices">{items.map(piece => <button key={piece} type="button" disabled={!hasRoom(piece)} aria-pressed={selection?.from === 'tray' && selection.piece === piece} onClick={() => select({ from: 'tray', piece })}><PieceArt piece={piece} /><span>{label(piece)}</span></button>)}</div></fieldset>)}
      </aside>
    </div>
    <p className="shelf-note">Just for play · Leaving this page or refreshing resets the shelf. Your library stays unchanged.</p>
  </section>;
}
