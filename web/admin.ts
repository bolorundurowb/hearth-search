import { Component, HostListener, inject, signal, OnDestroy } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { RouterLink, Router, ActivatedRoute } from '@angular/router';
import { locale, number, t } from './locale';
import { session } from './session';
import { FormsModule } from '@angular/forms';
import { Subscription, timer, forkJoin, of, catchError } from 'rxjs';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';

type Provider = { name: string; enabled: boolean; images: boolean; videos: boolean; health: string };
type Providers = { allowForwarding: boolean; gateway: string | null; engines: Provider[] };

type Defaults = { sitePages: number; siteDepth: number; openWebPages: number };
type Configuration = Record<string, Record<string, unknown>> & {
  defaults: Defaults;
  crawling: { maximumPageBudget: number };
};

let sessionToken = '';
let expiry: ReturnType<typeof setTimeout>;

interface DocumentInfo {
  url: string; id: string; title: string; version: string; fetchedAt: number; updatedAt: number;
}

interface Report { id: string; category: string; created: number; url: string; comment: string; resolved: boolean }
interface Activity {
  day: string | null; searches: number; zeroResults: number; averageMs: number | null;
  medianUpToMs: number | null; slowestUpToMs: number | null; topClicks: number; otherClicks: number;
}
interface Incident {
  id: string; kind: 'Crawl' | 'Index lag' | 'Rebuild'; opened: number;
  acknowledged: number | null; recovered: number | null;
}
interface Operations {
  alerts: Incident[];
  audit: { occurred: number; actor: string; action: string; outcome: string }[];
  auditRetentionDays: number; crawlFailureThreshold: number; indexLagThreshold: number; rebuildFailureThreshold: number;
}
interface Analytics {
  enabled: boolean; clickMetrics: boolean; retentionDays: number; total: Activity; days: Activity[];
}
interface Failure { jobId: string; occurred: number; host: string; reason: string }
interface Summary { id: string; site: string; state: string; started?: number; visits?: number; lastVisit?: number; nextVisit?: number }
interface Overview {
  jobs: Summary[];
  failures: Failure[];
  sampled: string;
  page: number;
  more: boolean;
  documents: number;
  active: number;
  ready: boolean;
  index: { pending: number; generation: number; checkpoint: number; scanned: number; stale: number; failures: number; rebuilding: boolean };
}
interface Job {
  id: string;
  status: number;
  statistics: { pending: number; leased: number; failed: number; completed: number; cancelled: number };
  definition: {
    seeds: string[];
    limits: { maximumPages: number; maximumDepth: number | null };
    scope: { allowedHosts: string[]; includeSubdomains: boolean; allowExternal: boolean; excludedPaths: string[]; excludedHosts: string[]; intervalHours?: number };
  };
}
interface Progress {
  job: Job;
  failures: Failure[];
  visits?: number;
  lastVisit?: number;
  nextVisit?: number;
  searchable: boolean;
  due: number;
}

const blank = () => ({
  seed: '', seeds: '', maximumPages: null as number | null, maximumDepth: null as number | null, intervalHours: 720, includeSubdomains: false,
  allowExternal: true, paths: '', hosts: '', next: '', sample: '',
});

const guidance: Record<string, string> = {
  BlockedByRobots: 'Blocked by robots.txt. Check the site owner’s crawling rules.',
  BlockedByPolicy: 'Blocked by the destination or scope policy. Check the host and redirect targets.',
  TooLarge: 'The response exceeded the configured size limit.',
  TooManyRedirects: 'Too many redirects. Check the starting URL.',
  RateLimited: 'The host requested a delay. The crawler respects its retry window.',
  TransientError: 'Temporary fetch or processing failure. Check connectivity and retry limits.',
  PermanentError: 'The page could not be fetched. Check its address and access permissions.',
};

@Component({
  selector: 'hearth-admin',
  imports: [RouterLink, FormsModule],
  templateUrl: './admin.html',
  styleUrl: './admin.css',
})
export class Admin implements OnDestroy {
  private http = inject(HttpClient);
  private read?: Subscription;
  private write?: Subscription;
  private polling = timer(5000, 5000).subscribe(() => {
    if (this.dashboard() && !['Add site','Edit schedule','Analytics','Providers','Settings','System'].includes(this.view) && !document.hidden && !this.busy() && !this.loading()) this.refresh();
  });
  readonly dashboard = signal<Overview | null>(null);
  readonly detail = signal<Progress | null>(null);
  readonly loading = signal(false);
  readonly busy = signal(false);
  readonly stale = signal(false);
  readonly message = signal('');
  readonly preview = signal('');
  readonly states = ['running', 'paused', 'cancelled', 'completed'];
  readonly t = t;
  readonly reports = signal<Report[] | null>(null);
  readonly date = new Intl.DateTimeFormat(locale(), { dateStyle: 'medium', timeStyle: 'medium' });
  readonly session = session;
  token = session()?.role === 'operator' ? session()!.token : session() ? '' : sessionToken;
  keys = Object.keys;
  now = Date.parse;
  reveal = false;
  dirty = false;
  later = false;
  custom = false;
  menu = false;
  tokenAccess = signal(true);
  configured = signal<boolean | null>(null);
  defaults?: Defaults;
  maximum = 0;

  saveDefaults(reset = false) {
    if (reset && !confirm(t('Restore deployment defaults for new crawls?'))) return;
    this.send<Defaults>(reset ? 'DELETE' : 'PUT', '/configuration/defaults', reset ? {} : this.defaults!, data => {
      this.defaults = data;
      this.dirty = false;
      this.message.set(reset ? 'Deployment defaults restored.' : 'Defaults saved for new crawls.');
    });
  }

  readonly operations = signal<Operations | null>(null);
  readonly guidance = {
    'Crawl': 'Check recent failures in Sites, review scope and pause affected jobs if needed.',
    'Index lag': 'Check disk space and index failures, then apply pending changes in Search index.',
    'Rebuild': 'Check service logs, free space and permissions. Verify a successful rebuild in Search index.',
  };

  recentlyRecovered(at: number, sampled: string) {
    return Date.parse(sampled) - at < 5 * 60_000;
  }

  acknowledge(incident: Incident) {
    this.send('POST', '/alerts/' + incident.id + '/acknowledge', {}, () => {
      this.message.set('Alert acknowledged. Monitoring continues until recovery.');
      this.refresh();
    });
  }

  readonly analytics = signal<Analytics | null>(null);
  readonly utcDay = new Intl.DateTimeFormat(locale(), { dateStyle: 'medium', timeZone: 'UTC' });
  days = 7;
  get periods() {
    const retention = this.analytics()?.retentionDays ?? 0;
    return [1, 7, 30, 90, 365].filter(days => days <= retention || days === this.days);
  }
  period(days: number) { return days === 1 ? t('Today') : t('Last ' + days + ' days'); }
  dayName(value: string) { return this.utcDay.format(new Date(value)); }
  count(value: number) { return number(value); }
  rate(activity: Activity) {
    return activity.searches ? number(activity.zeroResults / activity.searches * 100, 1) + '%' : t('None');
  }
  average(value: number | null) { return value == null ? t('None') : number(value, 1) + ' ms'; }
  limit(value: number | null) { return value == null ? '> ' + number(10000) + ' ms' : '≤ ' + number(value) + ' ms'; }

  loadAnalytics() {
    const days = this.days;
    this.send<Analytics>('GET', '/analytics?days=' + days, {}, data => {
      this.analytics.set(data);
      if (days !== this.days) this.loadAnalytics();
    });
  }

  deleteAnalytics() {
    if (!confirm(t('Delete all saved search totals? This cannot be undone.'))) return;
    this.send('DELETE', '/analytics', {}, () => {
      this.loadAnalytics();
      this.message.set('Search totals deleted.');
    });
  }

  configuration = signal<Record<string, Record<string, unknown>>>({});
  filter = '';
  category = '';
  reportPage = 0;
  get filteredReports() {
    return (this.reports() ?? []).filter(r => (!this.category || r.category === this.category) &&
      (!this.filter || r.resolved === (this.filter === 'resolved')));
  }
  get outstanding() { return (this.reports() ?? []).filter(r => !r.resolved).length; }
  depth(limit: number | null) { return limit == null ? t('No depth limit') : t('Depth') + ' ' + limit; }
  accepted(job: Job) { return Object.values(job.statistics).reduce((sum, count) => sum + count, 0); }
  label(key: string) { return key.replace(/([A-Z])/g, ' $1'); }
  display(value: unknown) {
    if (typeof value === 'boolean') return t(value ? 'on' : 'off');
    return (Array.isArray(value) ? value.join(', ') : String(value ?? '')) || t('None');
  }
  interval(hours: number) {
    return hours <= 24 || hours % 24 ? hours + ' ' + t('hours') : hours / 24 + ' ' + t('days');
  }
  private router = inject(Router);
  private route = inject(ActivatedRoute);
  constructor() {
    this.http.get<{administration:boolean; tokenAccess:boolean}>('/api/settings').subscribe(v => {
      this.configured.set(v.administration);
      this.tokenAccess.set(v.tokenAccess);
    });
    this.route.queryParamMap.pipe(takeUntilDestroyed()).subscribe(() => {
      if (this.dashboard() && !this.busy()) this.restore();
    });
    if (this.token) this.refresh();
  }

  private restore() {
    const params = this.route.snapshot.queryParamMap;
    const tab = params.get('view');
    const id = params.get('site');
    if (id && id === this.selected && this.view === 'Job details') return;
    if (id && id === this.editing && this.view === 'Edit schedule') return;
    if (!id && tab === this.view) return;
    if (!this.canLeave()) {
      const queryParams = this.view === 'Edit schedule' ? { site: this.editing } : { view: this.view };
      this.router.navigate(['/admin'], { queryParams });
      return;
    }
    this.dirty = false;
    if (id && /^[a-f0-9]{32}$/.test(id)) this.open(id);
    else if (tab === 'Reports') this.review();
    else if (tab === 'Sites') this.jobs(this.page);
    else if (tab && ['Search index','Operations','Analytics','Providers','Settings','System','Add site'].includes(tab)) this.show(tab);
    else if (this.view !== 'Overview') this.show('Overview');
  }

  canLeave() {
    return !this.dirty || confirm(t('Discard unsaved changes?'));
  }

  @HostListener('window:beforeunload', ['$event'])
  warnBeforeUnload(event: BeforeUnloadEvent) {
    if (this.dirty) event.preventDefault();
  }

  site = '';
  state = '';
  page = 1;
  selected = '';
  editing = '';
  form = blank();
  view = 'Overview';
  skipped = false;
  private applied = { site: '', state: '' };

  ngOnDestroy() {
    this.read?.unsubscribe();
    this.write?.unsubscribe();
    this.polling.unsubscribe();
  }

  when(value?: number | string) {
    return value == null ? t('Unknown') : this.date.format(new Date(value));
  }

  reason(value: string) { return guidance[value] || 'Visit failed. Review the crawl policy.'; }

  private get headers() { return { Authorization: 'Bearer ' + this.token }; }

  disconnect() {
    this.providers.set(null);
    this.documentUrl = '';
    this.inspected.set(null);
    this.read?.unsubscribe();
    this.write?.unsubscribe();
    sessionToken = '';
    clearTimeout(expiry);
    this.reveal = this.dirty = false;
    this.configuration.set({});
    this.operations.set(null);
    this.defaults = undefined;
    this.analytics.set(null);
    this.days = 7;
    this.dashboard.set(null);
    this.reports.set(null);
    this.detail.set(null);
    this.stale.set(false);
    this.busy.set(false);
    this.loading.set(false);
    this.message.set('');
    this.preview.set('');
    this.selected = this.editing = this.site = this.state = this.token = '';
    this.applied = { site: '', state: '' };
    this.view = 'Overview';
    this.skipped = false;
    this.form = blank();
    this.page = 1;
  }

  refresh() {
    if (!this.token || this.busy()) return;
    this.read?.unsubscribe();
    this.loading.set(true);
    const options = { headers: this.headers, timeout: 8000 };
    this.read = forkJoin({
      operations: ['Overview', 'Operations'].includes(this.view)
        ? this.http.get<Operations>('/api/operations', { ...options, params: { summary: this.view === 'Overview' } })
          .pipe(catchError(() => of(null))) : of(null),
      dashboard: this.http.get<Overview>('/api/crawl', { ...options, params: { ...this.applied, page: this.page } }),
      detail: this.selected
        ? this.http.get<Progress>('/api/crawl/' + this.selected + '/progress', options)
        : of(null),
      reports: this.view === 'Reports' ? this.http.get<Report[]>('/api/reports', options) : of(null),
    }).subscribe({
      next: ({ dashboard, detail, reports, operations }) => {
        const connecting = !this.dashboard();
        if (connecting) {
          this.message.set('');
          sessionToken = session() ? '' : this.token;
          clearTimeout(expiry);
          expiry = setTimeout(() => { sessionToken = ''; }, 15 * 60_000);
        }
        this.operations.set(operations);
        this.dashboard.set(dashboard);
        this.detail.set(detail);
        this.reports.set(reports);
        if (this.reportPage * 10 >= this.filteredReports.length) this.reportPage = 0;
        if (connecting) this.restore();
        this.stale.set(false);
        this.loading.set(false);
      },
      error: error => {
        if (error.status === 401) {
          this.disconnect();
          this.message.set('Access denied. Check the admin token.');
        } else {
          this.loading.set(false);
          this.stale.set(true);
          if (error.status === 400) this.message.set('Enter a host name without a scheme, port or path.');
        }
      },
    });
  }

  show(view: string) {
    if (!this.canLeave()) return;
    this.dirty = this.menu = false;
    this.view = view;
    this.documentUrl = '';
    this.inspected.set(null);
    window.scrollTo(0,0);
    if (view !== 'Edit schedule') {
      const queryParams = view === 'Job details' ? {site: this.selected} : {view};
      const target = this.router.createUrlTree(['/admin'], {queryParams});
      if (this.router.serializeUrl(target) !== this.router.url)
        this.router.navigateByUrl(target);
    }
    this.providers.set(null);
    if (view === 'Providers') this.loadProviders();
    if (view === 'Settings' || view === 'System') {
      this.defaults = undefined;
      this.configuration.set({});
      this.send<Configuration>('GET','/configuration',{}, data => {
        this.configuration.set(data);
        this.defaults = { ...data.defaults };
        this.maximum = data.crawling.maximumPageBudget;
      });
    }
    if (view === 'Operations') {
      this.operations.set(null);
      this.refresh();
    }
    if (view === 'Analytics') {
      this.analytics.set(null);
      this.loadAnalytics();
    }
    if (view !== 'Reports') this.reports.set(null);
    if (view === 'Overview') {
      this.applied = { site: '', state: '' };
      this.page = 1;
      this.refresh();
    }
    this.message.set('');
    this.preview.set('');
    if (view !== 'Job details') {
      this.selected = '';
      this.detail.set(null);
    }
    if (view === 'Add site') {
      this.custom = this.later = false;
      this.editing = '';
      this.form = blank();
    }
  }

  providers = signal<Providers | null>(null);

  loadProviders() {
    this.send<Providers>('GET', '/providers', {}, data => this.providers.set(data));
  }

  toggleProvider(provider: Provider) {
    const enabled = !provider.enabled;
    if (enabled && !confirm(t('Allow consented searches through the configured gateway for this engine?') + ' ' + provider.name)) return;
    this.send<Providers>('PUT', '/providers', { name: provider.name, enabled }, data => {
      this.providers.set(data);
      this.message.set(enabled ? 'Engine enabled. Users must consent before forwarding.' : 'Engine disabled for new searches.');
    });
  }

  jobs(page = 1) {
    if (!this.canLeave()) return;
    this.dirty = false;
    this.page = page;
    this.applied = { site: this.site.trim(), state: this.state };
    this.show('Sites');
    this.refresh();
  }

  open(id: string) {
    if (!this.canLeave()) return;
    this.dirty = false;
    this.detail.set(null);
    this.selected = id;
    this.show('Job details');
    this.refresh();
  }

  edit(job: Job) {
    const { seeds, limits, scope } = job.definition;
    this.custom = ![24,168,720].includes(scope.intervalHours ?? 720);
    this.editing = job.id;
    this.form = { ...blank(), ...limits, seed: seeds[0], seeds: seeds.slice(1).join('\n'),
      includeSubdomains: scope.includeSubdomains, allowExternal: scope.allowExternal,
      intervalHours: scope.intervalHours ?? 720, paths: scope.excludedPaths.join('\n'),
      hosts: (scope.excludedHosts ?? []).join('\n') };
    this.show('Edit schedule');
  }

  submit(check = false) {
    const { paths, hosts, seeds, sample, next, ...values } = this.form;
    const body = { ...values, sample, seeds: seeds.split('\n').map(p => p.trim()).filter(Boolean),
      exclusions: paths.split('\n').map(p => p.trim()).filter(Boolean),
      excludedHosts: hosts.split('\n').map(p => p.trim()).filter(Boolean),
      nextVisit: next ? new Date(next).toISOString() : null };
    this.preview.set('');
    if (check) {
      this.send<{ matches: boolean }>('POST', '/crawl/preview', body, r =>
        this.preview.set(r.matches ? 'In scope. Destination and robots checks still apply.' : 'Excluded or outside the site scope.'));
    } else if (this.editing) {
      this.send('PUT', '/crawl/' + this.editing + '/schedule', body, () => {
        this.dirty = false;
        this.open(this.editing);
        this.message.set('Schedule updated.');
      });
    } else {
      this.send<Job>('POST', '/crawl', body, (job, status) => {
        this.dirty = false;
        this.open(job.id);
        if (status === 200) this.message.set('This URL already belongs to an active job. Your new settings were not applied.');
      });
    }
  }

  action(name: string) {
    if (!confirm(t(name) + ' ' + t('this crawl for') + ' ' + this.detail()?.job.definition.seeds[0] + '?')) return;
    this.send('POST', '/crawl/' + this.selected + '/' + name.toLowerCase(), {}, () => this.refresh());
  }

  review(id?: string, remove = false) {
    if (remove && !confirm(t('Delete this report?'))) return;
    if (id) {
      this.send(remove ? 'DELETE' : 'POST', '/reports/' + id + (remove ? '' : '/resolve'), {}, () => this.refresh());
    } else {
      this.show('Reports');
      if (this.view === 'Reports') this.refresh();
    }
  }

  documentUrl = '';
  inspected = signal<DocumentInfo | null>(null);

  inspectDocument() {
    this.inspected.set(null);
    this.send<DocumentInfo>('POST', '/index/inspect', { url: this.documentUrl }, data => {
      this.inspected.set(data);
    });
  }

  removeDocument(page: DocumentInfo) {
    if (!confirm(t('Remove this stored page and its media from search?') + '\n' + page.url)) return;
    const { url, id, version } = page;
    this.send('POST', '/index/remove', { url, id, version }, () => {
      this.inspected.set(null);
      this.message.set('Page removed. Search results will update after indexing.');
      this.refresh();
    });
  }

  index(action: string) {
    if (action === 'rebuild' && !confirm(t('Rebuild all stored pages? Search stays available while the replacement index is built.'))) return;
    this.send('POST', '/index', { action }, () => {
      this.message.set('Request accepted. Check index progress below.');
      this.refresh();
    });
  }

  private send<T>(method: string, path: string, body: object, done: (response: T, status: number) => void) {
    if (this.busy()) return;
    this.read?.unsubscribe();
    this.loading.set(false);
    this.busy.set(true);
    this.message.set('');
    this.write = this.http.request<T>(method, '/api' + path, { body: method === 'GET' ? undefined : body, headers: this.headers, timeout: 15000, observe: 'response' })
      .subscribe({
        next: response => { this.busy.set(false); done(response.body as T, response.status); },
        error: error => {
          this.busy.set(false);
          if (error.status === 401) {
            this.disconnect();
            this.message.set('Access denied. Check the admin token.');
          } else if (path === '/providers') {
            this.providers.set(null);
            this.message.set(error.status === 403 ? 'This engine is not authorised by the deployment.' : 'Could not verify provider settings. Refresh to try again.');
          } else if (path.startsWith('/index/')) {
            this.inspected.set(null);
            this.message.set(error.status === 404 ? 'No stored page matches this URL.'
              : error.status === 409 ? 'The page changed or was removed. Inspect the URL again.'
              : error.status === 400 ? 'Enter an HTTP or HTTPS URL without credentials.'
              : 'Request failed. Inspect the URL again to check the stored page.');
          } else if (path === '/index' && error.status === 409) {
            this.message.set('A rebuild is already queued or running. Wait for it to finish.');
            this.refresh();
          } else if (path.startsWith('/alerts/')) {
            this.message.set('Could not acknowledge this alert. Check its latest status.');
            this.refresh();
          } else if (path.startsWith('/analytics')) {
            this.analytics.set(null);
            this.message.set('Search analytics unavailable. Refresh to try again.');
          } else if (path.startsWith('/configuration')) {
            this.message.set(error.status === 400 ? 'Check the page and depth limits.' : 'Settings unavailable. Reload Settings to check the saved values.');
          } else if (error.status === 409) {
            this.message.set('The state changed. Check the latest status before trying again.');
            this.refresh();
          } else {
            this.message.set(error.status === 400
              ? 'Check the URL, destination policy, limits and paths. The seed must remain in scope.'
              : 'Request unavailable. Check the latest job status before retrying.');
          }
        },
      });
  }
}
