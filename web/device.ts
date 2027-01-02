import { signal } from '@angular/core';

export const kinds = ['web', 'images', 'videos'] as const;
export type Kind = typeof kinds[number];
export type Filters = Partial<Record<'domain' | 'language' | 'from' | 'to', string>>;
export interface Entry {
  name: string;
  url?: string;
  query?: string;
  kind: Kind;
  filters: Filters;
  time: number;
}
export interface Preference { mode: string; engine: string }

export function webUrl(value: unknown): URL | undefined {
  if (typeof value !== 'string' || value.length > 2048) return;
  try {
    const url = new URL(value);
    if (['https:', 'http:'].includes(url.protocol) && !url.username && !url.password) return url;
  } catch {}
}

export function filtersOf(raw: Filters): Filters {
  const filters: Filters = {};
  for (const key of ['domain', 'language', 'from', 'to'] as const) {
    const value = raw?.[key];
    if (typeof value === 'string' && value.trim()) filters[key] = value.trim();
  }
  return filters;
}

export class Device {
  unavailable = signal(false);
  history = this.read('remember') === true;
  // Recorded searches order suggestions only after a separate choice.
  personal = this.history && this.read('personal') === true;
  shortcuts = this.read('keys') !== false;
  saved = this.entries('saved', 100);
  recent = this.entries('recent', 20);
  defaults: Partial<Record<Kind, Preference>> = {};

  constructor() {
    const defaults = this.read('defaults');
    for (const kind of kinds) {
      const pref = defaults?.[kind];
      if (['live', 'blended'].includes(pref?.mode) && typeof pref.engine === 'string')
        this.defaults[kind] = { mode: pref.mode, engine: pref.engine };
    }
  }

  private read(key: string) {
    try { return JSON.parse(localStorage.getItem('hearth.' + key) || 'null'); }
    catch { this.unavailable.set(true); return null; }
  }

  write(key: string, value: unknown) {
    try { localStorage.setItem('hearth.' + key, JSON.stringify(value)); }
    catch { this.unavailable.set(true); }
  }

  record(on: boolean) {
    this.write('remember', this.history = on);
    if (!on) this.write('personal', this.personal = false);
  }

  private entries(key: string, limit: number): Entry[] {
    const raw = this.read(key);
    if (!Array.isArray(raw)) return [];
    return raw.slice(0, limit).filter(e => e && typeof e.name === 'string' && kinds.includes(e.kind)
      && Number.isFinite(new Date(e.time).valueOf()) && (e.url !== undefined ? !!webUrl(e.url) :
        typeof e.query === 'string' && !!e.query.trim()))
      .map(e => ({ ...e, filters: filtersOf(e.filters) }));
  }

  add(entry: Entry, list: 'saved' | 'recent') {
    const items = this[list];
    const index = items.findIndex(e => entry.url ? entry.url === e.url :
      e.query === entry.query && e.kind === entry.kind && JSON.stringify(e.filters) === JSON.stringify(entry.filters));
    if (index >= 0 && list === 'saved') return 'Already saved';
    if (index >= 0) items.splice(index, 1);
    if (list === 'saved' && items.length >= 100) return 'Saved list full. Remove an item first.';
    items.unshift(entry);
    if (list === 'recent') items.splice(20);
    this.write(list, items);
    return 'Saved';
  }

  remove(list: 'saved' | 'recent', index?: number) {
    if (index === undefined) this[list] = [];
    else this[list].splice(index, 1);
    this.write(list, this[list]);
  }
}
