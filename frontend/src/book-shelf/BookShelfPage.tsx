import { useState } from 'react';
import PieceArt, { pieces, type Piece } from './PieceArt';
import './bookShelf.css';

const tray = { Books: ['fern', 'moon', 'honey'], Ornaments: ['plant', 'candle'], Bookends: ['dawn', 'dusk'] } as const;
const starter: (Piece | null)[] = ['dawn', 'fern', 'honey', null, 'plant', null, 'candle', null, null, 'moon', 'dusk', null];
const columns = 6;
const spotName = (index: number) => `${index < columns ? 'Upper' : 'Lower'} shelf, spot ${index % columns + 1}`;
type Selection = { from: 'tray'; piece: Piece } | { from: 'shelf'; index: number };

export default function BookShelfPage() {
  const [slots, setSlots] = useState(starter);
  const [selection, select] = useState<Selection | null>(null);
  const [message, setMessage] = useState('Choose a piece from the tray, or pick up one on the shelf.');
  const full = !slots.includes(null);

  function chooseSpot(index: number) {
    const occupant = slots[index];
    if (!selection) {
      if (occupant) select({ from: 'shelf', index });
      return;
    }
    const next = [...slots];
    if (selection.from === 'tray') {
      if (occupant) return;
      next[index] = selection.piece;
      setMessage(`${pieces[selection.piece]} placed on the ${spotName(index).toLowerCase()}.`);
    } else {
      const from = selection.index;
      [next[from], next[index]] = [next[index], next[from]];
      setMessage(from === index ? 'Piece set back down.' : `${occupant ? 'Swapped pieces' : 'Moved piece'} at the ${spotName(index).toLowerCase()}.`);
    }
    setSlots(next);
    select(null);
  }

  function removePiece() {
    if (selection?.from !== 'shelf') return;
    setSlots(slots.map((piece, i) => i === selection.index ? null : piece));
    setMessage('Piece returned to the tray.');
    select(null);
  }

  return <section className="page shelf-page">
    <header className="shelf-heading"><p className="eyebrow">The reading nook</p><h1>Book Shelf</h1><p className="lede">Tuck a story beside a fern, or bookend a row of favorites. This little corner is yours to arrange.</p></header>
    <div className="shelf-workshop">
      <section className="shelf-scene" aria-label="Your bookcase">
        <div className="shelf-cabinet">
          {[0, 1].map(row => <div key={row} className="shelf-row" role="group" aria-label={row === 0 ? 'Upper shelf' : 'Lower shelf'}>
            {slots.slice(row * columns, (row + 1) * columns).map((piece, col) => {
              const index = row * columns + col;
              const picked = selection?.from === 'shelf' && selection.index === index;
              return <button key={col} className="shelf-spot" type="button" aria-label={`${spotName(index)}: ${piece ? pieces[piece] : 'empty'}`} aria-pressed={picked}
                disabled={selection?.from === 'tray' ? !!piece : !selection && !piece} onClick={() => chooseSpot(index)}>
                {piece ? <PieceArt piece={piece} /> : <span className="shelf-open" aria-hidden="true">{selection ? '+' : '·'}</span>}
              </button>;
            })}
          </div>)}
        </div>
        <div className="shelf-instructions"><p role="status">{selection?.from === 'tray' ? `Place ${pieces[selection.piece]} in an empty spot.` : selection?.from === 'shelf' ? `Holding ${pieces[slots[selection.index]!]}. Choose another spot to move or swap.` : message}</p>
          {selection && <div className="shelf-actions">{selection.from === 'shelf' && <button className="button button-secondary" onClick={removePiece}>Return to tray</button>}<button className="button button-secondary" onClick={() => { select(null); setMessage('Nothing moved.'); }}>Cancel</button></div>}
        </div>
      </section>
      <aside className="shelf-tray" aria-label="Decorating tray"><p className="eyebrow">The collection</p><h2>Decorating tray</h2><p>{full ? 'Shelf full. Move a piece or return one to the tray to make room.' : 'Pick a piece, then choose its spot.'}</p>
        {Object.entries(tray).map(([group, items]) => <fieldset key={group}><legend>{group}</legend><div className="shelf-choices">{items.map(piece => <button key={piece} type="button" disabled={full} aria-pressed={selection?.from === 'tray' && selection.piece === piece} onClick={() => select({ from: 'tray', piece })}><PieceArt piece={piece} /><span>{pieces[piece]}</span></button>)}</div></fieldset>)}
      </aside>
    </div>
    <p className="shelf-note">Just for play · Leaving this page or refreshing resets the shelf. Your library stays unchanged.</p>
  </section>;
}
