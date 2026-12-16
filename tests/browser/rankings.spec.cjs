const { test, expect } = require('@playwright/test');

for (const width of [375, 1366]) {
    test('ranking trial and personal order at ' + width, async ({ page }) => {
        await page.setViewportSize({ width, height: 800 });
        const titles = ['Reference', 'Another adventure', 'The last volume', 'Owned'].map((title, i) => ({
            title, key: String(i), features: { creators: [], genres: ['Action'], themes: [] },
            inCatalog: true, onShelf: !i || i === 3, availability: 3, popularity: i,
        }));
        await page.route('**/api/recommendations?rankingLab=true', route => route.fulfill({ json: {
            account: '00000000-0000-0000-0000-000000000001', titles, covers: { 0: '', 1: '', 2: '', 3: '' },
        }}));
        await page.goto('/admin/rankings');
        const open = () => page.getByRole('button', { name: /Reference/ }).click({timeout: 8000});
        await open();
        await page.getByRole('button', { name: 'Add to ideal order' }).nth(1).click();
        await page.getByRole('button', { name: 'Without vectors' }).click();
        await expect(page.getByRole('slider', {name: 'Vectors in similarity'})).toHaveValue('0');
        await page.getByRole('button', { name: 'Find best fit' }).click();
        await expect(page.getByText(/726 mixes/)).toBeVisible();
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
        await page.reload();
        await open();
        await expect(page.locator('.pick')).toHaveText(/Another adventure/);
        await expect(page.locator('.result')).toHaveCount(4);
        await page.getByText('Include on-shelf titles').click();
        await expect(page.locator('.result')).toHaveCount(6);
    });
}
