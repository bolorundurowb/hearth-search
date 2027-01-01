import { Component, inject, signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { RouterLink } from '@angular/router';
import { FormControl, ReactiveFormsModule } from '@angular/forms';
import { t, date } from './locale';
import { JsonPipe } from '@angular/common';

@Component({
  selector: 'hearth-admin',
  imports: [RouterLink, ReactiveFormsModule, JsonPipe],
  template: `
    <a routerLink="/">{{ t('← Search') }}</a>
    <h1>{{ t('Administration') }}</h1>
    <label>{{ t('Admin token') }} <input type="password" autocomplete="off" [formControl]="token" /></label>
    <h2>{{ t('Crawl a site') }}</h2>
    <form
      (submit)="
        $event.preventDefault();
        call('/crawl', {
          seed: seed.value,
          maximumPages: pages.valueAsNumber,
          maximumDepth: depth.valueAsNumber,
        })
      "
    >
      <label>{{ t('Seed URL') }} <input type="url" #seed required /></label>
      <label>{{ t('Page limit') }} <input type="number" #pages min="1" max="100000" value="100" required /></label>
      <label>{{ t('Depth') }} <input type="number" #depth min="0" max="20" value="3" required /></label>
      <button class="go" [disabled]="busy()">{{ t('Start crawl') }}</button>
    </form>
    <label>{{ t('Job ID') }} <input [formControl]="job" /></label>
    <div class="row">
      <button (click)="call('/crawl/' + job.value)" [disabled]="!valid()">{{ t('Job status') }}</button>
      <button (click)="cancel()" [disabled]="!valid()">{{ t('Cancel job') }}</button>
    </div>
    <h2>{{ t('Search index') }}</h2>
    <div class="row">
      <button (click)="call('/index/status')">{{ t('Index status') }}</button>
      <button (click)="call('/index', { action: 'refresh' })">{{ t('Refresh') }}</button>
      <button (click)="rebuild()">{{ t('Rebuild') }}</button>
    </div>
    <h2>{{ t('Result reports') }}</h2>
    <button (click)="review()" [disabled]="busy()">{{ t('Review reports') }}</button>
    @for (report of reports(); track report.id) {
      <div class="entry">
        <strong>{{ t(report.category) }} · {{ date(report.created) }}</strong>
        <p>{{ report.url }}</p>
        <p>{{ report.comment }}</p>
        <div class="row">
          @if (report.resolved) { <span>{{ t('Resolved') }}</span> }
          @else { <button (click)="review(report.id)" [disabled]="busy()">{{ t('Resolve') }}</button> }
          <button (click)="review(report.id,true)" [disabled]="busy()">{{ t('Delete') }}</button>
        </div>
      </div>
    }
    <pre role="status" style="white-space:pre-wrap;overflow-wrap:anywhere">{{ output() | json }}</pre>
  `,
})
export class Admin {
  readonly date = date;
  readonly t = t;
  readonly reports = signal<{ id:string; category:string; created:number; url:string; comment:string; resolved:boolean }[]>([]);
  constructor() {
    this.token.valueChanges.subscribe(() => this.reports.set([]));
  }

  review(id?: string, remove = false) {
    if (remove && !confirm(t('Delete this report?'))) return;
    const token = this.token.value;
    const path = '/api/reports' + (id ? '/' + id + (remove ? '' : '/resolve') : '');
    this.busy.set(true);
    this.http.request<ReturnType<typeof this.reports>>(id ? remove ? 'DELETE' : 'POST' : 'GET', path,
      { headers: { Authorization: 'Bearer ' + token } }).subscribe({
        next: items => {
          this.busy.set(false);
          if (token !== this.token.value) return;
          if (id) this.review();
          else {
            this.reports.set(items);
            this.output.set(t(items.length ? 'Reports loaded' : 'No reports'));
          }
        },
        error: () => {
          this.busy.set(false);
          this.reports.set([]);
          this.output.set(t('Could not review reports. Check the token.'));
        },
      });
  }
  private http = inject(HttpClient);
  token = new FormControl('', { nonNullable: true });
  job = new FormControl('', { nonNullable: true });
  output = signal<unknown>(t('Ready'));
  busy = signal(false);
  valid() {
    return /^[a-zA-Z0-9_-]+$/.test(this.job.value);
  }
  cancel() {
    if (confirm(t('Cancel this crawl?'))) this.call('/crawl/' + this.job.value + '/cancel', {});
  }
  rebuild() {
    if (confirm(t('Rebuild the entire index?'))) this.call('/index', { action: 'rebuild' });
  }
  call(path: string, body?: object) {
    if (this.busy()) return;
    this.busy.set(true);
    this.http
      .request<{ id?: string }>(body ? 'POST' : 'GET', '/api' + path, {
        body,
        headers: { Authorization: 'Bearer ' + this.token.value },
      })
      .subscribe({
        next: (r) => {
          if (r?.id) this.job.setValue(r.id);
          this.output.set(r || t('Accepted. Check status for progress.'));
          this.busy.set(false);
        },
        error: (e) => {
          this.output.set(t('Request failed') + ' (' + e.status + '). ' + t('Check the token and input.'));
          this.busy.set(false);
        },
      });
  }
}
