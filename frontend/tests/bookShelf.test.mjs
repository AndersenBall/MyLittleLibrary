import assert from 'node:assert/strict';
import test from 'node:test';
import { columns, covered, place, starter } from '../src/book-shelf/shelf.ts';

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

test('both bookends reserve two contiguous slots and never wrap across rows', () => {
  for (const end of ['dawn', 'dusk']) {
    const shelf = place(empty(), add(end), columns - 2);
    assert.equal(covered(shelf, columns - 1), true);
    assert.equal(place(shelf, add(book), columns - 1), null);
    assert.equal(place(empty(), add(end), columns - 1), null);
    assert.equal(place(empty(), add(end), columns * 2 - 1), null);
    assert.equal(place(place(empty(), add(book), 2), add(end), 1), null);
    const moved = place(shelf, move(columns - 2), columns);
    assert.equal(moved[columns], end);
    assert.equal(covered(moved, columns - 1), false);
    assert.equal(covered(moved, columns + 1), true);
  }
});

test('unequal swaps fit both pieces or leave the original arrangement untouched', () => {
  const shelf = place(place(empty(), add(book), 2), add('dawn'), columns);
  assert.deepEqual(place(shelf, move(2), columns), place(place(empty(), add('dawn'), 2), add(book), columns));
  const blocked = place(shelf, add('candle'), 3);
  assert.equal(place(blocked, move(2), columns), null);
  assert.equal(place(blocked, move(columns), 2), null);
  assert.deepEqual(blocked.slice(2, 4), [book, 'candle']);
  assert.equal(blocked[columns], 'dawn');
});
