import { Component, inject, signal, OnDestroy } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { RouterLink } from '@angular/router';
import { locale, t } from './locale';
import { FormsModule } from '@angular/forms';
import { Subscription, timer, forkJoin, of } from 'rxjs';

interface Report { id: string; category: string; created: number; url: string; comment: string; resolved: boolean }
interface Failure { jobId: string; occurred: number; host: string; reason: string }
interface Summary { id: string; site: string; state: string; started?: number; visits?: number; lastVisit?: number }
interface Overview {
  jobs: Summary[];
  failures: Failure[];
  sampled: string;
  page: number;
  more: boolean;
  documents: number;
  active: number;
  ready: boolean;
  index: { pending: number; generation: number; checkpoint: number; failures: number; rebuilding: boolean };
}
interface Job {
  id: string;
  status: number;
  statistics: { pending: number; leased: number; failed: number; completed: number; cancelled: number };
  definition: {
    seeds: string[];
    limits: { maximumPages: number; maximumDepth: number };
    scope: { allowedHosts: string[]; includeSubdomains: boolean; excludedPaths: string[]; intervalHours?: number };
  };
}
interface Progress {
  job: Job;
  failures: Failure[];
  visits?: number;
  lastVisit?: number;
  nextVisit?: number;
  searchable: boolean;
}

const blank = () => ({
  seed: '', maximumPages: 100, maximumDepth: 3, intervalHours: 720, includeSubdomains: false,
  paths: '', next: '', sample: '',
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
    if (this.dashboard() && !document.hidden && !this.busy() && !this.loading()) this.refresh();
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
  readonly reports = signal<Report[]>([]);
  readonly date = new Intl.DateTimeFormat(locale(), { dateStyle: 'medium', timeStyle: 'medium' });
  token = '';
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
    this.read?.unsubscribe();
    this.write?.unsubscribe();
    this.dashboard.set(null);
    this.reports.set([]);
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
      dashboard: this.http.get<Overview>('/api/crawl', { ...options, params: { ...this.applied, page: this.page } }),
      detail: this.selected
        ? this.http.get<Progress>('/api/crawl/' + this.selected + '/progress', options)
        : of(null),
    }).subscribe({
      next: ({ dashboard, detail }) => {
        if (!this.dashboard()) this.message.set('');
        this.dashboard.set(dashboard);
        this.detail.set(detail);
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
    this.view = view;
    if (view !== 'Reports') this.reports.set([]);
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
      this.editing = '';
      this.form = blank();
    }
  }

  jobs(page = 1) {
    this.page = page;
    this.applied = { site: this.site.trim(), state: this.state };
    this.show('Crawl jobs');
    this.refresh();
  }

  open(id: string) {
    this.detail.set(null);
    this.selected = id;
    this.show('Job details');
    this.refresh();
  }

  edit(job: Job) {
    const { seeds, limits, scope } = job.definition;
    this.editing = job.id;
    this.form = { ...blank(), ...limits, seed: seeds[0], includeSubdomains: scope.includeSubdomains,
      intervalHours: scope.intervalHours ?? 720, paths: scope.excludedPaths.join('\n') };
    this.show('Edit schedule');
  }

  submit(check = false) {
    const { paths, sample, next, ...values } = this.form;
    const body = { ...values, sample, exclusions: paths.split('\n').map(p => p.trim()).filter(Boolean),
      nextVisit: next ? new Date(next).toISOString() : null };
    this.preview.set('');
    if (check) {
      this.send<{ matches: boolean }>('POST', '/crawl/preview', body, r =>
        this.preview.set(r.matches ? 'In scope. Destination and robots checks still apply.' : 'Excluded or outside the site scope.'));
    } else if (this.editing) {
      this.send('PUT', '/crawl/' + this.editing + '/schedule', body, () => {
        this.open(this.editing);
        this.message.set('Schedule updated.');
      });
    } else {
      this.send<Job>('POST', '/crawl', body, (job, status) => {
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
      this.send(remove ? 'DELETE' : 'POST', '/reports/' + id + (remove ? '' : '/resolve'), {}, () => this.review());
    } else {
      this.show('Reports');
      this.send<Report[]>('GET', '/reports', {}, reports => {
        this.reports.set(reports);
        if (!reports.length) this.message.set('No reports');
      });
    }
  }

  index(action: string) {
    if (action === 'rebuild' && !confirm(t('Rebuild the entire index?'))) return;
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
