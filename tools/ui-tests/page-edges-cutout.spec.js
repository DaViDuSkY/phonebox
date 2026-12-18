// Page edges: use the cutout strip (#1940). Off by default; when on, .page drops the env(safe-area-inset-*) floors
// and keeps the page edge padding (14 px unless set) and the 10 / 17 px floors for the page dots, while widgets keep
// their own inner padding.
const { test, expect } = require('@playwright/test');

const INSETS = { top: '24px', right: '32px', bottom: '28px', left: '44px' };
const replaceEnv = (src) => src
  .replace(/env\(safe-area-inset-(top|right|bottom|left)(?:\s*,[^)]*)?\)/g, (_, edge) => INSETS[edge])
  .replace(/env\(safe-area-inset-\$\{edge\}\)/g, '${({ top: "24px", right: "32px", bottom: "28px", left: "44px" })[edge]}');

async function installSimulatedInsets(page) {
  if (page.__insetsInstalled) return;
  page.__insetsInstalled = true;
  await page.route('**/*.css', async (route) => {
    if (route.request().resourceType() !== 'stylesheet') return route.continue();
    const response = await route.fetch();
    await route.fulfill({ response, body: replaceEnv(await response.text()) });
  });
  await page.route('**/panel/appearance.js', async (route) => {
    const response = await route.fetch();
    await route.fulfill({ response, body: replaceEnv(await response.text()) });
  });
}

async function show(page, display = {}) {
  await installSimulatedInsets(page);
  await page.goto('/panel/style.css');
  await page.evaluate((d) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false },
      rules: [],
      shortcuts: [],
      display: { idleReturnSec: 0, ...d },
      pages: [{ id: 'p', title: 'P', widgets: [{ id: 'n', type: 'note', x: 0, y: 0, w: 12, h: 6, options: { text: 'Edge test' } }] }],
    }));
  }, display);
  await page.goto('/panel/');
  await expect(page.locator('.w-note')).toBeVisible();
  await expect(page.locator('body')).not.toHaveClass(/night/);
}

const paddings = (locator) => locator.evaluate((el) => {
  const s = getComputedStyle(el);
  return { top: s.paddingTop, right: s.paddingRight, bottom: s.paddingBottom, left: s.paddingLeft };
});

test('off by default: .page keeps the default and simulated safe-area inset floors', async ({ page }) => {
  await show(page);
  await expect(page.locator('body')).not.toHaveClass(/page-edges-cutout/);
  await expect.poll(() => paddings(page.locator('.page'))).toEqual({
    top: '10px', right: '32px', bottom: '17px', left: '44px',
  });
});

test('off with explicit pagePadding still enforces the 17px bottom and safe-area floors', async ({ page }) => {
  await show(page, { appearance: { pagePadding: 6 } });
  await expect(page.locator('body')).not.toHaveClass(/page-edges-cutout/);
  await expect.poll(() => paddings(page.locator('.page'))).toEqual({
    top: '24px', right: '32px', bottom: '28px', left: '44px',
  });
});

test('on without pagePadding drops the side insets and keeps the dot floors, and widgets keep their inner padding', async ({ page }) => {
  await show(page, { appearance: { padding: 12 } });
  const widgetPadOff = await paddings(page.locator('.w-note'));
  expect(widgetPadOff).toEqual({ top: '12px', right: '12px', bottom: '12px', left: '12px' });

  await show(page, { pageEdgesCutout: true, appearance: { padding: 12 } });
  await expect(page.locator('body')).toHaveClass(/page-edges-cutout/);
  await expect.poll(() => paddings(page.locator('.page'))).toEqual({
    top: '10px', right: '14px', bottom: '17px', left: '14px',
  });
  expect(await paddings(page.locator('.w-note'))).toEqual(widgetPadOff);
});

test('on with explicit pagePadding uses that padding without the insets, the 17 px dot floor still at the bottom', async ({ page }) => {
  await show(page, { pageEdgesCutout: true, appearance: { pagePadding: 6, padding: 14 } });
  await expect(page.locator('body')).toHaveClass(/page-edges-cutout/);
  await expect.poll(() => paddings(page.locator('.page'))).toEqual({
    top: '6px', right: '6px', bottom: '17px', left: '6px',
  });
  expect(await paddings(page.locator('.w-note'))).toEqual({
    top: '14px', right: '14px', bottom: '14px', left: '14px',
  });
});

test('settings switch next to Page edge padding defaults off, previews, and persists', async ({ page }) => {
  await installSimulatedInsets(page);
  await page.setViewportSize({ width: 1280, height: 1000 });
  await page.goto('/settings/#general');
  const editor = page.locator('#appearanceSettings');
  const toggle = editor.getByRole('checkbox', { name: 'Use the cutout strip', exact: true });
  const toggleSwitch = editor.locator('label.switch:has(#pageEdgesCutout)');
  await expect(toggle).not.toBeChecked();

  // the switch hides its input behind a span, so the click lands on the label
  await toggleSwitch.click();
  await expect(toggle).toBeChecked();
  await editor.getByRole('button', { name: 'Show live appearance preview', exact: true }).click();
  const frame = page.frameLocator('iframe[title="Live appearance preview"]');
  await expect.poll(() => paddings(frame.locator('.page').first())).toEqual({
    top: '10px', right: '14px', bottom: '17px', left: '14px',
  });

  await page.locator('#save').click();
  await expect(page.locator('#save')).toBeDisabled();
  const saved = await page.evaluate(async () => (await (await fetch('/api/settings')).json()).display?.pageEdgesCutout);
  expect(saved).toBe(true);

  await page.reload();
  await expect(toggle).toBeChecked();

  await toggleSwitch.click();
  await expect(toggle).not.toBeChecked();
  await page.locator('#save').click();
  await expect(page.locator('#save')).toBeDisabled();
  const reverted = await page.evaluate(async () => (await (await fetch('/api/settings')).json()).display?.pageEdgesCutout);
  expect(reverted).toBe(false);
});
