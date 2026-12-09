import type { BookShelfLayout, SaveBookShelfRequest } from '../api/api';

export const names = {
  plant: 'Potted fern', candle: 'Amber candle', dawn: 'Sunrise bookend', dusk: 'Dusk bookend',
  cat: 'Ceramic cat', mushroom: 'Tiny mushroom',
};
export type LibrarySpine = { workId: string; title: string; authors: string[] };
export const spineColors = [
  'fern', 'moon', 'honey', 'navy', 'teal', 'burgundy', 'plum', 'ochre', 'olive', 'walnut',
  'cranberry', 'indigo', 'charcoal', 'copper', 'sage', 'dusty-rose', 'lavender', 'sky', 'marigold', 'parchment',
] as const;
type Book = LibrarySpine & { color: (typeof spineColors)[number] };
export type Bookend = { kind: 'dawn' | 'dusk'; side: 'left' | 'right' };
export type Piece = Exclude<keyof typeof names, Bookend['kind']> | Book | Bookend;
export const isBook = (piece: Piece | null): piece is Book => typeof piece === 'object' && piece !== null && 'workId' in piece;
export const label = (piece: Piece) => typeof piece === 'string' ? names[piece] : isBook(piece) ? piece.title : names[piece.kind];
export const sunrise: Bookend = { kind: 'dawn', side: 'right' };
export const dusk: Bookend = { kind: 'dusk', side: 'left' };
export const columns = 14;
export type Shelf = (Piece | null)[];
export const starter: Shelf = [
  sunrise, null, null, null, null, null, null, 'plant', null, null, null, null, null, null,
  'candle', null, null, null, dusk, null, null, null, null, null, null, null, null, null,
];

export function shelfFromLayout(layout: BookShelfLayout): Shelf {
  if (!layout.saved) return starter;
  const slots: Shelf = Array(columns * 2).fill(null);
  for (const { slot, kind, workId, title, authors, color, side } of layout.placements) {
    if (!Number.isInteger(slot) || slot < 0 || slot >= slots.length || slots[slot]) throw new Error('Invalid shelf slot.');
    if (kind === 'book' && workId) {
      const binding = spineColors.find(value => value === color);
      if (!binding) throw new Error('Unknown spine color.');
      slots[slot] = { workId, title: title ?? 'Unavailable book', authors: authors ?? [], color: binding };
    } else if ((kind === 'dawn' || kind === 'dusk') && (side === 'left' || side === 'right')) {
      slots[slot] = { kind, side };
    } else if (kind === 'plant' || kind === 'candle' || kind === 'cat' || kind === 'mushroom') {
      slots[slot] = kind;
    } else throw new Error('Unknown shelf piece.');
  }
  return slots;
}

export function shelfSaveRequest(slots: Shelf): SaveBookShelfRequest {
  const placements: SaveBookShelfRequest['placements'] = [];
  slots.forEach((piece, slot) => {
    if (!piece) return;
    if (typeof piece === 'string') placements.push({ slot, kind: piece });
    else if (isBook(piece)) placements.push({ slot, kind: 'book', workId: piece.workId, color: piece.color });
    else placements.push({ slot, kind: piece.kind, side: piece.side });
  });
  return { placements };
}

function orientBookend(slots: Shelf, index: number, piece: Bookend): Bookend {
  const left = index % columns > 0 && isBook(slots[index - 1]);
  const right = index % columns < columns - 1 && isBook(slots[index + 1]);
  // Only an unambiguous neighbor changes the remembered side.
  if (left === right) return piece;
  return { ...piece, side: left ? 'left' : 'right' };
}

export const orientBookends = (slots: Shelf): Shelf => slots.map((piece, index) =>
  piece && typeof piece !== 'string' && !isBook(piece) ? orientBookend(slots, index, piece) : piece);

export type Selection = { from: 'tray'; piece: Piece } | { from: 'shelf'; index: number };
export function place(slots: Shelf, selection: Selection, to: number): Shelf | null {
  if (to < 0 || to >= slots.length) return null;
  const next = [...slots];
  const target = slots[to];
  const piece = selection.from === 'tray' ? selection.piece : slots[selection.index];
  if (!piece || (selection.from === 'tray' && target)) return null;
  if (selection.from === 'shelf') next[selection.index] = target;
  next[to] = piece;
  return orientBookends(next);
}
