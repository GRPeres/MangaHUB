const { test, expect } = require('@playwright/test');

const chapter = '11111111-1111-1111-1111-111111111111';
const session = '22222222-2222-2222-2222-222222222222';
const translation = i => ({ target: 'en', width: 512, height: 512, fallback: false,
    bubbles: [{ bounds: [0.2, 0.2, 0.4, 0.2], text: 'Dialogue ' + i }] });

test('translation font switches in place and persists across reloads', async ({ page }) => {
    const image = await (await page.request.get('/icon-512.v2.png')).body();
    await page.route('**/api/read/**', route => route.fulfill({ contentType: 'image/png', body: image }));
    let calls = 0;
    await page.route('**/api/admin/reader-translations/**', route => {
        calls++;
        const data = translation(0);
        data.bubbles[0].allCaps = true;
        data.bubbles.push({ bounds: [0.1, 0.6, 0.3, 0.1], text: 'SKIP' });
        return route.fulfill({ json: { 0: data, 1: data } });
    });
    await page.goto('/reader/' + chapter + '/2?translation=' + session + '&target=en');
    const bubble = page.locator('.translation');
    await expect(page.locator('.translated-layer .sample')).toHaveCount(1);
    await expect(bubble).toHaveText('Dialogue 0');
    await expect(bubble).toHaveCSS('font-family', /Comic Neue/);
    await expect(page.locator('.translated-layer')).toHaveAttribute('data-background','advanced');
    await expect(bubble).toHaveAttribute('data-paper', /classic|solid|gradient|artwork/);
    await expect.poll(() => page.evaluate(() => [...document.fonts].some(f =>
        f.family.includes('Comic Neue') && f.status === 'loaded'))).toBe(true);
    await page.locator('[aria-label="Reader settings"]').tap();
    await page.locator('.reader-settings-menu .mud-select').last().tap();
    await page.getByText('Match original style', { exact: true }).tap();
    await expect(bubble).toHaveCSS('text-transform', 'uppercase');
    expect(calls).toBe(1);
    await page.reload();
    await expect(bubble).toHaveCSS('text-transform', 'uppercase');
    await page.locator('[aria-label="Reader settings"]').tap();
    await page.locator('.reader-settings-menu').getByText('Advanced', { exact: true }).tap();
    await page.getByText('Classic', { exact: true }).tap();
    await expect(page.locator('.translated-layer')).toHaveAttribute('data-background','classic');
    await page.reload();
    await expect(page.locator('.translated-layer')).toHaveAttribute('data-background','classic');
});

test('opening dialogue renders while the remaining cached pages are still loading', async ({page}) => {
    const image = await (await page.request.get('/icon-512.v2.png')).body();
    await page.route('**/api/read/**', route => route.fulfill({ contentType: 'image/png', body: image }));
    let release;
    const pending = new Promise(resolve => release = resolve);
    const requests = [];
    await page.route('**/api/admin/reader-translations/**', async route => {
        const opening = new URL(route.request().url()).searchParams.get('opening');
        requests.push(opening);
        if (opening === 'False') await pending;
        const indices = opening === 'True' ? [0,1,2,3] : [4,5,6,7,8];
        return route.fulfill({ json: Object.fromEntries(indices.map(i => [i, translation(i)])) });
    });
    await page.goto('/reader/' + chapter + '/9?translation=' + session + '&target=en');
    try {
        await expect(page.locator('.translation')).toHaveText('Dialogue 0');
        await expect.poll(() => requests).toEqual(['True','False']);
    } finally { release(); }
});

test('finishing a completed series returns directly to the shelf', async ({page}) => {
    const image = await (await page.request.get('/icon-512.v2.png')).body();
    await page.route('**/api/read/**', route => route.fulfill({ contentType:'image/png', body:image }));
    await page.route('**/api/manga/**', route => {
        const path = new URL(route.request().url()).pathname;
        if (path.includes('current-chapter-read')) return route.fulfill({json:true});
        if (path.endsWith('/prepare') || path.includes('/jobs/'))
            return route.fulfill({json:{jobId:session,isComplete:true,isSeriesComplete:true,progress:100}});
        if (path.includes('languages')) return route.fulfill({json:{languages:['en']}});
        return route.fallback();
    });
    await page.goto('/reader/' + chapter + '/1?entryId=' + session + '&source=mangadex&language=en&chapter=58');
    await page.locator('.reader-page-hit-area-next').tap();
    await expect(page).toHaveURL(/\/library/);
});

for (const complete of [true, false]) {
    test('reader bulk cache ' + (complete ? 'fully ready' : 'preloads only missing pages'), async ({ page }) => {
        const requests = [];
        const image = await (await page.request.get('/icon-512.v2.png')).body();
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

for (const limited of [false, true]) {
    test(limited ? 'daily limit stops preloads until manual retry' : 'interrupted preload recovers on arrival without blocking later pages', async ({ page }) => {
        const requests = [];
        const image = await (await page.request.get('/icon-512.v2.png')).body();
        await page.route('**/api/read/**', route => route.fulfill({ contentType: 'image/png', body: image }));
        await page.route('**/api/admin/reader-translations/**', route => {
            const path = route.request().url().split(chapter + '/').pop();
            if (path === 'cached') return route.fulfill({ json: { 0: translation(0), 3: translation(3), 4: translation(4) } });
            requests.push(path);
            if (path === '1') return route.fulfill({ json: translation(1) });
            const event = requests.length > 1
                ? { generating: false, page: translation(parseInt(path)) }
                : limited ? { generating: false, budgetExhausted: true, error: 'Daily limit reached' } : { generating: true };
            return route.fulfill({ contentType: 'application/x-ndjson', body: JSON.stringify(event) + '\n' });
        });
        await page.goto('/reader/' + chapter + '/6?translation=' + session + '&target=en');
        await expect(page.locator('.translation')).toHaveText('Dialogue 0');
        await expect.poll(() => requests).toEqual(limited ? ['1/stream'] : ['1/stream', '2/stream']);
        await page.locator('.reader-page-hit-area-next').tap();
        if (limited) {
            const retry = page.getByRole('button', { name: 'Retry translation' });
            await expect(retry).toBeVisible();
            expect(requests).toEqual(['1/stream']);
            await retry.tap();
        }
        await expect(page.locator('.translation')).toHaveText('Dialogue 1');
        await expect(page.locator('.translation-state')).toHaveCount(0);
        await expect.poll(() => requests).toEqual(limited ? ['1/stream', '1/stream', '2/stream'] : ['1/stream', '2/stream', '1']);
    });
}
