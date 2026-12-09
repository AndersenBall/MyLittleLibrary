export const names = {
  plant: 'Potted fern', candle: 'Amber candle', dawn: 'Sunrise bookend', dusk: 'Dusk bookend',
};
export type LibrarySpine = { workId: string; title: string; authors: string[] };
export type Piece = keyof typeof names | LibrarySpine;
export const label = (piece: Piece) => typeof piece === 'string' ? names[piece] : piece.title;
export const columns = 10;
export type Shelf = (Piece | null)[];
export const starter: Shelf = [
  'dawn', null, null, null, null, 'plant', null, null, null, null,
  'candle', null, null, 'dusk', null, null, null, null, null, null,
];
export function bookendSide(slots: Shelf, index: number, piece: 'dawn' | 'dusk') {
  const left = index % columns > 0 && typeof slots[index - 1] === 'object' && slots[index - 1] !== null;
  const right = index % columns < columns - 1 && typeof slots[index + 1] === 'object' && slots[index + 1] !== null;
  if (left && right) return 'both';
  if (left || right) return left ? 'left' : 'right';
  return piece === 'dawn' ? 'right' : 'left';
}

export type Selection = { from: 'tray'; piece: Piece } | { from: 'shelf'; index: number };
export function place(slots: Shelf, selection: Selection, to: number): Shelf | null {
  if (to < 0 || to >= slots.length) return null;
  const next = [...slots];
  const target = slots[to];
  const piece = selection.from === 'tray' ? selection.piece : slots[selection.index];
  if (!piece || (selection.from === 'tray' && target)) return null;
  if (selection.from === 'shelf') next[selection.index] = target;
  next[to] = piece;
  return next;
}
