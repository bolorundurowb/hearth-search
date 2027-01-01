import { Component, inject, signal, HostListener, ElementRef, viewChild } from '@angular/core';
import { bootstrapApplication } from '@angular/platform-browser';
import { HttpClient, provideHttpClient } from '@angular/common/http';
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
import { Landscape } from './landscape';

type Kind = 'web' | 'images' | 'videos';
interface Engine {
  name: string;
  web: string;
  images?: string;
  videos?: string;
}
interface Settings {
  source: string;
  administration: boolean;
  engines: Engine[];
  gateway: string;
  maximumQueryLength: number;
  clickMetrics: boolean;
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
  imports: [RouterLink, ReactiveFormsModule, Landscape],
  templateUrl: './search.html',
  host: { '[class.results]': '!!term()' },
})
class Search {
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
  readonly suggestions = signal<string[]>([]);
  readonly input = viewChild.required<ElementRef<HTMLInputElement>>('field');
  readonly query = new FormControl('', { nonNullable: true });
  readonly safe = new FormControl(true, { nonNullable: true });
  readonly types: Kind[] = ['web', 'images', 'videos'];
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
    try {
      this.safe.setValue(localStorage.getItem('safe') !== 'off');
      this.theme.setValue(localStorage.getItem('theme') || 'system');
    } catch {}
    this.applyTheme();
    this.theme.valueChanges.pipe(takeUntilDestroyed()).subscribe(() => this.applyTheme());
    this.safe.valueChanges.pipe(takeUntilDestroyed()).subscribe((safe) => {
      try {
        localStorage.setItem('safe', safe ? 'on' : 'off');
      } catch {}
      this.dismiss();
      if (this.term()) this.search(this.term());
    });
    this.http.get<Settings>('/api/settings').subscribe({
      next: (config) => this.config.set(config),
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
        if (document.activeElement === this.input().nativeElement) this.suggestions.set(items);
      });

    inject(ActivatedRoute)
      .queryParamMap.pipe(
        switchMap((params) =>
          this.retry.pipe(
            startWith(undefined),
            switchMap(() => {
              const q = params.get('q')?.trim() || '';
              this.kind = this.types.find((k) => k === params.get('type')) || 'web';
              this.page = Number(params.get('page')) || 1;
              // A shared URL must never grant forwarding consent.
              this.mode =
                this.mode !== 'local' &&
                params.get('engine') === this.engine &&
                this.engine &&
                this.available().some((e) => e.name === this.engine) &&
                ['live', 'blended'].includes(params.get('mode') || '')
                  ? params.get('mode')!
                  : 'local';
              this.query.setValue(q, { emitEvent: false });
              this.term.set(q);
              this.results.set(null);
              this.error.set('');
              this.loading.set(!!q);
              this.fallback.set(false);
              this.dismiss();
              if (!q) return of(null);
              const headers: Record<string, string> = {};
              if (this.mode !== 'local') headers['X-Hearth-Forward'] = this.engine;
              return this.http
                .get<Results>('/api/search', {
                  observe: 'response',
                  headers,
                  params: {
                    q,
                    type: this.kind,
                    page: this.page,
                    mode: this.mode,
                    safeSearch: this.safe.value,
                  },
                })
                .pipe(
                  catchError((err) => {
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
      });
  }

  available() {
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
    } catch {}
  }
  choose(type: Kind) {
    this.kind = type;
    if (!this.available().some((e) => e.name === this.engine)) this.mode = 'local';
    if (this.term()) this.search(this.term());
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
    if (
      event.key === '/' &&
      !(event.target instanceof HTMLInputElement) &&
      !document.querySelector('dialog[open]')
    ) {
      event.preventDefault();
      this.input().nativeElement.focus();
    }
  }
  search(q: string, page = 1) {
    if (!q.trim()) return;
    this.dismiss();
    this.input().nativeElement.blur();
    const target = this.router.createUrlTree(['/'], {
      queryParams: {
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

@Component({ selector: 'hearth-app', imports: [RouterOutlet], template: '<router-outlet />' })
class App {}
bootstrapApplication(App, {
  providers: [
    provideHttpClient(),
    provideRouter(
      [
        { path: '', component: Search, pathMatch: 'full' },
        { path: 'admin', loadComponent: () => import('./admin').then((m) => m.Admin) },
        { path: '**', redirectTo: '' },
      ],
      withHashLocation(),
    ),
  ],
});
