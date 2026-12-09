import assert from 'node:assert/strict';
import test from 'node:test';
import { columns, dusk, orientBookends, place, shelfFromLayout, shelfSaveRequest, starter, sunrise } from '../src/book-shelf/shelf.ts';

const empty = () => Array(columns * 2).fill(null);
const add = (piece) => ({ from: 'tray', piece });
const move = (index) => ({ from: 'shelf', index });
const book = { workId: 'works/1', title: 'The Orchard', authors: ['A. Reader'], color: 'fern' };

test('the starter shelf contains decorations but no books', () => {
  assert.equal(starter.length, columns * 2);
  assert.deepEqual(starter.filter(Boolean), [sunrise, 'plant', 'candle', dusk]);
});

test('a library spine takes one slot; adjacent books keep their identities when swapped', () => {
  const other = { ...book, color: 'moon' };
  const shelf = place(place(empty(), add(book), 0), add(other), 1);
  assert.deepEqual(place(shelf, move(0), 1).slice(0, 2), [other, book]);
  assert.deepEqual(shelf.slice(0, 2), [book, other]);
});

test('a bookend fits in one slot, including at the end of a row', () => {
  for (const end of [sunrise, dusk]) {
    const shelf = place(empty(), add(end), columns - 1);
    assert.equal(place(shelf, add(book), columns - 1), null);
    const adjacent = place(shelf, add(book), columns - 2);
    const swapped = place(adjacent, move(columns - 1), columns - 2);
    assert.deepEqual(swapped.slice(columns - 2, columns + 1), [{ ...end, side: 'right' }, book, null]);
  }
});

test('a flanked bookend remembers whichever side it faced before the second book', () => {
  for (const [end, first, second, side, opposite] of [[sunrise, 1, 3, 'left', 'right'], [dusk, 3, 1, 'right', 'left']]) {
    const single = place(place(empty(), add(end), 2), add(book), first);
    assert.equal(single[2].side, side);
    const flanked = place(single, add(book), second);
    assert.equal(flanked[2].side, side);
    const removed = orientBookends(flanked.map((piece, index) => index === first ? null : piece));
    assert.equal(removed[2].side, opposite);
    assert.equal(place(removed, add(book), first)[2].side, opposite);
  }
});

test('bookends ignore books on the next and previous rows', () => {
  assert.equal(place(place(empty(), add(dusk), columns - 1), add(book), columns)[columns - 1].side, 'left');
  assert.equal(place(place(empty(), add(sunrise), columns), add(book), columns - 1)[columns].side, 'right');
});

test('a saved shelf restores sparse positions, colors and the bookend’s remembered side', () => {
  const slots = empty();
  slots[1] = book;
  slots[2] = { ...sunrise, side: 'left' };
  slots[3] = { ...book, color: 'parchment' };
  slots[columns * 2 - 1] = 'mushroom';
  const { placements } = shelfSaveRequest(slots);
  assert.deepEqual(placements, [
    { slot: 1, kind: 'book', workId: book.workId, color: 'fern' },
    { slot: 2, kind: 'dawn', side: 'left' },
    { slot: 3, kind: 'book', workId: book.workId, color: 'parchment' },
    { slot: 27, kind: 'mushroom' },
  ]);
  assert.deepEqual(shelfFromLayout({ saved: true, placements: placements.map(piece => piece.kind === 'book'
    ? { ...piece, title: book.title, authors: book.authors } : piece) }), slots);
  assert.deepEqual(shelfFromLayout({ saved: true, placements: [] }), empty());
  assert.deepEqual(shelfFromLayout({ saved: false, placements: [] }), starter);
});
