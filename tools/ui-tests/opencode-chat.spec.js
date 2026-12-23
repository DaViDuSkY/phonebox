const { test, expect } = require('@playwright/test');

// The OpenCode chat field lives inside the OpenCode session's details panel (basic.js openDetails),
// gated by cfg.opencode.chat === true AND the native bridge's postOpencodeChat. The mock below plays
// the agent's side: it records the bridge call and answers window.onOpencodeChatResult({requestId,
// status, body}) with a pre-set JSON body ({ok:true} or {error:"code"}).
const session = (over = {}) => ({ id: 'claude:t1', tool: 'claude', name: 'develop-int-61', project: 'develop-int', status: 'idle', since: Date.now() - 60_000,
  startedAt: Date.now() - 3600_000, model: null, effort: null, totalTokens: null, inputTokens: null, outputTokens: null, cachedInputTokens: null,
  reasoningTokens: null, lastInputTokens: null, contextWindow: null, lastTool: null, turnStartedAt: null, outcome: null, ...over });

async function open(page, sessions, { chat }) {
  await page.addInitScript(() => {
    window.__ocChatRequests = [];
    window.__ocChatReply = '{"ok":true}';
    // The main.js bridge wrapper prepends the panel key, so the mock takes (key, requestId, path, body, timeout).
    // The demo only fills in a bridge of its own when none exists, so this one survives (demo.js checks !window.Android).
    window.Android = {
      postOpencodeChat: (key, requestId, path, body, timeout) => {
        window.__ocChatRequests.push({ key, requestId, path, body: JSON.parse(body), timeout });
        setTimeout(() => window.onOpencodeChatResult({ requestId, status: 200, body: window.__ocChatReply }), 10);
        return true;
      },
    };
  });
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, shortcuts: [],
      pages: [{ id: 'test', title: 'Test', enabled: true, widgets: [{ id: 'sess', type: 'sessions', x: 0, y: 0, w: 12, h: 6, options: {} }] }],
    }));
  });
  await page.goto('/panel/');
  await expect(page.locator('.w').first()).toBeVisible();
  // The demo's publicConfig does not carry the opencode section (the agent's ToPublic does), and the
  // demo answers /api/config in-page, so the switch is pinned on the live cfg object instead. Done
  // twice around the startup config load so a late answer cannot drop it.
  const pin = () => page.evaluate(async ({ chat }) => {
    const { cfg } = await import('/panel/main.js');
    cfg.opencode = { ...(cfg.opencode || {}), chat };
  }, { chat });
  await pin();
  await page.waitForTimeout(800);
  await pin();
  await page.evaluate(async (sessions) => {
    const { D, emit } = await import('/panel/main.js');
    D.work = { sessions, github: { user: null, notifications: 0, reviewRequests: [], myPrs: [], error: null } };
    emit('work');
  }, sessions);
}

const ocRow = (page) => page.locator('button.sess').filter({ has: page.locator('.tl.opencode') });

test('the chat field is absent while the switch is off, even with the bridge present', async ({ page }) => {
  await open(page, [session({ id: 'opencode:ses_off', tool: 'opencode', since: Date.now() })], { chat: false });
  await ocRow(page).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.locator('.oc-field')).toHaveCount(0);
  await expect(dialog.locator('.oc-send')).toHaveCount(0);
  expect(await page.evaluate(() => window.__ocChatRequests.length)).toBe(0);
});

test('the chat field shows for an OpenCode session only, never for another tool', async ({ page }) => {
  await open(page, [
    session({ id: 'opencode:ses_on', tool: 'opencode', since: Date.now() }),
    session({ id: 'claude:t2', tool: 'claude', since: Date.now() - 10 }),
  ], { chat: true });
  await ocRow(page).click();
  await expect(page.getByRole('dialog').locator('.oc-field')).toBeVisible();
  await page.getByRole('button', { name: 'Close session details' }).click();
  await page.locator('button.sess').filter({ has: page.locator('.tl.claude') }).first().click();
  const dialog = page.getByRole('dialog');
  await expect(dialog).toBeVisible();
  await expect(dialog.locator('.oc-field')).toHaveCount(0);
});

test('send posts to the native bridge with this session id stripped and the typed text', async ({ page }) => {
  await open(page, [session({ id: 'opencode:ses_chat1', tool: 'opencode', since: Date.now() })], { chat: true });
  await ocRow(page).click();
  const dialog = page.getByRole('dialog');
  await dialog.locator('.oc-field').fill('ping the agent');
  await dialog.locator('.oc-send').click();
  await expect.poll(() => page.evaluate(() => window.__ocChatRequests.length)).toBe(1);
  const req = await page.evaluate(() => window.__ocChatRequests[0]);
  expect(req.path).toBe('/api/opencode/chat');
  expect(req.body).toEqual({ sessionId: 'ses_chat1', text: 'ping the agent' });
  expect(req.timeout).toBe(20_000);
});

test('an error answer keeps the draft, an ok answer clears it', async ({ page }) => {
  await open(page, [session({ id: 'opencode:ses_keep', tool: 'opencode', since: Date.now() })], { chat: true });
  await ocRow(page).click();
  const dialog = page.getByRole('dialog');
  const field = dialog.locator('.oc-field');
  const note = dialog.locator('.oc-note');

  await page.evaluate(() => { window.__ocChatReply = '{"error":"no-session"}'; });
  await field.fill('keep me');
  await dialog.locator('.oc-send').click();
  await expect(note).toContainText('no longer listed');
  await expect(note).toHaveClass(/bad/);
  await expect(field).toHaveValue('keep me');

  await page.evaluate(() => { window.__ocChatReply = '{"ok":true}'; });
  await dialog.locator('.oc-send').click();
  await expect(note).toContainText('Done');
  await expect(field).toHaveValue('');
  expect(await page.evaluate(() => window.__ocChatRequests.length)).toBe(2);
});
// Switching the computer reloads the panel while the app may still wait for an answer: a request of the new page must
// not carry an id the old page used, or the old answer would count as the new one's.
test('a request after a reload has an id of its own', async ({ page }) => {
  const send = async () => {
    await open(page, [session({ id: 'opencode:ses_id', tool: 'opencode', since: Date.now() })], { chat: true });
    await ocRow(page).click();
    const dialog = page.getByRole('dialog');
    await dialog.locator('.oc-field').fill('hello');
    await dialog.locator('.oc-send').click();
    await expect.poll(() => page.evaluate(() => window.__ocChatRequests.length)).toBe(1);
    return page.evaluate(() => window.__ocChatRequests[0].requestId);
  };
  const before = await send(), after = await send();
  expect(before).toBeGreaterThan(0);
  expect(after).not.toBe(before);
  expect(Math.max(before, after)).toBeLessThanOrEqual(1_000_000_000); // the app refuses a larger one
});
