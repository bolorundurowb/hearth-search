// Runs the built API and interface in an installed Chromium browser against a local test site.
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
const guides = 12;
const api = join(import.meta.dirname, '../../src/HearthSearch.Api');
const data = mkdtempSync(join(tmpdir(), 'hearth-browser-'));
const logs = [];
let site, server, browser, address, seed;

const guideLinks = Array.from({ length: guides }, (_, i) => `<a href="/guide-${i}">${i}</a>`).join('');
const pages = {
  '/': ['Stove index', `<p>Start here.</p>${guideLinks}<a href="/gallery">Gallery</a><a href="/manual.pdf">Manual</a>`],
  '/gallery': [
    'Gallery',
    `<p>Pictures of kilns.</p><img src="/clay.png" alt="Clay kiln at dusk" width="40" height="30">
    <video src="/firing.mp4" title="Firing the kiln"></video>`,
  ],
  '/manual.pdf': ['Service manual', '<p>Chimney sweeping for every bread oven.</p>'],
};
for (let i = 0; i < guides; i++)
  pages[`/guide-${i}`] = [
    `Bread oven guide ${i}`,
    `<p>Bread oven notes. ${i ? 'Use dry birch logs.' : 'Use seasoned oak &lt;b&gt;planks&lt;/b&gt;.'}</p>`,
  ];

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
const total = async (q) =>
  (await (await fetch(`${address}/api/search?${new URLSearchParams({ q })}`)).json()).total;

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
const titles = (page) => page.locator('article .title').allInnerTexts();

before(async () => {
  site = createServer((request, response) => {
    const found = pages[request.url];
    response.writeHead(found ? 200 : 404, { 'Content-Type': 'text/html; charset=utf-8' });
    response.end(
      found
        ? `<!doctype html><html lang="en"><title>${found[0]}</title><h1>${found[0]}</h1>${found[1]}</html>`
        : '',
    );
  });
  seed = `http://127.0.0.1:${await listening(site)}/`;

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
      Browser__Users__0__Name: 'Ada',
      Browser__Users__0__Key: 'reader-0123456789abcdef0123456789abcdef',
      Browser__Users__0__Role: 'search-only',
      Browser__Users__1__Name: 'Ola',
      Browser__Users__1__Key: 'operator-0123456789abcdef0123456789abcdef',
      Browser__Users__1__Role: 'operator',
      Browser__SearchAnalytics: 'true',
      Browser__ClickMetrics: 'true',
      Browser__AllowForwarding: 'true',
      Browser__Gateway: 'https://gateway.example',
      Browser__Engines__0__Name: 'Example',
      Browser__Engines__0__Web: 'example',
      Browser__Engines__0__Images: 'example images',
      Database__Path: join(data, 'hearth.db'),
      Indexing__Path: join(data, 'index'),
      Crawling__AllowedInternalHosts__0: '127.0.0.1',
      Crawling__PerHostMinimumDelay: '00:00:00.0010000',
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
  site?.close();
  rmSync(data, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
});

const shot = async (page, name) => {
  await page.evaluate(() => document.fonts.ready);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, name);
  if (process.env.HEARTH_SCREENSHOTS)
    await page.screenshot({ path: join(process.env.HEARTH_SCREENSHOTS, name + '.png'), fullPage: true });
};
const click = async (page, name) => {
  if (['Sites','Search index','Operations','Analytics','Providers','Settings','System','Overview'].includes(name) && await page.locator('.menu').isVisible())
    await page.locator('.menu').click();
  await page.getByRole('button', { name, exact: true }).click();
};

test('an administrator crawls a site and follows its progress', async (t) => {
  const page = await open(t);
  await page.getByRole('link', {name:'Administration'}).click();
  await page.getByRole('heading', { name: 'Administration' }).waitFor();
  await shot(page, 'connect');
  await page.getByLabel('Admin token').fill('wrong');
  await click(page, 'Connect');
  await page.getByText(/Access denied/).waitFor();
  await page.getByLabel('Admin token').fill(token);
  const connected = page.waitForResponse('**/api/crawl?*');
  await click(page, 'Connect');
  const response = await connected;
  assert.equal(response.status(), 200, logs.slice(-5).join(''));
  await page.getByText('Make your first page searchable').waitFor();
  assert.equal(await page.getByText(/Access denied/).count(), 0);
  await shot(page, 'setup');
  await click(page, 'Skip setup');
  await click(page, 'Resume setup');
  await click(page, 'Set up first crawl');
  await page.getByLabel('Starting URL', { exact: true }).fill(seed);
  await page.getByText('Crawl limits and scope').click();
  await page.getByLabel('Exclude path prefixes').fill('/private/');
  await page.getByLabel('Test URL').fill(seed + 'private/notes');
  await click(page, 'Preview match');
  await page.getByText('Excluded or outside the site scope.').waitFor();
  await shot(page, 'add-site');
  await click(page, 'Start crawl');
  await page.getByText('Site schedule').waitFor();
  await page.getByText('Public web').waitFor();
  await page.getByText(/\/ 10000 pages · No depth limit/).waitFor();
  await until(
    'all pages to be searchable',
    async () => (await total('oven')) === guides + 1 && (await total('kilns')) === 1,
  );
  await click(page, 'Update status');
  await page.getByText(/First page searchable/).waitFor();
  await page.getByText('Scheduled for later · 15').waitFor();
  await shot(page, 'progress');
  page.once('dialog', dialog => dialog.accept());
  await click(page, 'Pause');
  await page.getByText('paused', { exact: true }).waitFor();
  await shot(page, 'paused');
  await click(page, 'Edit schedule');
  await page.getByLabel('Repeat').selectOption({label:'Every 24 hours'});
  await page.getByLabel('Exclude path prefixes').fill('/private/\n/account/');
  await shot(page, 'edit');
  await click(page, 'Save schedule');
  await page.getByText('Every 24 hours').waitFor();
  page.once('dialog', dialog => dialog.accept());
  await click(page, 'Resume');
  await page.getByText('Scheduled', { exact:true }).waitFor();
  await click(page, '+ Add site');
  await page.getByLabel('Starting URL', { exact: true }).fill(seed);
  await click(page, 'Start crawl');
  await page.getByText(/already belongs to an active job/).waitFor();
  await page.getByText('Every 24 hours').waitFor();
  await click(page, 'Sites');
  await page.getByLabel('Site host').fill('127.0.0.1');
  await page.getByRole('combobox', {name:'State', exact:true}).selectOption('running');
  await click(page, 'Filter');
  await page.locator('button.item').first().waitFor();
  await shot(page, 'jobs');
  await click(page, 'Search index');
  await shot(page, 'index');
  await click(page, 'Overview');
  await page.locator('button.item').first().waitFor();
  await shot(page, 'overview');
  await page.route('**/api/crawl?*', r => r.fulfill({status:503}));
  await click(page, 'Update status');
  await page.getByText(/Stale data/).waitFor();
  await shot(page, 'stale');
});

test('web, image and video searches show their own results', async (t) => {
  const page = await open(t);
  await search(page, 'bread oven');
  assert.match(await page.locator('.count').innerText(), new RegExp(`^${guides + 1} results .* Page 1`));
  assert.equal(await page.locator('article').count(), 10);
  assert.ok((await page.locator('article mark').count()) > 0);

  await page.getByRole('button', { name: 'Next →' }).click();
  await page.getByText(/Page 2/).waitFor();
  assert.equal(await page.locator('article').count(), guides + 1 - 10);
  assert.equal(await page.getByRole('button', { name: 'Next →' }).count(), 0);
  await page.goBack();
  await page.getByText(/Page 1/).waitFor();

  await search(page, 'kiln');
  await page.getByRole('button', { name: 'Images' }).click();
  await page.getByRole('button', { name: 'Clay kiln at dusk' }).click();
  const preview = page.getByRole('dialog', { name: 'Media preview' });
  assert.equal(await preview.getByRole('link', { name: 'Visit page' }).getAttribute('href'), seed + 'gallery');
  assert.equal(await preview.getByRole('link', { name: 'Open original' }).getAttribute('href'), seed + 'clay.png');
  assert.equal(await page.locator('article img, dialog img').count(), 0, 'previews must wait for consent');
  await page.keyboard.press('Escape');
  await preview.waitFor({ state: 'hidden' });

  await page.getByRole('button', { name: 'Videos' }).click();
  await page.getByRole('button', { name: 'Firing the kiln' }).waitFor();
});

test('query operators narrow the results and page text is never run as markup', async (t) => {
  const page = await open(t);
  await search(page, 'oven filetype:pdf');
  assert.deepEqual(await titles(page), ['Service manual']);
  await search(page, '"bread oven" -birch -filetype:pdf');
  assert.deepEqual(await titles(page), ['Bread oven guide 0']);
  await search(page, 'seasoned planks');
  assert.match(await page.locator('article p').innerText(), /<b>planks<\/b>/);
  assert.equal(await page.locator('article p b').count(), 0);
  await search(page, 'oven site:example.org');
  await page.getByText('No matches.').waitFor();
});

test('the keyboard alone reaches search, suggestions and dialogs', async (t) => {
  const page = await open(t);
  const input = field(page);
  await page.keyboard.press('/');
  assert.equal(await input.evaluate((element) => element === document.activeElement), true);
  await page.keyboard.type('servi');
  await page.getByRole('option', { name: 'Service manual' }).waitFor();
  assert.equal(await input.getAttribute('aria-expanded'), 'true');
  await page.keyboard.press('ArrowDown');
  const active = await input.getAttribute('aria-activedescendant');
  assert.equal(await page.locator('#' + active).getAttribute('aria-selected'), 'true');
  await page.keyboard.press('Escape');
  await page.locator('[role=combobox][aria-expanded=false]').waitFor();

  await page.keyboard.type('c');
  await page.getByRole('option', { name: 'Service manual' }).waitFor();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Enter');
  await page.getByRole('link', { name: 'Service manual' }).waitFor();

  await page.getByRole('link', { name: 'Preferences' }).click();
  await page.getByRole('heading',{name:'Search preferences'}).waitFor();
  await page.getByRole('button', {name:'Saved and recent'}).focus();
  await page.keyboard.press('Enter');
  await page.getByRole('dialog').waitFor();
  await page.keyboard.press('Escape');
  assert.equal(await page.evaluate(() => document.activeElement.textContent.trim()), 'Saved and recent');
});

test('failures are announced and can be retried', async (t) => {
  const page = await open(t);
  let failing = true;
  await page.route('**/api/search?*', (route) => (failing ? route.fulfill({ status: 503 }) : route.continue()));
  await search(page, 'oven');
  assert.match(await page.getByRole('alert').innerText(), /Search unavailable/);
  failing = false;
  await page.getByRole('button', { name: 'Try again' }).click();
  await page.locator('article').first().waitFor();
  assert.equal(await page.getByRole('alert').count(), 0);

  await page.goto(address + '/#/?q=oven&page=101');
  await page.getByText('Check your query and page number.').waitFor();
});

test('the header reports the index state', async (t) => {
  const page = await open(t);
  let status;
  await page.route('**/api/index/status', (route) =>
    status ? route.fulfill({ json: status }) : route.fulfill({ status: 500 }),
  );
  for (const [next, text] of [
    [{ rebuilding: true, pending: 5 }, 'Index rebuilding'],
    [{ rebuilding: false, pending: 5 }, 'Updating index'],
    [{ rebuilding: false, pending: 0 }, 'Local index ready'],
    [null, 'Status unavailable'],
  ]) {
    status = next;
    await page.reload();
    await page.getByText(text).waitFor();
  }
});

test('external searches need an explicit choice that a shared link cannot make', async (t) => {
  const page = await open(t);
  const requests = [];
  await page.route('**/api/settings', async (route) => {
    const settings = await (await route.fetch()).json();
    const engines = [{ name: 'Example', web: 'example' }];
    await route.fulfill({ json: { ...settings, gateway: 'gateway.example', engines } });
  });
  await page.route('**/api/search?*', (route) => {
    const mode = new URL(route.request().url()).searchParams.get('mode');
    requests.push([mode, route.request().headers()['x-hearth-forward']]);
    return route.fulfill({
      headers: mode === 'local' ? {} : { 'X-Hearth-Fallback': 'local' },
      json: { results: [], total: 0, totalIsCapped: false, hasMore: false, tookMs: 1 },
    });
  });
  await page.goto(address + '/#/?q=oven&mode=live&engine=Example');
  await page.reload();
  await page.locator('.count').waitFor();
  assert.deepEqual(requests.at(-1), ['local', undefined]);

  await page.getByLabel('Source', { exact: true }).selectOption('live');
  await page.getByText('Search will send your query to Example via gateway.example.').waitFor();
  await page.getByRole('button', { name: 'Run search' }).click();
  await page.getByRole('button', { name: 'Allow and search' }).click();
  await page.getByText('External search unavailable. Showing local results only.').waitFor();
  assert.deepEqual(requests.at(-1), ['live', 'Example']);
});

test('theme and SafeSearch choices survive a reload', async (t) => {
  const background = (page) => page.evaluate(() => getComputedStyle(document.body).backgroundColor);
  const page = await open(t, '/', { colorScheme: 'light' });
  const light = await background(page);
  await page.getByRole('button', { name: 'Change theme, currently system' }).click();
  await page.getByRole('button', { name: 'Dark' }).click();
  const dark = await background(page);
  assert.notEqual(dark, light);
  await page.getByRole('link', { name: 'Preferences' }).click();
  await page.getByLabel('SafeSearch').uncheck();
  await page.reload();
  await page.getByRole('button', { name: 'Change theme, currently dark' }).waitFor();
  assert.equal(await background(page), dark);
  assert.equal(await page.getByLabel('SafeSearch').isChecked(), false);

  const system = await open(t, '/', { colorScheme: 'dark' });
  assert.equal(await background(system), dark);
});

test('management is protected, hides error details and reconciles cancellation races', async t => {
  const endpoint = address + '/api/crawl';
  const headers = { Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' };
  const post = body => fetch(endpoint, { method: 'POST', headers, body: JSON.stringify(body) });
  assert.equal((await fetch(endpoint)).status, 401);
  assert.equal((await fetch(endpoint + '?page=0', { headers })).status, 400);
  assert.equal((await post({ seed, intervalHours: 0 })).status, 400);
  assert.equal((await post({ seed, exclusions: ['/'] })).status, 400);
  const schedule = { seed: seed + 'missing', intervalHours: 12 };
  const job = await (await post(schedule)).json();
  assert.equal((await (await post(schedule)).json()).id, job.id);
  const path = endpoint + '/' + job.id;
  assert.equal((await fetch(path + '/progress')).status, 401);
  assert.equal((await fetch(path + '/pause', { method: 'POST' })).status, 401);
  await until('a failed visit', async () => {
    const response = await fetch(path + '/progress', { headers });
    const progress = await response.json();
    if (!progress.failures.length) return false;
    assert.deepEqual(Object.keys(progress.failures[0]).sort(), ['host','jobId','occurred','reason']);
    return true;
  });

  const page = await open(t, '/#/admin');
  await page.getByLabel('Admin token').fill(token);
  await click(page, 'Connect');
  await page.getByText(/The page could not be fetched/).first().waitFor();
  await shot(page, 'failures');
  await page.getByText(/The page could not be fetched/).first().click();
  await page.getByRole('heading', { name: 'Failure details' }).waitFor();
  assert.equal(await page.locator('dt', { hasText: 'Last success' }).locator('+ dd').innerText(), 'None');
  await shot(page, 'failed-visit');
  const cancel = () => fetch(path + '/cancel', { method:'POST', headers });
  const responses = await Promise.all([cancel(), cancel()]);
  assert.deepEqual(responses.map(r => r.status).sort(), [204, 409]);
  await click(page, 'Update status');
  await page.getByText('cancelled', { exact:true }).waitFor();
  await shot(page, 'cancelled');
  await click(page, 'Disconnect');
  assert.equal(await page.getByLabel('Admin token').inputValue(), '');
  await page.route('**/api/crawl?*', route => route.fulfill({status:503}));
  await page.getByLabel('Admin token').fill(token);
  await click(page, 'Connect');
  await page.getByText(/Service unavailable/).waitFor();
  await shot(page, 'unavailable');
});

test('administration keeps its session, page addresses and unsaved changes', async t => {
  const configuration = address + '/api/configuration';
  assert.equal((await fetch(configuration)).status, 401);
  const settings = await (await fetch(configuration, { headers: { Authorization: 'Bearer ' + token } })).text();
  assert.match(settings, /perHostConcurrency/);
  assert.equal(settings.includes(token), false);

  const page = await open(t, '/#/admin?view=Settings');
  await page.getByLabel('Admin token').fill(token);
  await click(page, 'Connect');
  await page.getByRole('heading', { name: 'Instance settings' }).waitFor();
  const pages = page.getByLabel('Site pages', { exact: true });
  await pages.fill('0');
  await pages.press('Enter');
  assert.equal(await pages.evaluate(input => input.validity.rangeUnderflow), true);
  await pages.fill('42');
  await pages.press('Enter');
  await page.getByText('Defaults saved for new crawls.').waitFor();
  await click(page, 'System');
  await click(page, 'Settings');
  await page.locator('input[name=sitePages]').waitFor();
  assert.equal(await pages.inputValue(), '42');
  page.once('dialog', dialog => dialog.accept());
  await page.getByRole('button', { name: 'Reset defaults' }).press('Enter');
  await page.getByText('Deployment defaults restored.').waitFor();
  assert.equal(await pages.inputValue(), '100');
  await page.locator('.top a').click();
  await page.getByRole('link', { name: 'Administration' }).click();
  await page.getByText('Recent sites').waitFor();

  await click(page, 'Sites');
  await page.getByRole('heading', { name: 'Sites' }).waitFor();
  await click(page, '+ Add site');
  const start = page.getByLabel('Starting URL', { exact: true });
  await start.fill('https://example.org/');
  page.once('dialog', dialog => dialog.dismiss());
  await click(page, 'Search index');
  assert.equal(await start.inputValue(), 'https://example.org/');
  page.once('dialog', dialog => dialog.dismiss());
  await page.goBack();
  await page.waitForURL(/view=Add%20site/);
  assert.equal(await start.inputValue(), 'https://example.org/');
  page.once('dialog', dialog => dialog.accept());
  await click(page, 'Sites');
  await page.getByRole('heading', { name: 'Sites' }).waitFor();
  await page.reload();
  await page.getByLabel('Admin token').waitFor();
});

// Covers WCAG success criterion 1.4.3 (text contrast), alternative text and unique identifiers.
const audit = () => {
  const canvas = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
  const rgba = (colour) => {
    canvas.clearRect(0, 0, 1, 1);
    canvas.fillStyle = colour;
    canvas.fillRect(0, 0, 1, 1);
    const [r, g, b, a] = canvas.getImageData(0, 0, 1, 1).data;
    return [r, g, b, a / 255];
  };
  const over = (top, bottom) => bottom.map((value, i) => top[i] * top[3] + value * (1 - top[3]));
  const luminance = (colour) =>
    colour
      .map((value) => value / 255)
      .map((value) => (value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4))
      .reduce((sum, value, i) => sum + value * [0.2126, 0.7152, 0.0722][i], 0);
  const background = (element) => {
    const layers = [];
    for (let current = element; current; current = current.parentElement) {
      layers.push(rgba(getComputedStyle(current).backgroundColor));
      if (layers.at(-1)[3] === 1) break;
    }
    return layers.reduceRight((below, layer) => over(layer, below), [255, 255, 255]);
  };
  const problems = [];
  const compare = (element, colour, text) => {
    const style = getComputedStyle(element);
    const behind = background(element);
    const [low, high] = [luminance(over(rgba(colour), behind)), luminance(behind)].sort((a, b) => a - b);
    const ratio = (high + 0.05) / (low + 0.05);
    const size = parseFloat(style.fontSize);
    const large = size >= 24 || (size >= 18.66 && Number(style.fontWeight) >= 700);
    if (ratio < (large ? 3 : 4.5)) problems.push(`contrast ${ratio.toFixed(2)}: ${text.trim().slice(0, 40)}`);
  };
  const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
  while (walker.nextNode()) {
    const element = walker.currentNode.parentElement;
    if (walker.currentNode.data.trim() && element.checkVisibility() && !element.closest(':disabled, script, style'))
      compare(element, getComputedStyle(element).color, walker.currentNode.data);
  }
  for (const input of document.querySelectorAll('input[placeholder]'))
    if (input.checkVisibility() && !input.value)
      compare(input, getComputedStyle(input, '::placeholder').color, input.placeholder);
  for (const image of document.images)
    if (!image.hasAttribute('alt')) problems.push('image without alternative text: ' + image.src);
  const ids = [...document.querySelectorAll('[id]')].map((element) => element.id);
  for (const id of new Set(ids.filter((value, i) => ids.indexOf(value) !== i))) problems.push('duplicate id: ' + id);
  return problems;
};

// Covers WCAG success criterion 4.1.2, using the names that Chromium gives to assistive technology.
const unnamed = async (page) => {
  const controls = 'button link textbox combobox checkbox spinbutton option dialog listbox navigation'.split(' ');
  const session = await page.context().newCDPSession(page);
  const { nodes } = await session.send('Accessibility.getFullAXTree');
  await session.detach();
  return nodes
    .filter((node) => !node.ignored && controls.includes(node.role?.value) && !node.name?.value?.trim())
    .map((node) => 'no accessible name: ' + node.role.value);
};

for (const colorScheme of ['light', 'dark'])
  for (const width of [1280, 360])
    test(`views are readable and labelled in ${colorScheme} at ${width} pixels`, async (t) => {
      const page = await open(t, '/', { colorScheme, viewport: { width, height: 740 } });
      const check = async (view) => {
        assert.deepEqual([...(await page.evaluate(audit)), ...(await unnamed(page))], [], view);
        const overflow = await page.evaluate(
          () => document.documentElement.scrollWidth - document.documentElement.clientWidth,
        );
        assert.ok(overflow <= 0, `${view} scrolls sideways by ${overflow} pixels`);
      };
      await check('home');
      await page.getByRole('button', { name: 'Sign in', exact: true }).press('Enter');
      await page.getByLabel('Account name').waitFor();
      await check('sign in');
      await page.getByRole('button', { name: 'Continue anonymously' }).press('Enter');
      await page.getByRole('link', { name: 'Preferences' }).click();
      await page.getByRole('heading', { name: 'Search preferences' }).waitFor();
      await check('preferences');
      await page.getByText('Privacy', {exact:true}).click();
      await check('privacy');
      await page.getByRole('link', { name: '← Back to search' }).click();
      await page.getByRole('button', { name: /Change theme, currently/ }).click();
      await check('Appearance');
      await page.keyboard.press('Escape');
      for (const name of ['Filters', 'Shortcuts', 'Saved and recent']) {
        await page.getByRole('button', { name, exact: true }).click();
        await check(name);
        await page.keyboard.press('Escape');
      }
      await field(page).fill('bre');
      await page.getByRole('option').first().waitFor();
      await page.keyboard.press('ArrowDown');
      await check('suggestions');
      await search(page, 'bread oven');
      await check('web results');
      await page.getByRole('button', { name: 'Report', exact: true }).first().click();
      await check('report preview');
      await page.keyboard.press('Escape');
      await search(page, 'kiln');
      await page.getByRole('button', { name: 'Images' }).click();
      await page.getByRole('button', { name: 'Clay kiln at dusk' }).click();
      await check('image preview');
      await page.goto(address + '/#/admin');
      await page.getByRole('heading', { name: 'Administration' }).waitFor();
      await check('administration');
      await page.getByLabel('Admin token').fill(token);
      await page.keyboard.press('Enter');
      await page.getByText('Recent sites').waitFor();
      await check('dashboard');
      if (width === 360 && colorScheme === 'dark') await shot(page, 'mobile-overview');
      await click(page, 'Sites');
      await check('jobs');
      await page.locator('button.item').filter({hasText:/Scheduled|running/}).first().click();
      await page.getByText('Site schedule').waitFor();
      await check('job progress');
      if (width === 360 && colorScheme === 'dark') await shot(page, 'mobile-job');
      await click(page, 'Edit schedule');
      await check('site schedule');
      if (width === 360 && colorScheme === 'dark') await shot(page, 'mobile-schedule');
      await click(page, 'Search index');
      await page.getByLabel('Document URL').fill(seed);
      await click(page, 'Inspect URL');
      await page.getByText('Canonical URL').waitFor();
      await check('index health');
      await click(page, 'Operations');
      await page.getByRole('heading', { name: 'Audit trail' }).waitFor();
      await check('operator alerts and audit trail');
      await click(page, 'Analytics');
      await page.getByRole('heading', { name: 'Daily totals' }).waitFor();
      await check('analytics');
      await shot(page, `analytics-${colorScheme}-${width}`);
      await click(page,'Providers');
      await page.getByRole('button', { name: 'Disable Example' }).waitFor();
      await check('external providers');
      await click(page,'Settings');
      await page.locator('summary').first().click();
      await check('instance settings');
      await click(page,'System');
      await page.getByText('database',{exact:true}).click();
      await check('system');
    });

test('operators review and delete search totals by keyboard', async t => {
  const endpoint = address + '/api/analytics';
  const headers = { Authorization: 'Bearer ' + token };
  assert.equal((await fetch(endpoint)).status, 401);
  await total('unmatchable-private-words');
  const page = await open(t, '/#/admin?view=Analytics');
  await page.getByLabel('Admin token').fill(token);
  await click(page, 'Connect');
  await page.getByRole('heading', { name: 'Daily totals' }).waitFor();
  assert.equal((await page.locator('.content').innerText()).includes('unmatchable'), false);
  const period = page.getByLabel('Period');
  assert.deepEqual(await period.locator('option').allInnerTexts(), ['Today', 'Last 7 days', 'Last 30 days']);
  const loaded = page.waitForResponse(/analytics\?days=30/);
  await period.selectOption('Last 30 days');
  await loaded;
  const remove = page.getByRole('button', { name: 'Delete all totals' });
  page.once('dialog', dialog => dialog.dismiss());
  await remove.press('Enter');
  assert.notEqual((await (await fetch(endpoint, { headers })).json()).total.searches, 0);
  page.once('dialog', dialog => dialog.accept());
  await remove.press('Enter');
  await page.getByText('No searches recorded in this period.').waitFor();
  assert.equal((await (await fetch(endpoint, { headers })).json()).total.searches, 0);

  const report = { enabled: false, clickMetrics: false, retentionDays: 30, total: { searches: 0 }, days: [] };
  await page.route('**/api/analytics?*', route => route.fulfill({ json: report }));
  await click(page, 'Refresh analytics');
  await page.getByText('Browser__SearchAnalytics=true').waitFor();
  await page.getByText('Browser__ClickMetrics=true').waitFor();
  await page.route('**/api/analytics?*', route => route.fulfill({ status: 503 }));
  await click(page, 'Refresh analytics');
  await page.getByText('Search analytics unavailable. Refresh to try again.').waitFor();
});

test('operators disable and restore only approved providers by keyboard', async t => {
  const page = await open(t, '/#/admin?view=Providers');
  await page.getByLabel('Admin token').fill(token);
  await click(page, 'Connect');
  const settings = async () => (await fetch(address + '/api/settings')).json();
  await page.getByRole('button', { name: 'Disable Example' }).press('Enter');
  const enable = page.getByRole('button', { name: 'Enable Example' });
  await enable.waitFor();
  assert.deepEqual((await settings()).engines, []);
  page.once('dialog', dialog => dialog.dismiss());
  await enable.press('Enter');
  assert.deepEqual((await settings()).engines, []);
  page.once('dialog', dialog => dialog.accept());
  await enable.press('Enter');
  await page.getByText('Engine enabled. Users must consent before forwarding.').waitFor();
  const [engine] = (await settings()).engines;
  assert.equal(engine.name, 'Example');
  assert.ok(engine.revision);

  const search = await open(t, '/#/?q=oven%21');
  await search.getByLabel('Source', { exact: true }).selectOption('live');
  await search.getByRole('button', { name: 'Run search' }).click();
  const allow = search.getByRole('button', { name: 'Allow and search' });
  await allow.waitFor();
  const request = search.waitForRequest('**/api/search?*');
  await allow.click();
  assert.equal((await request).headers()['x-hearth-provider-revision'], engine.revision);
  await search.getByText('External search unavailable. Showing local results only.').waitFor();

  // An already-consented tab must not reuse its permission across a disable/enable cycle.
  await page.getByRole('button', { name: 'Disable Example' }).press('Enter');
  page.once('dialog', dialog => dialog.accept());
  await enable.press('Enter');
  await page.getByText('Engine enabled. Users must consent before forwarding.').waitFor();
  const rejected = search.waitForResponse(r => r.url().includes('/api/search?') && r.status() === 403);
  const local = search.waitForResponse(r => r.url().includes('/api/search?') && r.url().includes('mode=local'));
  await search.getByRole('button', { name: 'Run search' }).click();
  await Promise.all([rejected, local]);
  await search.getByLabel('Source', { exact: true }).selectOption('live');
  await search.getByRole('button', { name: 'Run search' }).click();
  await allow.waitFor();
});

test('operators inspect and confirm removal by keyboard', async t => {
  const url = seed + 'guide-1';
  const post = (action, data, authorised = true) => fetch(address + '/api/index/' + action, {
    method: 'POST', body: JSON.stringify(data),
    headers: { 'Content-Type': 'application/json', ...(authorised ? { Authorization: 'Bearer ' + token } : {}) },
  });
  assert.equal((await post('inspect', { url }, false)).status, 401);
  assert.equal((await post('inspect', { url: 'https://user:pass@example.org/' })).status, 400);
  const response = await post('inspect', { url });
  assert.equal(response.status, 200);
  assert.match(response.headers.get('cache-control'), /no-store/);
  const data = await response.json();
  assert.equal('body' in data, false);
  assert.equal((await post('remove', data, false)).status, 401);
  assert.equal((await post('remove', { ...data, id: 'changed' })).status, 409);
  const page = await open(t, '/#/admin?view=Search%20index');
  await page.getByLabel('Admin token').fill(token);
  await click(page, 'Connect');
  const input = page.getByLabel('Document URL');
  await input.fill(url);
  await input.press('Enter');
  const remove = page.getByRole('button', { name: 'Remove page', exact: true });
  page.once('dialog', dialog => dialog.dismiss());
  await remove.press('Enter');
  assert.equal((await post('inspect', { url })).status, 200);
  page.once('dialog', dialog => dialog.accept());
  await remove.press('Enter');
  await page.getByText(/Page removed/).waitFor();
  assert.equal((await post('inspect', { url })).status, 404);
  assert.equal((await post('remove', data)).status, 409);
});

test('named accounts sign in and sign out using the keyboard', async t => {
  const page = await open(t);
  const login = async (name, key) => {
    await page.getByRole('button', { name: 'Sign in', exact: true }).press('Enter');
    await page.getByLabel('Account name').fill(name);
    await page.keyboard.press('Tab');
    await page.keyboard.type(key);
    await page.keyboard.press('Enter');
  };
  await login('Ada', 'incorrect');
  await page.getByText('Check your account name and access key.').waitFor();
  await page.getByLabel('Access key').fill('reader-0123456789abcdef0123456789abcdef');
  await page.getByLabel('Access key').press('Enter');
  await page.getByText('Ada · Search only').waitFor();
  await field(page).waitFor();
  assert.equal(await page.getByRole('link', { name: 'Administration' }).count(), 0);
  await page.getByRole('button', { name: 'Sign out' }).press('Enter');
  await login('Ola', 'operator-0123456789abcdef0123456789abcdef');
  await page.getByRole('link', { name: 'Administration' }).press('Enter');
  await page.getByText('Recent sites').waitFor();
  await page.getByRole('button', { name: 'Sign out' }).press('Enter');
  await page.getByLabel('Admin token').waitFor();
});

test('the private sign-in screen gates search and returns after revocation', async t => {
  const page = await open(t);
  await page.route('**/api/access', async route => {
    const access = await (await route.fetch()).json();
    await route.fulfill({ json: { ...access, requireSignIn: true } });
  });
  await page.reload();
  await page.getByLabel('Account name').fill('Ada');
  assert.equal(await field(page).count(), 0);
  assert.equal(await page.getByText('Continue anonymously').count(), 0);
  await page.getByLabel('Access key').fill('reader-0123456789abcdef0123456789abcdef');
  await page.getByLabel('Access key').press('Enter');
  await field(page).waitFor();
  const revoked = await fetch(address + '/api/sessions/Ada', {
    method: 'DELETE', headers: { Authorization: 'Bearer ' + token },
  });
  assert.equal(revoked.status, 204);
  await field(page).fill('oven');
  await page.keyboard.press('Enter');
  await page.getByText('Your session ended. Sign in again.').waitFor();
  assert.equal(await field(page).count(), 0);
});

test('operators acknowledge an alert by keyboard and see recovery', async t => {
  const page = await open(t, '/#/admin?view=Operations');
  const incident = { id: '98ef783dff7245c8952eb21f42131763', kind: 'Index lag', opened: Date.now() };
  await page.route('**/api/operations?*', async route => {
    const log = await (await route.fetch()).json();
    await route.fulfill({ json: { ...log, alerts: [incident] } });
  });
  await page.route('**/api/alerts/' + incident.id + '/acknowledge', route => {
    incident.acknowledged = Date.now();
    return route.fulfill({ status: 204 });
  });
  await page.getByLabel('Admin token').fill(token);
  await click(page, 'Connect');
  await page.getByRole('button', { name: 'Acknowledge · Index lag' }).press('Enter');
  await page.getByText('Index lag · Acknowledged', { exact: true }).waitFor();
  assert.equal(await page.getByRole('button', { name: /Acknowledge ·/ }).count(), 0);
  incident.recovered = Date.now();
  await page.getByRole('button', { name: 'Update status' }).press('Enter');
  await page.getByText('Index lag · Recovered', { exact: true }).waitFor();
  await click(page, 'Overview');
  await page.getByRole('status').filter({ hasText: 'Recovered · Index lag' }).waitFor();
});
