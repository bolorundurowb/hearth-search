// Measures on-device ranking with the people saved by the --recency benchmark. Pass the path of that file.
import { readFileSync } from 'node:fs';
import { rank } from '../ranking.ts';

const { now, people } = JSON.parse(readFileSync(process.argv[2], 'utf8'));
const habitual = (_, i) => i % 2 === 0;
const groups = {
  'New user': people.map(person => ({ ...person, recent: [] })),
  'Returning user, repeated habit': people.filter(habitual),
  'Returning user, new search': people.filter((_, i) => !habitual(_, i)),
};
console.log(`${people.length} simulated searches; Node.js ${process.version}`);
console.log('Group | order | first | top three | mean reciprocal rank | suggested at all');
for (const [name, group] of Object.entries(groups)) {
  for (const personal of [false, true]) {
    const positions = group.map(({ typed, intended, recent, suggestions }) =>
      (personal ? rank(suggestions, typed, recent, now) : suggestions).indexOf(intended));
    const share = (test) => (positions.filter(test).length / positions.length * 100).toFixed(1) + '%';
    const reciprocal = positions.reduce((sum, at) => sum + (at < 0 ? 0 : 1 / (at + 1)), 0) / positions.length;
    console.log(`${name} | ${personal ? 'on-device' : 'server'} | ${share(at => at === 0)} | ` +
      `${share(at => at >= 0 && at < 3)} | ${reciprocal.toFixed(3)} | ${share(at => at >= 0)}`);
  }
}

for (const [name, group] of Object.entries(groups)) {
  const times = [];
  for (let round = 0; round < 5; round++) {
    for (const { typed, recent, suggestions } of group) {
      const started = performance.now();
      rank(suggestions, typed, recent, now);
      if (round) times.push(performance.now() - started);
    }
  }
  times.sort((a, b) => a - b);
  console.log(`${name}: p50/p95 ${times[times.length >> 1].toFixed(4)}/${times[Math.floor(times.length * .95)].toFixed(4)} ms`);
}
