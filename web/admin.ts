import { Component, inject, signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { RouterLink } from '@angular/router';
import { FormControl, ReactiveFormsModule } from '@angular/forms';
import { JsonPipe } from '@angular/common';

@Component({
  selector: 'hearth-admin',
  imports: [RouterLink, ReactiveFormsModule, JsonPipe],
  template: `
    <a routerLink="/">← Search</a>
    <h1>Administration</h1>
    <label>Admin token <input type="password" autocomplete="off" [formControl]="token" /></label>
    <h2>Crawl a site</h2>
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
      <label>Seed URL <input type="url" #seed required /></label>
      <label>Page limit <input type="number" #pages min="1" max="100000" value="100" required /></label>
      <label>Depth <input type="number" #depth min="0" max="20" value="3" required /></label>
      <button class="go" [disabled]="busy()">Start crawl</button>
    </form>
    <label>Job ID <input [formControl]="job" /></label>
    <div class="row">
      <button (click)="call('/crawl/' + job.value)" [disabled]="!valid()">Job status</button>
      <button (click)="cancel()" [disabled]="!valid()">Cancel job</button>
    </div>
    <h2>Search index</h2>
    <div class="row">
      <button (click)="call('/index/status')">Index status</button>
      <button (click)="call('/index', { action: 'refresh' })">Refresh</button>
      <button (click)="rebuild()">Rebuild</button>
    </div>
    <pre role="status" style="white-space:pre-wrap;overflow-wrap:anywhere">{{ output() | json }}</pre>
  `,
})
export class Admin {
  private http = inject(HttpClient);
  token = new FormControl('', { nonNullable: true });
  job = new FormControl('', { nonNullable: true });
  output = signal<unknown>('Ready');
  busy = signal(false);
  valid() {
    return /^[a-zA-Z0-9_-]+$/.test(this.job.value);
  }
  cancel() {
    if (confirm('Cancel this crawl?')) this.call('/crawl/' + this.job.value + '/cancel', {});
  }
  rebuild() {
    if (confirm('Rebuild the entire index?')) this.call('/index', { action: 'rebuild' });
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
          this.output.set(r || 'Accepted. Check status for progress.');
          this.busy.set(false);
        },
        error: (e) => {
          this.output.set('Request failed (' + e.status + '). Check the token and input.');
          this.busy.set(false);
        },
      });
  }
}
