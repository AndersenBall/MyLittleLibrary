import assert from 'node:assert/strict';
import test from 'node:test';
import { countFinishedInPastYear } from '../src/app/readingTotals.ts';

test('counts finish dates from the same date last year through today, inclusive', () => {
  const now = new Date('2026-03-01T01:00:00Z');
  assert.equal(countFinishedInPastYear([{ endDate: '2025-03-01' }, { endDate: '2025-12-31' }, { endDate: '2026-03-01' }], now), 3);
  assert.equal(countFinishedInPastYear([
    { endDate: '2025-02-28' }, { endDate: '2026-03-02' }, { startDate: '2026-02-28', endDate: null }, {},
  ], now), 0);
  assert.equal(countFinishedInPastYear([], now), 0);
});

test('uses February 28 as the prior-year cutoff on February 29', () => {
  const now = new Date('2024-02-29T23:00:00Z');
  assert.equal(countFinishedInPastYear([{ endDate: '2023-02-28' }], now), 1);
  assert.equal(countFinishedInPastYear([{ endDate: '2023-02-27' }], now), 0);
});
