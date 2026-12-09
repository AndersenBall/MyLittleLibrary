export const names = {
  fern: 'Fern Atlas', moon: 'Moon Tales', honey: 'Honey Days',
  plant: 'Potted fern', candle: 'Amber candle', dawn: 'Sunrise bookend', dusk: 'Dusk bookend',
};
export type LibrarySpine = { workId: string; title: string; authors: string[] };
export type Piece = keyof typeof names | LibrarySpine;
export const label = (piece: Piece) => typeof piece === 'string' ? names[piece] : piece.title;
export const width = (piece: Piece) => piece === 'dawn' || piece === 'dusk' ? 2 : 1;
export const columns = 10;
// Store each piece at its left edge. A wide piece owns the following slot too.
export type Shelf = (Piece | null)[];
export const starter: Shelf = [
  'dawn', null, 'fern', 'honey', 'moon', 'plant', null, null, null, null,
  'candle', 'honey', 'fern', 'dusk', null, null, null, null, null, null,
];
export const covered = (slots: Shelf, index: number) => index % columns !== 0 && slots[index - 1] != null && width(slots[index - 1]!) === 2;

function fits(slots: Shelf, index: number, piece: Piece) {
  const span = width(piece);
  return index >= 0 && index + span <= slots.length && index % columns + span <= columns
    && !covered(slots, index) && slots.slice(index, index + span).every(slot => slot === null);
}

export type Selection = { from: 'tray'; piece: Piece } | { from: 'shelf'; index: number };
// A swap is atomic: neither piece moves unless both footprints fit.
export function place(slots: Shelf, selection: Selection, to: number): Shelf | null {
  if (to < 0 || to >= slots.length) return null;
  const next = [...slots];
  const target = slots[to];
  const piece = selection.from === 'tray' ? selection.piece : slots[selection.index];
  if (!piece || covered(slots, to) || (selection.from === 'tray' && target)) return null;
  if (selection.from === 'shelf') next[selection.index] = null;
  next[to] = null;
  if (!fits(next, to, piece)) return null;
  next[to] = piece;
  if (selection.from === 'shelf' && selection.index !== to && target) {
    if (!fits(next, selection.index, target)) return null;
    next[selection.index] = target;
  }
  return next;
}
