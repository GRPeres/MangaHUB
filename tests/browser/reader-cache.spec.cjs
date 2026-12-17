const { test, expect } = require('@playwright/test');

const chapter = '11111111-1111-1111-1111-111111111111';
const session = '22222222-2222-2222-2222-222222222222';
const translation = i => ({ target: 'en', width: 512, height: 512, fallback: false,
    bubbles: [{ bounds: [0.2, 0.2, 0.4, 0.2], text: 'Dialogue ' + i }] });

for (const complete of [true, false]) {
    test('reader bulk cache ' + (complete ? 'fully ready' : 'preloads only missing pages'), async ({ page }) => {
        const requests = [];
        const image = await (await page.request.get('/icon-512.png')).body();
        await page.route('**/api/read/**', route => route.fulfill({ contentType: 'image/png', body: image }));
        await page.route('**/api/admin/reader-translations/**', route => {
            const path = route.request().url().split('/');
            if (path.at(-1) === 'cached') {
                requests.push('cached');
                const indices = complete ? [0,1,2,3,4,5] : [0,2];
                return route.fulfill({ json: Object.fromEntries(indices.map(i => [i, translation(i)])) });
            }
            const index = Number(path.at(-2));
            requests.push(index);
            return route.fulfill({ contentType: 'application/x-ndjson',
                body: JSON.stringify({ generating: true }) + '\n' + JSON.stringify({ generating: false, page: translation(index) }) + '\n' });
        });
        await page.goto('/reader/' + chapter + '/6?translation=' + session + '&target=en');
        await expect(page.locator('.translation')).toHaveText('Dialogue 0');
        await expect.poll(() => requests).toEqual(complete ? ['cached'] : ['cached', 1, 3]);
        await page.locator('.reader-page-hit-area-next').tap();
        await expect(page.locator('.translation')).toHaveText('Dialogue 1');
        await expect(page.locator('.translation-state')).toHaveCount(0);
        await expect.poll(() => requests).toEqual(complete ? ['cached'] : ['cached', 1, 3, 4]);
    });
}
