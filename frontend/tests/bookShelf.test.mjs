import assert from 'node:assert/strict';
import test from 'node:test';
import { bookendSide, columns, place, starter } from '../src/book-shelf/shelf.ts';

const empty = () => Array(columns * 2).fill(null);
const add = (piece) => ({ from: 'tray', piece });
const move = (index) => ({ from: 'shelf', index });
const book = { workId: 'works/1', title: 'The Orchard', authors: ['A. Reader'] };

test('the starter shelf contains decorations but no books', () => {
  assert.deepEqual(starter.filter(Boolean), ['dawn', 'plant', 'candle', 'dusk']);
});

test('a library spine takes one slot; adjacent books keep their identities when swapped', () => {
  const other = { ...book, workId: 'works/2' };
  const shelf = place(place(empty(), add(book), 0), add(other), 1);
  assert.deepEqual(place(shelf, move(0), 1).slice(0, 2), [other, book]);
  assert.deepEqual(shelf.slice(0, 2), [book, other]);
});

test('a bookend fits in one slot, including at the end of a row', () => {
  for (const end of ['dawn', 'dusk']) {
    const shelf = place(empty(), add(end), columns - 1);
    assert.equal(place(shelf, add(book), columns - 1), null);
    const adjacent = place(shelf, add(book), columns - 2);
    const swapped = place(adjacent, move(columns - 1), columns - 2);
    assert.deepEqual(swapped.slice(columns - 2, columns + 1), [end, book, null]);
  }
});

test('the flat edge follows books on the same row, including when flanked', () => {
  const left = place(empty(), add(book), 1);
  const right = place(empty(), add(book), 3);
  assert.equal(bookendSide(left, 2, 'dawn'), 'left');
  assert.equal(bookendSide(right, 2, 'dusk'), 'right');
  assert.equal(bookendSide(place(left, add(book), 3), 2, 'dusk'), 'both');
  assert.equal(bookendSide(place(empty(), add(book), columns), columns - 1, 'dusk'), 'left');
  assert.equal(bookendSide(place(empty(), add(book), columns - 1), columns, 'dawn'), 'right');
});
