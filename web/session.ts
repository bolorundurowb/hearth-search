import { signal } from '@angular/core';
import { HttpInterceptorFn } from '@angular/common/http';
import { tap } from 'rxjs';

export type Session = { name: string; role: 'search-only' | 'operator'; token: string };
export const session = signal<Session | null>(null);
export const expired = signal(false);

export const authenticate: HttpInterceptorFn = (request, next) => {
  const current = session();
  if (!current || !request.url.startsWith('/api/')) return next(request);
  const authorised = request.clone({ setHeaders: { Authorization: 'Bearer ' + current.token } });
  return next(authorised).pipe(tap({ error: error => {
    if (error.status === 401 && session() === current) {
      expired.set(true);
      session.set(null);
    }
  }}));
};
