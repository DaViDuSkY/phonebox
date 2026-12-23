// The TrueNAS servers card in Settings: the first Test only reads the server's certificate (the page shows and pins it),
// the second goes with the user and the key to that certificate; a changed certificate is pinned only on the user's
// press, the saved key is never sent back to the page, and a server's live error says which kind it is.
const { test, expect } = require('@playwright/test');

const OLD = 'a'.repeat(64), NEW = 'b'.repeat(64);

const config = (servers) => ({
  display: { language: 'en', theme: 'default' },
  pages: [],
  trueNas: { enabled: true, servers },
});

async function open(page, cfg) {
  await page.goto('/panel/style.css');
  await page.evaluate((c) => localStorage.setItem('pb-demo-config', JSON.stringify(c)), cfg);
  await page.goto('/settings/#general');
  await page.evaluate(() => {
    const real = window.fetch;
    window.__tests = [];
    window.__answer = null;
    window.__live = { enabled: true, servers: [] };
    const json = (body) => new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });
    window.fetch = async (input, init) => {
      const url = String(input);
      if (url.endsWith('/api/truenas/test')) { window.__tests.push(JSON.parse(init.body)); return json(window.__answer); }
      if (url.endsWith('/api/truenas')) return json(window.__live);
      return real(input, init);
    };
  });
}

const row = (page) => page.locator('#truenasServers .truenas-server').first();
const testButton = (page) => row(page).getByRole('button', { name: 'Test', exact: true });

test('the first Test reads the certificate, and the second sends the user and the key to it', async ({ page }) => {
  await open(page, config([{ name: 'NAS', host: '192.168.1.20', port: 443, username: 'phonebox' }]));
  await expect(row(page).locator('code')).toHaveText('not read yet, press Test');
  await row(page).locator('input[type="password"]').fill('1-secret');
  await page.evaluate((fp) => { window.__answer = { ok: false, errorKind: 'unpinned', fingerprint: fp }; }, OLD);
  await testButton(page).click();
  await expect(row(page).locator('.truenas-state')).toHaveText(/^Certificate read and shown below; nothing else was sent/);
  await expect(row(page).locator('code')).toHaveText(OLD);
  await page.evaluate(() => { window.__answer = { ok: true, errorKind: null, fingerprint: null, hostname: 'nas', version: '25.04.2.6' }; });
  await testButton(page).click();
  await expect(row(page).locator('.truenas-state')).toHaveText('Connected: nas, TrueNAS 25.04.2.6. Save to keep the certificate.');
  const sent = await page.evaluate(() => window.__tests);
  expect(sent.map((s) => s.fingerprint ?? null)).toEqual([null, OLD]);
  expect(sent[1]).toMatchObject({ host: '192.168.1.20', port: 443, username: 'phonebox', apiKey: '1-secret' });
});

test('a changed certificate is pinned only on the press, which does not test again', async ({ page }) => {
  await open(page, config([{ name: 'NAS', host: '192.168.1.20', port: 443, username: 'phonebox', fingerprint: OLD, apiKeySet: true }]));
  await page.evaluate((fp) => { window.__answer = { ok: false, errorKind: 'pinChanged', fingerprint: fp }; }, NEW);
  await testButton(page).click();
  await expect(row(page).locator('.truenas-state')).toHaveText(/^The server presented a different certificate than the pinned one/);
  await expect(row(page).locator('code')).toHaveText(OLD);
  const repin = row(page).getByRole('button', { name: 'Pin the new certificate' });
  await repin.click();
  await expect(row(page).locator('code')).toHaveText(NEW);
  await expect(row(page).locator('.truenas-state')).toHaveText('New certificate pinned. Save, then press Test to check it.');
  await expect(repin).toBeHidden();
  expect(await page.evaluate(() => window.__tests.length)).toBe(1);
});

test('the saved key is never on the page, and Test sends none for it', async ({ page }) => {
  await open(page, config([{ name: 'NAS', host: '192.168.1.20', port: 443, username: 'phonebox', fingerprint: OLD, apiKeySet: true }]));
  const key = row(page).locator('input[type="password"]');
  await expect(key).toHaveValue('');
  await expect(key).toHaveAttribute('placeholder', '••••••••');
  await expect(row(page).getByRole('button', { name: 'Remove the saved key' })).toBeVisible();
  await page.evaluate(() => { window.__answer = { ok: true, errorKind: null, hostname: 'nas', version: '25.04.2.6' }; });
  await testButton(page).click();
  await expect(row(page).locator('.truenas-state')).toHaveText(/^Connected: nas/);
  const sent = await page.evaluate(() => window.__tests[0]);
  expect(sent).not.toHaveProperty('apiKey'); // left out: the agent uses the saved key, with the saved pin only
  expect(sent).not.toHaveProperty('apiKeySet');
});

test('a test error says which kind it is', async ({ page }) => {
  await open(page, config([{ name: 'NAS', host: '192.168.1.20', port: 443, username: 'phonebox', fingerprint: OLD, apiKeySet: true }]));
  await page.evaluate(() => { window.__answer = { ok: false, errorKind: 'role' }; });
  await testButton(page).click();
  await expect(row(page).locator('.truenas-state')).toHaveText(/^The key's user may not read this/);
});

test("the server's live state shows under its row, a refused connection as a network error", async ({ page }) => {
  await open(page, config([{ name: 'NAS', host: '192.168.1.20', port: 443, username: 'phonebox', fingerprint: OLD, apiKeySet: true }]));
  await page.evaluate(() => { window.__live = { enabled: true, servers: [{ name: 'NAS', state: 'error', errorKind: 'refused' }] }; });
  await expect(row(page).locator('.truenas-state')).toHaveText(/^The server could not be reached/, { timeout: 8000 });
  await page.evaluate(() => { window.__live = { enabled: true, servers: [{ name: 'NAS', state: 'connected', errorKind: null }] }; });
  await expect(row(page).locator('.truenas-state')).toHaveText('Connected', { timeout: 8000 });
});

test('at most four servers', async ({ page }) => {
  await open(page, config([1, 2, 3].map((n) => ({ name: 'NAS ' + n, host: '192.168.1.' + n, port: 443, username: 'u' }))));
  await page.locator('#truenasAdd').click();
  await expect(page.locator('#truenasServers .truenas-server')).toHaveCount(4);
  await expect(page.locator('#truenasAdd')).toBeDisabled();
  await expect(page.locator('#truenasServers .truenas-server').last().locator('input[type="number"]')).toHaveValue('443');
});

test('an Unraid server has no user, says what Unraid needs, and its Test and errors name Unraid', async ({ page }) => {
  await open(page, config([{ name: 'Tower', type: 'unraid', host: '192.168.1.30', port: 443, fingerprint: OLD, apiKeySet: true }]));
  await expect(row(page).getByRole('combobox', { name: 'Server type' })).toHaveValue('unraid');
  await expect(row(page).getByRole('textbox', { name: 'User' })).toHaveCount(0);
  await expect(row(page)).toContainText('set Use SSL/TLS to Yes');
  await expect(row(page)).toContainText('Strict mode (a myunraid.net address) is not supported yet');
  // the live state first: a Test's answer stays on the row for 15 s
  await page.evaluate(() => { window.__live = { enabled: true, servers: [{ name: 'Tower', type: 'unraid', state: 'error', errorKind: 'auth' }] }; });
  await expect(row(page).locator('.truenas-state')).toHaveText(/^Unraid refused the API key/, { timeout: 8000 });
  await page.evaluate(() => { window.__answer = { ok: true, errorKind: null, hostname: 'tower', version: '7.2.0' }; });
  await testButton(page).click();
  await expect(row(page).locator('.truenas-state')).toHaveText('Connected: tower, Unraid 7.2.0. Save to keep the certificate.');
  expect(await page.evaluate(() => window.__tests[0])).toMatchObject({ type: 'unraid', host: '192.168.1.30', port: 443 });
  expect(await page.evaluate(() => window.__tests[0])).not.toHaveProperty('username');
  await page.evaluate(() => { window.__answer = { ok: false, errorKind: 'strict' }; });
  await testButton(page).click();
  await expect(row(page).locator('.truenas-state')).toHaveText(/^Unraid's Strict mode \(a myunraid\.net address\) is not supported yet/);
});

test('switching a server to Unraid drops its user, and back to TrueNAS asks for one again', async ({ page }) => {
  await open(page, config([{ name: 'NAS', host: '192.168.1.20', port: 443, username: 'phonebox' }]));
  const type = row(page).getByRole('combobox', { name: 'Server type' });
  await expect(type).toHaveValue('truenas');
  await expect(row(page).getByRole('textbox', { name: 'User' })).toHaveValue('phonebox');
  await type.selectOption('unraid');
  await expect(row(page).getByRole('textbox', { name: 'User' })).toHaveCount(0);
  await row(page).locator('input[type="password"]').fill('1-secret');
  await page.evaluate(() => { window.__answer = { ok: false, errorKind: 'unpinned', fingerprint: 'c'.repeat(64) }; });
  await testButton(page).click();
  await expect(row(page).locator('code')).toHaveText('c'.repeat(64));
  const sent = await page.evaluate(() => window.__tests[0]);
  expect(sent).toMatchObject({ type: 'unraid', apiKey: '1-secret' });
  expect(sent).not.toHaveProperty('username');
  await row(page).getByRole('combobox', { name: 'Server type' }).selectOption('truenas');
  await expect(row(page).getByRole('textbox', { name: 'User' })).toHaveValue('');
});

test('switching the NAS type follows the port only while it is a type default, and back', async ({ page }) => {
  await open(page, config([{ name: 'NAS', host: '192.168.1.20', username: 'phonebox' }]));
  const type = row(page).getByRole('combobox', { name: 'Server type' });
  const port = row(page).locator('input[type="number"]');
  await expect(port).toHaveValue('443');
  // to Synology: the port still at TrueNAS's default follows to 5001
  await type.selectOption('synology');
  await expect(port).toHaveValue('5001');
  // back to TrueNAS: the port still at Synology's default follows to 443 (the round trip leaves no 5001)
  await type.selectOption('truenas');
  await expect(port).toHaveValue('443');
  // a port the user typed is theirs: a type change never overwrites it
  await port.fill('8443');
  await type.selectOption('synology');
  await expect(port).toHaveValue('8443');
  await type.selectOption('truenas');
  await expect(port).toHaveValue('8443');
  // a new row starts at its type's default
  await page.locator('#truenasAdd').click();
  const second = page.locator('#truenasServers .truenas-server').nth(1);
  await second.getByRole('combobox', { name: 'Server type' }).selectOption('synology');
  await expect(second.locator('input[type="number"]')).toHaveValue('5001');
});

test('a Synology row asks for a DSM password and its Test names DSM', async ({ page }) => {
  await open(page, config([{ name: 'Syn', type: 'synology', host: '192.168.1.40', port: 5001, username: 'admin', fingerprint: OLD, apiKeySet: true }]));
  await expect(row(page).getByRole('combobox', { name: 'Server type' })).toHaveValue('synology');
  const key = row(page).locator('input[type="password"]');
  await expect(key).toHaveValue('');
  await expect(key).toHaveAttribute('placeholder', '••••••••');
  await expect(row(page)).toContainText('Synology DSM 7 or later');
  await expect(row(page)).toContainText('administrator account'); // DSM refuses these reads to a normal user
  // the Test's answer names DSM, not TrueNAS
  await page.evaluate(() => { window.__answer = { ok: true, errorKind: null, hostname: 'diskstation', version: '7.2.1-69057 Update 5' }; });
  await testButton(page).click();
  await expect(row(page).locator('.truenas-state')).toHaveText('Connected: diskstation, DSM 7.2.1-69057 Update 5. Save to keep the certificate.');
  expect(await page.evaluate(() => window.__tests[0])).toMatchObject({ type: 'synology', host: '192.168.1.40', port: 5001, username: 'admin' });
  // and so do its refusals: DSM has a password and an administrator, not an API key and a role
  for (const [kind, text] of [['auth', /^DSM refused the password/], ['expired', /^The DSM password has expired/], ['role', /^DSM does not let this account read the server/]]) {
    await page.evaluate((k) => { window.__answer = { ok: false, errorKind: k }; }, kind);
    await testButton(page).click();
    await expect(row(page).locator('.truenas-state')).toHaveText(text);
  }
});

test('the widget editor offers Alerts for a Synology server only before one exists, and Docker only for Unraid', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate((c) => localStorage.setItem('pb-demo-config', JSON.stringify(c)),
    { ...config([{ name: 'NAS', host: '192.168.1.20', port: 443, username: 'u' }, { name: 'Tower', type: 'unraid', host: '192.168.1.30', port: 443 }]),
      pages: [{ id: 'one', title: 'One', widgets: [] }] });
  await page.goto('/settings/#pages');
  await page.waitForFunction(() => cfg && cfg.pages);
  await page.evaluate(() => {
    const p = curPage();
    p.widgets.push({ id: 'nas-test', type: 'truenas', x: 0, y: 0, w: 6, h: 3, options: {} });
    selWidget = p.widgets.length - 1;
    renderInspector();
  });
  const inspector = page.locator('#inspector');
  const show = inspector.locator('.field', { has: page.getByText('Show', { exact: true }) }).locator('select');
  // empty: the first server, a TrueNAS one
  await expect(show.locator('option')).toHaveText(['Overview', 'Pools', 'Alerts', 'Disks']);
  const server = inspector.locator('.field', { has: page.getByText('Server name (empty = the first server)', { exact: true }) }).locator('input');
  await server.fill('tower');
  await server.blur();
  await expect(inspector.locator('.field', { has: page.getByText('Show', { exact: true }) }).locator('select option'))
    .toHaveText(['Overview', 'Pools', 'Alerts', 'Disks', 'Docker']);
  // a Synology first server: no Alerts in the list (its API has no alerts to read)
  await page.evaluate((c) => localStorage.setItem('pb-demo-config', JSON.stringify(c)),
    { ...config([{ name: 'Syn', type: 'synology', host: '192.168.1.40', port: 5001 }, { name: 'NAS', host: '192.168.1.20', port: 443, username: 'u' }]),
      pages: [{ id: 'one', title: 'One', widgets: [] }] });
  // the page's in-memory config is still the old one: a reload is what makes the new servers live
  await page.reload();
  await page.waitForFunction(() => cfg && cfg.pages && cfg.trueNas.servers[0].type === 'synology');
  await page.evaluate(() => {
    const p = curPage();
    p.widgets.push({ id: 'nas-syn', type: 'truenas', x: 0, y: 0, w: 6, h: 3, options: {} });
    selWidget = p.widgets.length - 1;
    renderInspector();
  });
  await expect(inspector.locator('.field', { has: page.getByText('Show', { exact: true }) }).locator('select option'))
    .toHaveText(['Overview', 'Pools', 'Disks']);
});
