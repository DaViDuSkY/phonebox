// The app's version in the All pages overview (#2199): a read-only label from the app's own bridge.version(), absent
// where the app can't say (a browser panel, an app from before the call, the live preview).
const { test, expect } = require('@playwright/test');

/** The text without the invisible isolates that keep a number whole inside a right-to-left sentence. */
const clean = (text) => text.replace(/[\u2066-\u2069]/g, '');

/** Waits until the panel has applied a state frame that carries the agent's version field (or, for an agent without it, any frame). */
async function stateArrived(page, { withField = true } = {}) {
  await page.waitForFunction(async (field) => {
    const { D } = await import('/panel/main.js');
    return D.state !== null && (!field || 'agentVersion' in D.state);
  }, withField);
}

/** The panel with its overview open. [version]: what the fake bridge answers (undefined: no such method). */
async function openOverview(page, { app = true, version, agent, language } = {}) {
  // [agent]: the version the demo agent puts in its state (null: the frame has no such key, as from an agent from before the field); [language]: the panel's
  if (agent === null) await page.addInitScript(() => { window.__demoNoAgentVersion = true; }); // an agent from before the field: no such key in the frame
  else if (agent !== undefined) await page.addInitScript((a) => { window.__demoAgentVersion = a; }, agent);
  if (language) {
    await page.goto('/panel/style.css');
    await page.evaluate((l) => {
      localStorage.clear();
      localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, rules: [], shortcuts: [], display: { language: l },
        pages: [{ id: 'one', title: 'One', enabled: true, widgets: [] }] }));
    }, language);
  }
  if (app) {
    await page.addInitScript((v) => {
      window.Android = {};
      if (v !== undefined) window.Android.version = () => v;
    }, version);
  } else {
    // the demo panel gives a plain browser a pretend bridge of its own; keep window.Android absent, as on a paired browser
    await page.addInitScript(() => Object.defineProperty(window, 'Android', { get: () => undefined, set: () => {} }));
  }
  await page.goto('/panel/');
  await page.waitForFunction(() => typeof window.openOverview === 'function');
  await page.evaluate(() => window.openOverview());
  await expect(page.locator('#overview')).toBeVisible();
}

test('the overview shows the version the app reports', async ({ page }) => {
  await openOverview(page, { version: '0.12.0', agent: '0.12.0' });
  const label = page.locator('#ovVer');
  await expect(label).toBeVisible();
  await expect(label).toHaveText('PhoneBox 0.12.0');
  // read-only: not one of the header's buttons
  expect(await label.evaluate((el) => el.tagName)).toBe('SPAN');
});

test('no label when the app cannot tell its version', async ({ page }) => {
  await openOverview(page, { version: '' });
  await expect(page.locator('#ovVer')).toBeHidden();
});

test('no label in an app from before the bridge call', async ({ page }) => {
  await openOverview(page);
  await expect(page.locator('#ovVer')).toBeHidden();
});

test('no label in a browser panel', async ({ page }) => {
  await openOverview(page, { app: false });
  await expect(page.locator('#ovVer')).toBeHidden();
});

// the computer's agent rides in the state the phone already gets: a different version from the app's is shown beside it
test('an agent of another version is shown beside the app', async ({ page }) => {
  await openOverview(page, { version: '0.12.0', agent: '0.12.1' });
  await expect.poll(async () => {
    await page.evaluate(() => window.openOverview());
    return clean(await page.locator('#ovVer').textContent());
  }).toBe('App 0.12.0 · Agent 0.12.1');
});

test('the same version on both sides stays the plain label', async ({ page }) => {
  await openOverview(page, { version: '0.12.0', agent: '0.12.0' });
  await stateArrived(page);
  await page.evaluate(() => window.openOverview());
  await expect(page.locator('#ovVer')).toHaveText('PhoneBox 0.12.0');
});

test('an agent that sends no version leaves the plain label', async ({ page }) => {
  await openOverview(page, { version: '0.12.0', agent: null });
  await stateArrived(page, { withField: false });
  await page.evaluate(() => window.openOverview());
  await expect(page.locator('#ovVer')).toHaveText('PhoneBox 0.12.0');
});

test('the words "App" and "Agent" follow the panel language', async ({ page }) => {
  await openOverview(page, { version: '0.12.0', agent: '0.12.1', language: 'pt-BR' });
  await expect.poll(async () => {
    await page.evaluate(() => window.openOverview());
    return clean(await page.locator('#ovVer').textContent());
  }).toBe('App 0.12.0 · Agente 0.12.1');
});

test('no label at all, whatever the agent says, when the app cannot tell', async ({ page }) => {
  await openOverview(page, { version: '', agent: '0.12.1' });
  await stateArrived(page);
  await page.evaluate(() => window.openOverview());
  await expect(page.locator('#ovVer')).toBeHidden();
});

test('a suffix on a local build is not a difference', async ({ page }) => {
  await openOverview(page, { version: '0.12.0-dev', agent: '0.12.0' });
  await stateArrived(page);
  await page.evaluate(() => window.openOverview());
  await expect(page.locator('#ovVer')).toHaveText('PhoneBox 0.12.0-dev');
  await openOverview(page, { version: '0.12.0', agent: '0.12.0-rc.1' });
  await stateArrived(page);
  await page.evaluate(() => window.openOverview());
  await expect(page.locator('#ovVer')).toHaveText('PhoneBox 0.12.0');
});

test('a suffix does not hide a real difference', async ({ page }) => {
  await openOverview(page, { version: '0.12.0-dev', agent: '0.12.1' });
  await expect.poll(async () => {
    await page.evaluate(() => window.openOverview());
    return clean(await page.locator('#ovVer').textContent());
  }).toBe('App 0.12.0-dev · Agent 0.12.1');
});

test('in a right-to-left language the label keeps both numbers whole and reads from the right', async ({ page }) => {
  await openOverview(page, { version: '0.12.0', agent: '0.12.1', language: 'ar' });
  await expect.poll(async () => {
    await page.evaluate(() => window.openOverview());
    return clean(await page.locator('#ovVer').textContent());
  }).toBe('التطبيق 0.12.0 · الوكيل 0.12.1');
  const label = page.locator('#ovVer');
  expect(await label.evaluate((el) => getComputedStyle(el).direction)).toBe('rtl');
  // each number sits in its own isolate, so the dots and digits cannot be reordered by the Arabic around them
  expect(await label.evaluate((el) => (el.textContent.match(/\u2068[0-9.]+\u2069/g) || []).length)).toBe(2);
});

test('a state that arrives after the overview was opened updates the label without reopening it', async ({ page }) => {
  await openOverview(page, { version: '0.12.0', agent: null });
  await stateArrived(page, { withField: false });
  await expect(page.locator('#ovVer')).toHaveText('PhoneBox 0.12.0');
  // the agent now reports another version; the overview stays open and is not opened again
  await page.evaluate(() => { window.__demoNoAgentVersion = false; window.__demoAgentVersion = '0.12.1'; });
  await expect.poll(async () => clean(await page.locator('#ovVer').textContent()), { timeout: 20_000 }).toBe('App 0.12.0 · Agent 0.12.1');
});

test('a language change with the overview open redraws the label in the new language', async ({ page }) => {
  await openOverview(page, { version: '0.12.0', agent: '0.12.1', language: 'en' });
  await expect.poll(async () => clean(await page.locator('#ovVer').textContent())).toBe('App 0.12.0 · Agent 0.12.1');
  // the language is changed in Settings: the panel gets a new config while the overview stays open
  await page.evaluate(() => {
    const c = JSON.parse(localStorage.getItem('pb-demo-config'));
    c.display.language = 'pt-BR';
    localStorage.setItem('pb-demo-config', JSON.stringify(c));
    localStorage.setItem('pb-demo-version', String(Number(localStorage.getItem('pb-demo-version') || 1) + 1));
  });
  await expect.poll(async () => clean(await page.locator('#ovVer').textContent()), { timeout: 20_000 }).toBe('App 0.12.0 · Agente 0.12.1');
});
