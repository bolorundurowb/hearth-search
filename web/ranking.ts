// Orders suggestions by the searches recorded in this browser. Nothing here reads storage or contacts the server.
const day = 86_400_000;
const halfLifeDays = 30;

const words = (text: string) => text.toLowerCase().match(/[\p{L}\p{N}]+/gu) ?? [];

/**
 * Moves suggestions that resemble recent searches to the front and keeps the given order for the rest.
 * It never adds text, so every suggestion has passed the server's SafeSearch and deleted-page checks.
 */
export function rank(
  suggestions: string[],
  typed: string,
  recent: readonly { query?: string; time: number }[],
  now = Date.now(),
): string[] {
  const complete = new Set(words(typed.replace(/[\p{L}\p{N}]+$/u, '')));
  const searches = recent.map(entry => ({
    words: new Set(words(entry.query ?? '')),
    weight: 2 ** (-Math.max(0, now - entry.time) / day / halfLifeDays),
    // A search about something else would promote any suggestion that shares a common word with it.
  })).filter(search => [...complete].every(word => search.words.has(word)));
  const score = (suggestion: string) => {
    const all = words(suggestion);
    const added = all.filter(word => !complete.has(word));
    return Math.max(0, ...searches
      // The words already typed are in every suggestion, so they say nothing about which one is meant.
      .filter(search => added.some(word => search.words.has(word)))
      .map(search => search.weight * all.filter(word => search.words.has(word)).length / all.length));
  };
  return suggestions.map(text => ({ text, score: score(text) }))
    .sort((a, b) => b.score - a.score).map(item => item.text);
}
