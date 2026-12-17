const { test, expect } = require('@playwright/test');

for (const width of [375, 1366]) {
    test('admin settings and translation budget at ' + width, async ({ page }) => {
        await page.setViewportSize({ width, height: 800 });
        let policy = { enabled: true, dailyPages: 100, mode: 'hybrid' };
        await page.route('**/api/admin/reader-translations/*', route => {
            if (route.request().method() === 'POST') policy = route.request().postDataJSON();
            return route.fulfill({ json: { policy, used: 42, groups: [], reports: [] } });
        });
        await page.goto(width === 375 ? '/admin/translation-beta' : '/admin/settings');
        await expect(page.getByText('42 / 100 pages used today')).toBeVisible();
        await expect(page.getByRole('button', { name: 'Settings', exact: true })).toBeVisible();
        await page.getByLabel('Daily page budget (UTC)').fill('500');
        await page.getByRole('button', { name: 'Save', exact: true }).click();
        await expect(page.getByText('42 / 500 pages used today')).toBeVisible();
        expect(policy).toEqual({ enabled: true, dailyPages: 500, mode: 'hybrid' });
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
    });
}
