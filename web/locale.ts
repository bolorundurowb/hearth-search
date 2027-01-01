import { signal } from '@angular/core';

import { french } from './fr';

const language = signal('en-NG');
export const locale = language.asReadonly();

export function setLocale(value: string) {
  language.set(['ar-XB', 'fr-FR'].includes(value) ? value : 'en-NG');
  document.documentElement.lang = language();
  document.documentElement.dir = language() === 'ar-XB' ? 'rtl' : 'ltr';
}

try { setLocale(localStorage.getItem('locale') || 'en-NG'); } catch { setLocale('en-NG'); }

export function t(message: string) {
  if (!message || locale() === 'en-NG') return message;
  if (locale() === 'fr-FR') {
    const key = message[0].toUpperCase() + message.slice(1);
    return french[message] ?? french[key] ?? message;
  }
  return '⟦' + message.replace(/[aeiou]/gi, letter => letter + letter) + '⟧';
}
export function date(value: number) {
  return new Intl.DateTimeFormat(locale(), { dateStyle: 'medium' }).format(value);
}
export function number(value: number, digits = 0) {
  return value.toLocaleString(locale(), { maximumFractionDigits: digits, minimumFractionDigits: digits });
}
