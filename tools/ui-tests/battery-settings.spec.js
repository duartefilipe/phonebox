const { test, expect } = require('@playwright/test');

const desk = 'desk';
const office = 'office';

test('battery device settings load from the selected hub computer', async ({ page }) => {
  const errors = [];
  page.on('pageerror', (error) => errors.push(String(error)));
  await page.setViewportSize({ width: 1280, height: 860 });
  await page.goto('/settings/#pages');
  await page.evaluate(({ office }) => localStorage.setItem('pb-demo-config', JSON.stringify({
    night: { enabled: false },
    shortcuts: [],
    pages: [{
      id: 'test',
      title: 'Test',
      enabled: true,
      source: office,
      widgets: [{
        id: 'batteries',
        type: 'batteries',
        x: 0,
        y: 0,
        w: 4,
        h: 3,
        options: { devices: ['office-mouse'], phone: false },
      }],
    }],
  })), { office });
  await page.reload();
  await page.waitForFunction(() => cfg && cfg.pages);
  await page.evaluate(async ({ desk, office }) => {
    const demoFetch = window.fetch;
    window.__batteryRequests = [];
    window.fetch = async (input, init) => {
      const path = new URL(typeof input === 'string' ? input : input.url, location.href).pathname;
      if (path === '/api/hub') return new Response(JSON.stringify({
        enabled: true,
        sources: [
          { id: desk, name: 'Desk', hosts: ['127.0.0.1'], port: 8767, online: true },
          { id: office, name: 'Office', hosts: ['127.0.0.1'], port: 8767, online: true },
        ],
      }), { headers: { 'content-type': 'application/json' } });
      const match = path.match(/^\/api\/src\/([^/]+)\/batteries$/);
      if (match) {
        const source = decodeURIComponent(match[1]);
        window.__batteryRequests.push(source);
        const name = source === desk ? 'Desk mouse' : 'Office mouse';
        const id = source === desk ? 'desk-mouse' : 'office-mouse';
        return new Response(JSON.stringify({ devices: [{ id, name, detail: 'Wireless receiver', kind: 'mouse', level: 60, status: 'ok' }] }),
          { headers: { 'content-type': 'application/json' } });
      }
      return demoFetch(input, init);
    };
    await loadHub();
  }, { desk, office });
  await page.locator('#canvas .wb').click();

  const editor = page.locator('#inspector');
  const deviceField = editor.locator('.field').filter({ hasText: 'Devices (none selected = all)' });
  const officeDevice = deviceField.locator('label.check').filter({ hasText: 'Office mouse · Wireless receiver' });
  await expect(officeDevice.locator('input')).toBeChecked();
  await expect(editor.getByRole('checkbox', { name: 'Include the panel phone' })).not.toBeChecked();
  await expect.poll(() => page.evaluate(() => window.__batteryRequests)).toEqual([office]);

  await editor.locator('select[aria-label="Computer"]').selectOption(desk);
  const deskDevice = editor.locator('.field').filter({ hasText: 'Devices (none selected = all)' })
    .locator('label.check').filter({ hasText: 'Desk mouse · Wireless receiver' });
  await expect(deskDevice.locator('input')).toBeVisible();
  await expect.poll(() => page.evaluate(() => window.__batteryRequests)).toEqual([office, desk]);
  expect(errors).toEqual([]);
});
