// Runs the built API and interface in an installed Chromium browser with deterministic search fixtures.
// Build the web client and the Release API first. HEARTH_TEST_BROWSER selects another channel, such as msedge.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { mkdtempSync, rmSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { chromium } from 'playwright-core';

const token = 'browser-test-token-0123456789abcdef';
const api = join(import.meta.dirname, '../../src/HearthSearch.Api');
const data = mkdtempSync(join(tmpdir(), 'hearth-browser-'));
const logs = [];
let server, browser, address;

const listening = async (listener) => {
  listener.listen(0, '127.0.0.1');
  await once(listener, 'listening');
  return listener.address().port;
};
const until = async (what, check) => {
  for (let i = 0; i < 300; i++) {
    if (await check()) return;
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  assert.fail(`Timed out waiting for ${what}\n${logs.slice(-10).join('')}`);
};
const open = async (t, path = '/', options = {}) => {
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 }, ...options });
  const page = await context.newPage();
  page.setDefaultTimeout(10_000);
  const errors = [];
  page.on('pageerror', (error) => errors.push(error.message));
  t.after(async () => {
    await context.close();
    assert.deepEqual(errors, []);
  });
  await page.goto(address + path);
  await page.locator('main, hearth-admin').first().waitFor();
  return page;
};
const field = (page) => page.getByRole('combobox', { name: 'Search', exact: true });
const search = async (page, query) => {
  const answered = page.waitForResponse((response) => response.url().includes('/api/search?'));
  await field(page).fill(query);
  await page.keyboard.press('Enter');
  await answered;
  await page.locator('.count, [role=alert]').first().waitFor();
};
before(async () => {
  const probe = createServer();
  const port = await listening(probe);
  probe.close();
  await once(probe, 'close');
  address = `http://127.0.0.1:${port}`;
  server = spawn('dotnet', [join(api, 'bin/Release/net10.0/HearthSearch.Api.dll')], {
    cwd: api,
    env: {
      ...process.env,
      ASPNETCORE_URLS: address,
      Browser__AdminToken: token,
      Database__Path: join(data, 'hearth.db'),
      Indexing__Path: join(data, 'index'),
    },
  });
  server.stdout.on('data', (chunk) => logs.push(String(chunk)));
  server.stderr.on('data', (chunk) => logs.push(String(chunk)));
  await until('the API', () =>
    fetch(address + '/health/ready').then(
      (response) => response.ok,
      () => false,
    ),
  );
  browser = await chromium.launch({ channel: process.env.HEARTH_TEST_BROWSER || 'chrome' });
});

after(async () => {
  await browser?.close();
  if (server && server.exitCode === null) {
    server.kill();
    await once(server, 'exit');
  }

  rmSync(data, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
});

const button = (page, name) => page.getByRole('button', { name, exact: true }).first();
const click = (page, name) => button(page, name).click();
const capture = async (page, name) => {
  await page.evaluate(() => document.fonts.ready);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, name);
  if (process.env.HEARTH_SCREENSHOTS)
    await page.screenshot({ path: join(process.env.HEARTH_SCREENSHOTS, name + '.png'), fullPage: !(await page.locator('dialog[open]').count()) });
};

async function fixtures(page) {
  const calls = [];
  await page.route('**/api/search?*', route => {
    const params = new URL(route.request().url()).searchParams;
    calls.push({ params, engine: route.request().headers()['x-hearth-forward'] });
    const results = ['Hearth Search visual identity', 'Building the search interface'].map((title, i) => {
      const pageUrl = 'https://guide.example.org/' + (i ? 'interface' : 'identity');
      const src = 'https://media.example.org/' + i;
      const hit = { title, source: 'local', pageUrl };
      if (params.get('type') === 'images')
        return { ...hit, src: src + '.png', thumbnail: src + '.png', width: 512, height: 512 };
      if (params.get('type') === 'videos')
        return { ...hit, src: src + (i ? '.html' : '.mp4'), duration: 84 };
      return { ...hit, url: pageUrl + '?ref=private#section', displayUrl: pageUrl,
        snippet: i ? 'A practical guide to type, spacing and contrast in <mark>Hearth</mark> Search.' :
          'Use the <mark>Hearth</mark> Search icon, wordmark and colour palette in your project.' };
    });
    return route.fulfill({ json: { results, total: 2, tookMs: 3.2, hasMore: params.get('page') === '1' } });
  });
  return calls;
}

test('preferences, filters, saved items, recent searches, shortcuts and reports', async t => {
  const page = await open(t);
  const calls = await fixtures(page);
  await page.getByText('Local index ready').waitFor();
  await capture(page, 'home');
  await page.getByText('Preferences', { exact: true }).click();
  await page.getByLabel('Record recent searches').check();
  await capture(page, 'preferences');
  await page.getByText('← Back to search').click();
  await search(page, 'hearth');
  await click(page, 'Filters');
  await page.getByLabel('Domain').fill('example.org');
  await page.getByLabel('Result language').fill('en');
  await page.getByLabel('From', { exact: true }).fill('2026-01-01');
  await page.getByLabel('To', { exact: true }).fill('2025-12-31');
  await click(page, 'Apply filters');
  await page.getByText('Check the domain', { exact: false }).waitFor();
  await page.getByLabel('To', { exact: true }).fill('2026-12-31');
  await capture(page, 'filters');
  await click(page, 'Apply filters');
  await page.locator('.chips').waitFor();
  await click(page, 'Next →');
  await page.getByText(/Page 2/).waitFor();
  assert.equal(calls.at(-1).params.get('domain'), 'example.org');
  await page.goBack();
  await page.getByText(/Page 1/).waitFor();
  await page.keyboard.press('j');
  await page.keyboard.press('j');
  assert.match(await page.locator(':focus').innerText(), /Building/);
  await page.keyboard.press('k');
  await capture(page, 'results');
  await page.keyboard.press('/');
  assert.equal(await field(page).evaluate(el => el === document.activeElement), true);
  await click(page, 'Shortcuts');
  await capture(page, 'shortcuts');
  await page.keyboard.press('Escape');
  await click(page, 'Save search');
  await click(page, 'Bookmark');
  await click(page, 'Bookmark');
  await page.getByText('Already saved').waitFor();
  await click(page, 'Saved and recent');
  await capture(page, 'library');
  await click(page, 'Rename');
  await page.getByLabel('New name').fill('Design guide');
  await click(page, 'Save');
  await page.getByText('Design guide').waitFor();
  await page.keyboard.press('Escape');
  await page.reload();
  await click(page, 'Saved and recent');
  await page.getByText('Design guide').waitFor();
  await click(page, 'Remove');
  await click(page, 'Clear all recent');
  await page.locator('.library').getByText('No items yet.').waitFor();
  assert.equal(await page.locator('.library .entry').count(), 1);
  await page.locator('.library').getByRole('button', { name: 'hearth', exact: true }).click();
  await page.locator('.chips').waitFor();
  assert.equal(calls.at(-1).params.get('mode'), 'local');
  await click(page, 'Report');
  await page.getByRole('combobox', { name: 'Category', exact: true }).selectOption('broken');
  await page.getByLabel('Optional comment').fill('The link leads to a missing page.');
  await capture(page, 'report');
  const sent = page.waitForRequest('**/api/reports');
  await click(page, 'Send report');
  assert.deepEqual((await sent).postDataJSON(), { url: 'https://guide.example.org/identity',
    category: 'broken', comment: 'The link leads to a missing page.' });
  await page.getByText('Report sent').waitFor();
  await page.goto(address + '/#/admin');
  await page.getByLabel('Admin token').fill(token);
  await click(page, 'Connect');
  await click(page, 'Review reports');
  await button(page, 'Resolve').waitFor();
  await capture(page, 'moderation');
  await click(page, 'Resolve');
  await page.locator('.entry').getByText('Resolved', { exact: true }).waitFor();
  page.once('dialog', dialog => dialog.accept());
  await click(page, 'Delete');
  await page.getByText(/No reports/).waitFor();
});

test('mobile gallery and long right-to-left labels', async t => {
  const page = await open(t, '/', { viewport: { width: 360, height: 800 }, colorScheme: 'dark', hasTouch: true });
  await fixtures(page);
  let loads = 0;
  await page.route('https://media.example.org/**', route => {
    loads++;
    return route.fulfill({ path: join(api, 'wwwroot/icon.png'), contentType: 'image/png' });
  });
  await click(page, 'Images');
  await search(page, 'hearth');
  await page.locator('article .title').first().click();
  await page.keyboard.press('ArrowRight');
  await page.locator('dialog h2').getByText('Building the search interface').waitFor();
  assert.equal(loads, 0);
  await page.locator('.gallery').getByText('Load external thumbnails').click();
  await page.locator('.gallery img').evaluate(img => img.decode());
  await capture(page, 'gallery');
  await page.keyboard.press('Escape');
  await click(page, 'Videos');
  await page.locator('article .title').first().click();
  await button(page, 'Load video from external site').waitFor();
  await capture(page, 'video');
  const gallery = page.locator('.gallery');
  await gallery.dispatchEvent('touchstart', { touches: [{ identifier: 1, clientX: 250, clientY: 80 }] });
  await gallery.dispatchEvent('touchend', { changedTouches: [{ identifier: 1, clientX: 40, clientY: 80 }] });
  await page.getByText('Preview unavailable.', { exact: false }).waitFor();
  await page.keyboard.press('Escape');
  await page.getByText('Preferences', { exact: true }).click();
  await capture(page, 'mobile-preferences');
  await page.getByLabel('Interface language').selectOption('fr-FR');
  await page.getByText('Préférences de recherche').waitFor();
  await capture(page, 'french');
  await page.getByLabel('Langue de l’interface').selectOption('ar-XB');
  await page.reload();
  await page.locator('html[dir=rtl] h1').waitFor();
  await capture(page, 'rtl');
  await page.goto(address + '/#/admin');
  await page.locator('hearth-admin').waitFor();
  await capture(page, 'rtl-admin');
  await page.setViewportSize({ width: 320, height: 720 });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
});

test('saved providers never grant consent and a shared URL starts locally', async t => {
  const page = await open(t);
  const calls = await fixtures(page);
  let engines = [{ name: 'Atlas', web: 'atlas' }, { name: 'Beacon', web: 'beacon' }];
  await page.route('**/api/settings', route => route.fulfill({ json: {
    engines, gateway: 'gateway.example.org', maximumQueryLength: 256, source: '/'
  } }));
  await page.reload();
  await page.locator('[routerlink="/"] .pref-link, a.pref-link[routerlink="/"]').click();
  const source = page.getByLabel('web source', { exact: true });
  await source.selectOption('live');
  await page.getByLabel('web provider').selectOption('Beacon');
  await capture(page, 'providers');
  await page.reload();
  await page.getByText('← Back to search').click();
  await page.getByText(/Search will send your query to Beacon/).waitFor();
  await field(page).fill('hearth');
  await page.keyboard.press('Enter');
  await page.getByRole('dialog').getByText('Beacon').waitFor();
  await capture(page, 'consent');
  await click(page, 'Cancel');
  assert.equal(calls.length, 0);
  await page.getByLabel('Source', { exact: true }).selectOption('live');
  await page.getByLabel('Engine').selectOption('Beacon');
  await click(page, 'Run search');
  await click(page, 'Allow and search');
  await page.locator('.count').waitFor();
  assert.equal(calls.at(-1).engine, 'Beacon');
  await page.reload();
  await page.locator('.count').waitFor();
  assert.equal(calls.at(-1).params.get('mode'), 'local');
  assert.equal(calls.at(-1).engine, undefined);
  await page.locator('[routerlink="/"] .pref-link, a.pref-link[routerlink="/"]').click();
  await click(page, 'Reset preferences');
  await page.getByRole('status').filter({hasText:'Preferences reset'}).waitFor();
  await until('source reset', async () => await source.inputValue() === 'local');
  await source.selectOption('blended');
  engines = [];
  await page.reload();
  await page.getByText('← Back to search').click();
  await page.locator('.count').waitFor();
  assert.equal(await page.getByLabel('Source', { exact: true }).count(), 0);
  assert.equal(calls.at(-1).params.get('mode'), 'local');
});

const suggested = ['wood stove', 'wood fire', 'wood smoke'];
async function suggest(page) {
  const requests = [];
  await page.route('**/api/autocomplete?*', route => {
    const url = new URL(route.request().url());
    requests.push({ query: url.search, body: route.request().postData() });
    return route.fulfill({ json: suggested });
  });
  const order = async () => {
    await field(page).fill('');
    await field(page).fill('wood ');
    await page.getByRole('option').first().waitFor();
    const found = await page.getByRole('option').allInnerTexts();
    await page.keyboard.press('Escape');
    return found.map(text => text.trim());
  };
  return { requests, order };
}
const recording = page => page.getByLabel('Record recent searches');
const ordering = page => page.getByLabel('Personalise suggestions');
const personal = ['wood smoke', 'wood stove', 'wood fire'];

test('recent searches order suggestions only by choice, on this device, until disabled or deleted', async t => {
  const page = await open(t);
  await fixtures(page);
  const { requests, order } = await suggest(page);
  const preferences = () => page.getByRole('link', { name: 'Preferences' }).click();
  const back = () => page.getByText('← Back to search').click();

  await preferences();
  await ordering(page).and(page.locator(':disabled')).waitFor();
  await recording(page).check();
  assert.equal(await ordering(page).isChecked(), false);
  await back();
  await search(page, 'wood smoke');
  assert.deepEqual(await order(), suggested, 'recording alone must not change suggestions');

  await preferences();
  await ordering(page).focus();
  await page.keyboard.press('Space');
  await capture(page, 'preferences-personal');
  await back();
  assert.deepEqual(await order(), personal);
  await page.reload();
  assert.deepEqual(await order(), personal, 'the choice survives a reload');

  await preferences();
  await page.getByLabel('SafeSearch').uncheck();
  await back();
  assert.deepEqual(await order(), personal);
  await preferences();
  await page.getByLabel('SafeSearch').check();
  await back();

  await click(page, 'Saved and recent');
  await click(page, 'Clear all recent');
  await page.keyboard.press('Escape');
  assert.deepEqual(await order(), suggested, 'deleted searches have no influence');

  await search(page, 'wood smoke');
  assert.deepEqual(await order(), personal);
  await preferences();
  await recording(page).uncheck();
  await ordering(page).and(page.locator(':disabled')).waitFor();
  await recording(page).check();
  assert.equal(await ordering(page).isChecked(), false, 'recording again needs a new choice');
  await back();
  assert.deepEqual(await order(), suggested);

  for (const { query, body } of requests) {
    assert.match(query, /^\?q=wood(%20|\+)&safeSearch=(true|false)$/);
    assert.equal(body, null);
  }
});

test('the ordering preference fits narrow screens in both themes', async t => {
  for (const colorScheme of ['light', 'dark']) {
    const page = await open(t, '/#/?view=preferences', { colorScheme, viewport: { width: 360, height: 740 } });
    await recording(page).check();
    await ordering(page).check();
    await capture(page, 'preferences-personal-' + colorScheme);
  }
});

test('blocked storage leaves suggestions in server order', async t => {
  const page = await open(t);
  await fixtures(page);
  const { order } = await suggest(page);
  await page.evaluate(() => {
    localStorage.setItem('hearth.remember', 'true');
    localStorage.setItem('hearth.personal', 'true');
  });
  await page.addInitScript(() => Object.defineProperty(window, 'localStorage', {
    get() { throw new Error('Blocked'); }
  }));
  await page.reload();
  await page.getByText(/Device storage unavailable/).waitFor();
  await search(page, 'wood smoke');
  assert.deepEqual(await order(), suggested);
});

test('an empty index is distinguished from a search without matches', async t => {
  const page = await open(t);
  await search(page, 'hearth');
  await page.getByText(/Your index is empty/).waitFor();
  await page.route('**/api/index/status', route => route.fulfill({ json: { checkpoint: 4, pending: 0 } }));
  await search(page, 'oven');
  await page.getByText(/Try fewer words/).waitFor();
  assert.equal(await page.getByText(/Your index is empty/).count(), 0);
});

test('blocked storage still permits searching and disabled keys leave focus alone', async t => {
  const page = await open(t);
  await fixtures(page);
  await page.addInitScript(() => Object.defineProperty(window, 'localStorage', {
    get() { throw new Error('Blocked'); }
  }));
  await page.reload();
  await page.getByText(/Device storage unavailable/).waitFor();
  await page.locator('[routerlink="/"] .pref-link, a.pref-link[routerlink="/"]').click();
  await page.getByLabel('Single-key shortcuts').uncheck();
  await page.getByText('← Back to search').click();
  await search(page, 'hearth');
  await page.locator('.count').waitFor();
  await page.keyboard.press('j');
  assert.equal(await page.locator('article :focus').count(), 0);
});

test('reject invalid filters, unauthorised moderation, oversized comments and bursts', async () => {
  for (const suffix of ['from=2026-01-02&to=2026-01-01', 'domain=bad/path', 'language=1', 'from=invalid'])
    assert.equal((await fetch(address + '/api/search?q=test&' + suffix)).status, 400);
  assert.equal((await fetch(address + '/api/search?q=test&domain=guide.example.org&language=en&from=2026-01-01')).status, 200);
  const path = address + '/api/reports';
  assert.equal((await fetch(path)).status, 401);
  const post = body => fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ url: 'https://example.org/', category: 'unsafe', ...body }) });
  assert.equal((await post({ comment: 'a'.repeat(501) })).status, 400);
  assert.equal((await post({ comment: 'a'.repeat(9000) })).status, 413);
  assert.equal((await post({ url: 'https://user:secret@example.org/' })).status, 400);
  for (let i = 0; i < 10; i++) await post({ category: 'other' });
  assert.equal((await post({})).status, 429);
});
