import { test } from 'node:test';
import assert from 'node:assert/strict';
import { rank } from '../ranking.ts';

const day = 86_400_000;
const now = 1000 * day;
const ago = (query, days) => ({ query, time: now - days * day });
const server = ['wood stove', 'wood fire', 'wood smoke'];

test('without matching searches the server order is kept', () => {
  assert.deepEqual(rank(server, 'wood ', [], now), server);
  assert.deepEqual(rank(server, 'wood ', [ago('garden chair', 1), { name: 'Link', time: now }], now), server);
  assert.deepEqual(rank([], 'wood ', [ago('wood fire', 1)], now), []);
});

test('a repeated search comes first and newer searches outrank older ones', () => {
  assert.deepEqual(rank(server, 'wood ', [ago('Wood SMOKE', 3)], now), ['wood smoke', 'wood stove', 'wood fire']);
  assert.deepEqual(rank(server, 'wood s', [ago('wood smoke', 40), ago('wood fire', 2)], now),
    ['wood fire', 'wood smoke', 'wood stove']);
});

test('a search about something else does not promote a shared word', () =>
  assert.deepEqual(rank(server, 'wood ', [ago('camp fire', 1)], now), server));

test('words already typed are not evidence for any suggestion', () =>
  assert.deepEqual(rank(server, 'wood ', [ago('wood', 0)], now), server));

test('history never adds, removes or changes a suggestion', () => {
  const recent = [ago('wood blocked', 0), ago('wood fire', 1), ago('<b>wood</b>', 1)];
  assert.deepEqual(rank(server, 'wood ', recent, now).sort(), [...server].sort());
});

test('a device clock that moved backwards and accented words are handled', () => {
  assert.deepEqual(rank(['école privée', 'école primaire'], 'école ', [ago('École primaire', -5)], now),
    ['école primaire', 'école privée']);
});
