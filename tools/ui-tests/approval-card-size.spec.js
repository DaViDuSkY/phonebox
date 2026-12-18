// Settings › Display › Approval card text size (#1924): the permission card's text, padding and buttons scale with
// display.approvalTextSize (100 to 200 %) through --approval-scale on #approval, and nothing else on the panel does. On
// a screen too short for the chosen size the scale is lowered until the whole card fits.
const { test, expect } = require('@playwright/test');

const CARD = {
  tool: 'Run command', description: 'Claude wants to list the project files', project: 'shop', cwd: '/home/me/work/shop',
  detail: 'ls -la /home/me/work/shop && git status --short && npm test -- --runInBand',
};

async function show(page, size, { width = 900, height = 500 } = {}) {
  await page.setViewportSize({ width, height });
  await page.goto('/panel/style.css');
  await page.evaluate((approvalTextSize) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [],
      display: { idleReturnSec: 0, ...(approvalTextSize == null ? {} : { approvalTextSize }) },
      pages: [{ id: 'p', title: 'P', widgets: [{ id: 'n', type: 'note', x: 0, y: 0, w: 12, h: 6, options: { text: 'Note' } }] }],
    }));
  }, size);
  await page.goto('/panel/');
  await expect(page.locator('.w-note')).toBeVisible();
  await page.evaluate((c) => window.PhoneBoxDemo.ask(c), CARD);
  await expect(page.locator('#approval')).toBeVisible();
}

const px = (locator, prop) => locator.evaluate((el, p) => parseFloat(getComputedStyle(el)[p]), prop);

async function measure(page) {
  const card = page.locator('#approval .ap-card');
  return {
    tool: await px(page.locator('#apTool'), 'fontSize'),
    detail: await px(page.locator('#apDetail'), 'fontSize'),
    head: await px(page.locator('#approval .ap-head'), 'fontSize'),
    padTop: await px(card, 'paddingTop'),
    padLeft: await px(card, 'paddingLeft'),
    allowFont: await px(page.locator('#apAllow'), 'fontSize'),
    allowHeight: (await page.locator('#apAllow').boundingBox()).height,
    note: await px(page.locator('.w-note'), 'fontSize'),
    pageGap: await px(page.locator('.page'), 'paddingTop'),
  };
}

test('100 % is today\'s card: no variable and the fixed sizes', async ({ page }) => {
  await show(page, null);
  expect(await page.locator('#approval').evaluate((el) => el.style.getPropertyValue('--approval-scale'))).toBe('');
  const m = await measure(page);
  expect([m.tool, m.detail, m.head, m.padTop, m.padLeft, m.allowFont]).toEqual([26, 12.5, 13, 14, 18, 17]);
});

test('an explicit 100 % is the same as the default', async ({ page }) => {
  await show(page, 100);
  expect(await page.locator('#approval').evaluate((el) => el.style.getPropertyValue('--approval-scale'))).toBe('');
  expect((await measure(page)).tool).toBe(26);
});

test('200 % doubles the card text, padding and buttons and leaves the rest of the panel alone', async ({ page }) => {
  await show(page, 100);
  const base = await measure(page);
  await show(page, 200);
  expect(await page.locator('#approval').evaluate((el) => el.style.getPropertyValue('--approval-scale'))).toBe('2');
  const big = await measure(page);
  expect([big.tool, big.detail, big.head, big.padTop, big.padLeft, big.allowFont]).toEqual([52, 25, 26, 28, 36, 34]);
  expect(big.allowHeight).toBeGreaterThan(base.allowHeight * 1.5);
  expect(big.note).toBe(base.note);
  expect(big.pageGap).toBe(base.pageGap);
});

test('150 % scales by one and a half and a value out of range is 100 %', async ({ page }) => {
  await show(page, 150);
  expect((await measure(page)).tool).toBe(39);
  await show(page, 250);
  expect((await measure(page)).tool).toBe(26);
});

for (const [width, height] of [[900, 500], [800, 400]]) {
  test(`200 % at ${width}x${height}: nothing in the card is cut off sideways and the card stays on screen`, async ({ page }) => {
    await show(page, 200, { width, height });
    const card = await page.locator('#approval .ap-card').boundingBox();
    expect(card.x).toBeGreaterThanOrEqual(0);
    expect(card.y).toBeGreaterThanOrEqual(0);
    expect(card.x + card.width).toBeLessThanOrEqual(width + 1);
    expect(card.y + card.height).toBeLessThanOrEqual(height + 1);
    const clipped = await page.locator('#approval .ap-card').evaluate((root) => [root, ...root.querySelectorAll('*')]
      .filter((el) => el.getClientRects().length && getComputedStyle(el).display !== 'inline')
      .filter((el) => el.scrollWidth > el.clientWidth + 1)
      .map((el) => el.id || el.className || el.tagName));
    expect(clipped).toEqual([]);
    for (const id of ['apDeny', 'apAllow']) {
      const b = await page.locator('#' + id).boundingBox();
      expect(b.x).toBeGreaterThanOrEqual(card.x);
      expect(b.x + b.width).toBeLessThanOrEqual(card.x + card.width + 1);
    }
  });
}

test('200 % on a short screen is lowered until the whole card fits, buttons and a line of the command included', async ({ page }) => {
  await show(page, 200, { width: 800, height: 400 });
  const scale = Number(await page.locator('#approval').evaluate((el) => el.style.getPropertyValue('--approval-scale')));
  expect(scale).toBeGreaterThan(1);
  expect(scale).toBeLessThan(2);
  const card = await page.locator('#approval .ap-card').boundingBox();
  for (const id of ['apDeny', 'apAllow']) {
    const b = await page.locator('#' + id).boundingBox();
    expect(b.y + b.height).toBeLessThanOrEqual(card.y + card.height + 1);
  }
  const lines = await page.locator('#apDetail').evaluate((el) => el.clientHeight / parseFloat(getComputedStyle(el).fontSize));
  expect(lines).toBeGreaterThanOrEqual(2.9);
});
