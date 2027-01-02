import { Component, inject, signal, HostListener, ElementRef, viewChild } from '@angular/core';
import { bootstrapApplication } from '@angular/platform-browser';
import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import {
  ActivatedRoute,
  Router,
  RouterLink,
  RouterOutlet,
  provideRouter,
  withHashLocation,
} from '@angular/router';
import { FormControl, ReactiveFormsModule } from '@angular/forms';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { catchError, of, switchMap, timer, Subject, takeUntil, startWith } from 'rxjs';
import { authenticate, expired, session, Session } from './session';
import { Landscape } from './landscape';

import { FormsModule } from '@angular/forms';
import { distinctUntilChanged, tap } from 'rxjs';
import { Device, Entry, Filters, filtersOf, Kind, kinds, webUrl } from './device';
import { rank } from './ranking';
import { date, locale, number, setLocale, t } from './locale';
interface Engine {
  name: string;
  web: boolean;
  images?: boolean;
  videos?: boolean;
  revision?: string;
}
interface Settings {
  source: string;
  administration: boolean;
  engines: Engine[];
  gateway: string;
  maximumQueryLength: number;
  defaultSafeSearch?: boolean;
  clickMetrics: boolean;
  searchAnalytics: boolean;
}
interface Hit {
  title: string;
  url: string;
  displayUrl: string;
  source: string;
  snippet: string;
  pageUrl: string;
  src: string;
  alt: string;
  thumbnail: string;
  duration: number;
  width?: number;
  height?: number;
}
interface Results {
  results: Hit[];
  total: number;
  totalIsCapped: boolean;
  hasMore: boolean;
  tookMs: number;
  didYouMean?: string;
}

@Component({
  selector: 'hearth-search',
  imports: [RouterLink, ReactiveFormsModule, FormsModule, Landscape],
  templateUrl: './search.html',
  host: { '[class.results]': '!!term()' },
})
class Search {
  readonly session = session;
  private stopSuggestions = new Subject<void>();
  private retry = new Subject<void>();
  private http = inject(HttpClient);
  private router = inject(Router);
  readonly config = signal<Settings | null>(null);
  readonly term = signal('');
  readonly loading = signal(false);
  readonly error = signal('');
  readonly fallback = signal(false);
  readonly results = signal<Results | null>(null);
  readonly emptyIndex = signal(false);
  readonly suggestions = signal<string[]>([]);
  readonly input = viewChild.required<ElementRef<HTMLInputElement>>('field');
  readonly query = new FormControl('', { nonNullable: true });
  readonly safe = new FormControl(true, { nonNullable: true });
  readonly types = kinds;
  readonly device = new Device();
  readonly t = t;
  readonly date = date;
  readonly number = number;
  readonly locale = locale;
  readonly lists = ['saved', 'recent'] as const;
  preferences = signal(false);
  message = signal('');
  filters: Filters = {};
  draft: Filters = {};
  filterError = '';
  consent = '';
  private consentRevision = '';
  readonly permission = viewChild<ElementRef<HTMLDialogElement>>('permission');
  pending?: { q: string; page: number; engine: string; previous: Kind };
  galleryIndex = 0;
  touchStart = 0;
  playing = false;
  videoError = false;
  reportUrl = '';
  category = 'irrelevant';
  comment = '';
  sending = signal(false);
  reportState = signal('');
  readonly status = signal('Checking index…');
  readonly theme = new FormControl('system', { nonNullable: true });
  kind: Kind = 'web';
  page = 1;
  active = -1;
  mode = 'local';
  engine = '';
  preview?: Hit;
  thumbnails = false;

  constructor() {
    let storedSafe: string | null = null;
    try {
      storedSafe = localStorage.getItem('safe');
      if (storedSafe === 'on' || storedSafe === 'off') this.safe.setValue(storedSafe === 'on');
      this.theme.setValue(localStorage.getItem('theme') || 'system');
    } catch { this.device.unavailable.set(true); }
    this.applyTheme();
    this.theme.valueChanges.pipe(takeUntilDestroyed()).subscribe(() => this.applyTheme());
    this.safe.valueChanges.pipe(takeUntilDestroyed()).subscribe((safe) => {
      try {
        localStorage.setItem('safe', safe ? 'on' : 'off');
      } catch { this.device.unavailable.set(true); }
      this.dismiss();
      if (this.term()) {
        if (this.consent !== this.engine) this.selectMode('local');
        this.search(this.term());
      }
    });
    this.http.get<Settings>('/api/settings').subscribe({
      next: (config) => {
        this.config.set(config);
        if (storedSafe !== 'on' && storedSafe !== 'off' && config.defaultSafeSearch !== undefined) {
          this.safe.setValue(config.defaultSafeSearch, { emitEvent: false });
        }
        if (!this.term()) this.usePreference();
      },
      error: () => this.status.set('Service unavailable'),
    });
    this.http.get<{ rebuilding: boolean; pending: number }>('/api/index/status').subscribe({
      next: (s) =>
        this.status.set(
          s.rebuilding ? 'Index rebuilding' : s.pending ? 'Updating index' : 'Local index ready',
        ),
      error: () => this.status.set('Status unavailable'),
    });

    this.query.valueChanges
      .pipe(
        switchMap((q) => {
          this.active = -1;
          this.suggestions.set([]);
          if (q.trim().length < 2) return of([]);
          return timer(180).pipe(
            switchMap(() =>
              this.http.get<string[]>('/api/autocomplete', { params: { q, safeSearch: this.safe.value } }),
            ),
            takeUntil(this.stopSuggestions),
            catchError(() => of([])),
          );
        }),
        takeUntilDestroyed(),
      )
      .subscribe((items) => {
        if (document.activeElement !== this.input().nativeElement) return;
        this.suggestions.set(this.device.personal ? rank(items, this.query.value, this.device.recent) : items);
      });

    inject(ActivatedRoute)
      .queryParamMap.pipe(
        tap(params => this.preferences.set(params.get('view') === 'preferences')),
        distinctUntilChanged((a, b) => ['q', 'type', 'page', 'mode', 'engine', 'safe', 'domain', 'language', 'from', 'to']
          .every(key => a.get(key) === b.get(key))),
        switchMap((params) =>
          this.retry.pipe(
            startWith(undefined),
            switchMap(() => {
              const q = params.get('q')?.trim() || '';
              this.kind = this.types.find((k) => k === params.get('type')) || 'web';
              this.page = Number(params.get('page')) || 1;
              this.filters = filtersOf(Object.fromEntries(['domain', 'language', 'from', 'to'].map(k => [k, params.get(k)])));
              this.message.set('');
              // A shared URL must never grant forwarding consent.
              this.mode =
                !this.filtered() && this.consent === this.engine && this.mode !== 'local' &&
                params.get('engine') === this.engine &&
                this.engine &&
                this.available().some((e) => e.name === this.engine) &&
                ['live', 'blended'].includes(params.get('mode') || '')
                  ? params.get('mode')!
                  : 'local';
              this.query.setValue(q, { emitEvent: false });
              this.term.set(q);
              this.pending = undefined;
              this.permission()?.nativeElement.close();
              this.preview = undefined;
              document.querySelector<HTMLDialogElement>('dialog.gallery[open]')?.close();
              this.results.set(null);
              this.emptyIndex.set(false);
              this.error.set('');
              this.loading.set(!!q);
              this.fallback.set(false);
              this.dismiss();
              if (!q) {
                this.usePreference();
                return of(null);
              }
              if (this.device.history && this.page === 1) this.device.add(this.entry(), 'recent');
              const headers: Record<string, string> = {};
              if (this.mode !== 'local') {
                headers['X-Hearth-Forward'] = this.engine;
                if (this.consentRevision) headers['X-Hearth-Provider-Revision'] = this.consentRevision;
              }
              return this.http
                .get<Results>('/api/search', {
                  observe: 'response',
                  headers,
                  params: {
                    ...this.filters,
                    q,
                    type: this.kind,
                    page: this.page,
                    mode: this.mode,
                    safeSearch: this.safe.value,
                  },
                })
                .pipe(
                  catchError((err) => {
                    if (err.status === 403 && this.mode !== 'local') {
                      this.selectMode('local');
                      this.consent = '';
                      this.http.get<Settings>('/api/settings').subscribe({
                        next: config => this.config.set(config),
                        error: () => this.config.set(null),
                      });
                      this.search(q, this.page);
                      return of(null);
                    }
                    this.error.set(
                      err.status === 400
                        ? 'Check your query and page number.'
                        : 'Search unavailable. Please try again.',
                    );
                    return of(null);
                  }),
                );
            }),
          ),
        ),
        takeUntilDestroyed(),
      )
      .subscribe((response) => {
        this.loading.set(false);
        this.results.set(response?.body || null);
        this.fallback.set(response?.headers.has('X-Hearth-Fallback') || false);
        if (response?.body?.results.length === 0 && this.mode === 'local') this.checkEmptyIndex();
      });
  }

  // The checkpoint stays at zero until the first page has been indexed.
  private checkEmptyIndex() {
    this.http.get<{ checkpoint: number; pending: number }>('/api/index/status').subscribe({
      next: (status) => this.emptyIndex.set(status.checkpoint === 0 && status.pending === 0),
      error: () => {},
    });
  }

  setLanguage(value: string) {
    setLocale(value);
    try { localStorage.setItem('locale', locale()); }
    catch { this.device.unavailable.set(true); }
  }

  providers(kind: Kind) {
    return this.config()?.engines.filter(e => e[kind]) || [];
  }

  preferred(kind: Kind) {
    const pref = this.device.defaults[kind];
    return pref && this.providers(kind).some(e => e.name === pref.engine) ? pref : undefined;
  }

  setDefault(kind: Kind, mode: string, engine?: string) {
    if (mode === 'local') delete this.device.defaults[kind];
    else this.device.defaults[kind] = { mode, engine: engine || this.providers(kind)[0].name };
    this.device.write('defaults', this.device.defaults);
    if (!this.term() && this.kind === kind) this.usePreference();
  }

  usePreference() {
    const pref = this.preferred(this.kind);
    this.mode = this.filtered() ? 'local' : pref?.mode || 'local';
    this.engine = this.mode === 'local' ? '' : pref!.engine;
  }

  reset() {
    this.device.defaults = {};
    this.device.write('defaults', {});
    this.device.record(false);
    this.device.write('keys', this.device.shortcuts = true);
    this.setLanguage('en-NG');
    this.selectMode('local');
    this.consent = '';
    this.thumbnails = false;
    this.theme.setValue('system');
    const defaultSafe = this.config()?.defaultSafeSearch ?? true;
    try { localStorage.removeItem('safe'); } catch { this.device.unavailable.set(true); }
    if (this.safe.value !== defaultSafe) this.safe.setValue(defaultSafe, { emitEvent: false });
    this.message.set('Preferences reset');
  }

  filtered() { return Object.keys(this.filters).length > 0; }

  apply(dialog: HTMLDialogElement, draft: Filters) {
    const f = filtersOf(draft);
    if ((f.from && f.to && f.from > f.to) ||
        (f.domain && !/^(?=.{1,253}$)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*$/i.test(f.domain)) ||
        (f.language && !/^[a-z]{2,8}(-[a-z0-9]{1,8})*$/i.test(f.language))) {
      this.filterError = 'Check the domain, language and date order.';
      return;
    }
    this.filters = f;
    this.selectMode('local');
    dialog.close();
    const query = this.query.value.trim() || this.term();
    if (query) this.search(query);
  }

  entry(hit?: Hit): Entry {
    return { name: hit ? hit.title || hit.alt || hit.url || hit.src : this.term(),
      url: hit ? webUrl(hit.url || hit.src)?.href : undefined, query: hit ? undefined : this.term(),
      filters: this.filters, kind: this.kind, time: Date.now() };
  }

  save(hit?: Hit) {
    const item = this.entry(hit);
    this.message.set(hit && !item.url ? 'Invalid link' : this.device.add(item, 'saved'));
  }

  range(days: number) {
    const today = new Date();
    this.draft.to = today.toISOString().slice(0,10);
    today.setUTCDate(today.getUTCDate() - days + 1);
    this.draft.from = today.toISOString().slice(0,10);
  }

  removed?: { list: 'saved' | 'recent'; entries: Entry[] };
  clearList(list: 'saved' | 'recent') {
    this.removed = { list, entries: [...this.device[list]] };
    this.device.remove(list);
  }
  undoClear() {
    if (!this.removed) return;
    const {list, entries} = this.removed;
    this.device[list] = [...this.device[list], ...entries].slice(0, list === 'saved' ? 100 : 20);
    this.device.write(list, this.device[list]);
    this.removed = undefined;
  }

  renaming?: Entry;
  rename(item: Entry, value: string) {
    const name = value.trim();
    this.renaming = undefined;
    if (name) {
      item.name = name.slice(0, 256);
      this.device.write('saved', this.device.saved);
    }
  }

  reopen(item: Entry) {
    this.preferences.set(false);
    this.selectMode('local');
    this.filters = item.filters;
    this.kind = item.kind;
    this.search(item.query!);
  }

  day(value: string) {
    const ms = Date.parse(value + 'T00:00:00Z');
    return Number.isFinite(ms) ? new Intl.DateTimeFormat(locale(), { timeZone: 'UTC' }).format(ms) : value;
  }

  describe(filters: Filters) {
    return [filters.domain, filters.language, filters.from && t('From') + ' ' + this.day(filters.from),
      filters.to && t('To') + ' ' + this.day(filters.to)].filter(Boolean).join(' · ');
  }

  galleryKey(event: Event, direction: number) {
    if (!(event.target instanceof HTMLVideoElement)) this.gallery(this.galleryIndex + direction);
  }

  gallery(index: number) {
    const hits = this.results()!.results;
    this.galleryIndex = (index + hits.length) % hits.length;
    this.preview = hits[this.galleryIndex];
    this.playing = this.videoError = false;
  }

  swipe(x: number) {
    if (Math.abs(x - this.touchStart) > 50) this.gallery(this.galleryIndex + (x < this.touchStart ? 1 : -1));
  }

  playable(item: Hit) {
    const url = webUrl(item.src);
    return url?.protocol === 'https:' && /\.(mp4|webm|ogv)$/i.test(url.pathname);
  }

  report(hit: Hit, dialog: HTMLDialogElement) {
    const url = webUrl(hit.url || hit.pageUrl);
    if (!url) return;
    this.reportUrl = url.origin + url.pathname;
    this.comment = '';
    this.category = 'irrelevant';
    this.reportState.set('');
    dialog.showModal();
  }

  submitReport() {
    this.sending.set(true);
    this.http.post('/api/reports', { url: this.reportUrl, category: this.category, comment: this.comment.trim() },
      { credentials: 'omit' }).subscribe({
      next: () => { this.sending.set(false); this.reportState.set('Report sent'); },
      error: () => { this.sending.set(false); this.reportState.set('Unable to submit. Try again later.'); },
    });
  }

  available() {
    if (this.filtered()) return [];
    return this.config()?.engines.filter((e) => e[this.kind]) || [];
  }
  selectMode(mode: string) {
    this.mode = mode;
    if (mode === 'local') this.engine = '';
    else if (!this.available().some((e) => e.name === this.engine)) this.engine = this.available()[0]?.name || '';
  }
  applyTheme() {
    const t = this.theme.value;
    if (t === 'system') delete document.documentElement.dataset['theme'];
    else document.documentElement.dataset['theme'] = t;
    try {
      localStorage.setItem('theme', t);
    } catch { this.device.unavailable.set(true); }
  }
  choose(type: Kind) {
    const previous = this.kind;
    this.kind = type;
    this.usePreference();
    if (this.term()) this.search(this.term(), 1, previous);
  }
  dismiss() {
    this.stopSuggestions.next();
    this.suggestions.set([]);
    this.active = -1;
  }
  key(event: KeyboardEvent) {
    const items = this.suggestions();
    if (event.key === 'Escape') this.dismiss();
    if (items.length && ['ArrowUp', 'ArrowDown'].includes(event.key)) {
      event.preventDefault();
      this.active =
        event.key === 'ArrowDown'
          ? (this.active + 1) % items.length
          : this.active <= 0
            ? items.length - 1
            : this.active - 1;
    }
  }
  @HostListener('document:keydown', ['$event'])
  shortcut(event: KeyboardEvent) {
    if (!this.device.shortcuts || event.defaultPrevented || event.isComposing || event.ctrlKey ||
        event.altKey || event.metaKey || event.shiftKey || this.preferences() ||
        (event.target instanceof HTMLElement && (event.target.isContentEditable ||
          event.target.closest('input,textarea,select,[role=textbox]'))) || document.querySelector('dialog[open]')) return;
    if (event.key === '/') {
      event.preventDefault();
      this.input().nativeElement.focus();
    } else if (event.key === 'j' || event.key === 'k') {
      const links = Array.from(document.querySelectorAll<HTMLElement>('article .title'));
      const current = links.findIndex(link => link === document.activeElement);
      if (!links.length) return;
      event.preventDefault();
      links[event.key === 'j' ? Math.min(current + 1, links.length - 1) :
        current < 0 ? links.length - 1 : Math.max(0, current - 1)].focus();
    }
  }
  decide(allow: boolean) {
    const pending = this.pending;
    this.pending = undefined;
    this.permission()?.nativeElement.close();
    if (!pending) return;
    if (!allow || this.engine !== pending.engine) {
      this.kind = pending.previous;
      this.selectMode('local');
      return;
    }
    this.consent = pending.engine;
    this.consentRevision = this.available().find(e => e.name === pending.engine)?.revision ?? '';
    this.search(pending.q, pending.page);
  }

  search(q: string, page = 1, previous = this.kind) {
    if (!q.trim()) return;
    if (this.mode !== 'local' && this.engine !== this.consent) {
      this.pending = { q, page, engine: this.engine, previous };
      this.permission()?.nativeElement.showModal();
      return;
    }
    this.dismiss();
    this.input().nativeElement.blur();
    const target = this.router.createUrlTree(['/'], {
      queryParams: {
        ...this.filters,
        view: this.preferences() ? 'preferences' : null,
        q: q.trim(),
        page,
        type: this.kind,
        mode: this.mode,
        engine: this.mode === 'local' ? null : this.engine,
        safe: this.safe.value,
      },
    });
    if (this.router.serializeUrl(target) === this.router.url) this.retry.next();
    else this.router.navigateByUrl(target);
    window.scrollTo(0, 0);
  }
  click(rank: number) {
    if (this.config()?.clickMetrics) this.http.post('/api/click', { rank }).subscribe({ error: () => {} });
  }
}

@Component({
  selector: 'hearth-app',
  imports: [RouterOutlet, FormsModule],
  templateUrl: './access.html',
})
class App {
  readonly t = t;
  readonly session = session;
  readonly expired = expired;
  readonly access = signal<{ requireSignIn: boolean; accounts: boolean; source: string } | null>(null);
  readonly error = signal('');
  readonly busy = signal(false);
  signingIn = false;
  name = '';
  key = '';
  private http = inject(HttpClient);

  constructor() {
    this.load();
  }

  load() {
    this.error.set('');
    this.http.get<{ requireSignIn: boolean; accounts: boolean; source: string }>('/api/access').subscribe({
      next: access => this.access.set(access),
      error: () => this.error.set('Could not check access.'),
    });
  }

  signIn() {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    expired.set(false);
    const credentials = { name: this.name.trim(), key: this.key };
    this.key = '';
    this.http.post<Session>('/api/session', credentials, { timeout: 10000 }).subscribe({
      next: data => {
        this.busy.set(false);
        this.signingIn = false;
        session.set(data);
        setTimeout(() => {
          if (session() === data) {
            expired.set(true);
            session.set(null);
          }
        }, 15 * 60_000);
      },
      error: error => {
        this.busy.set(false);
        this.error.set(error.status === 401 ? 'Check your account name and access key.' : 'Sign-in unavailable. Try again later.');
      },
    });
  }

  signOut() {
    this.busy.set(true);
    this.http.delete('/api/session', { timeout: 5000 }).subscribe({
      next: () => location.reload(),
      error: () => {
        session.set(null);
        this.busy.set(false);
        this.signingIn = true;
        this.error.set('Session cleared here. Server sign-out could not be confirmed.');
      },
    });
  }
}
bootstrapApplication(App, {
  providers: [
    provideHttpClient(withInterceptors([authenticate])),
    provideRouter(
      [
        { path: '', component: Search, pathMatch: 'full' },
        { path: 'admin', canDeactivate: [(component: {canLeave(): boolean}) => component.canLeave()], loadComponent: () => import('./admin').then((m) => m.Admin) },
        { path: '**', redirectTo: '' },
      ],
      withHashLocation(),
    ),
  ],
});
