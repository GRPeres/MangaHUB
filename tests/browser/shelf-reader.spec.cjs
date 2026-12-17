const { test, expect } = require('@playwright/test');

for (const width of [375, 1366]) {
    test('mixed shelf entry prefers MangaHub and retains tracked fallback at ' + width, async ({ page }) => {
        await page.setViewportSize({ width, height: 800 });
        const id = '11111111-1111-1111-1111-111111111111';
        const url = 'https://example.org/series';
        const entry = { id, title: 'Reader test', authors: '', description: 'Story', coverUrl: '',
            catalogCategory: 'Action', category: '', summary: '', notes: '', mediaType: 'manga',
            readingStatus: 'reading', publishingStatus: 'ongoing', mangaDexId: id, currentChapter: '3',
            fallbackReaderUrl: url, readerPreference: width === 375 ? 'external' : 'hybrid' };
        let opened = 0, prepared = 0;
        await page.addInitScript(() => { window.open = url => { window.lastOpened = url; }; });
        await page.route('**/api/shelf/*/external-reader/opened', route => {
            opened++;
            return route.fulfill({ status: 204 });
        });
        await page.route('**/api/admin/reader-translations/**/cached', route => route.fulfill({ json: {
            0: { target: 'en', width: 512, height: 512, fallback: false,
                bubbles: [{ bounds: [0.2, 0.2, 0.4, 0.2], text: 'Translated dialogue' }] }
        } }));
        await page.route('**/api/manga**', route => {
            const path = new URL(route.request().url()).pathname;
            let json = [entry];
            if (path.endsWith('/sections')) json = { reading: 1, all: 1 };
            if (path.endsWith('/read-options')) json = { ...entry, hasMangaDex: true };
            if (path.endsWith('/prepare')) { prepared++; json = { jobId: id, stage: 'Preparing' }; }
            if (path.includes('/jobs/')) json = { jobId: id, isComplete: true, isFailed: true,
                error: 'No later readable MangaDex chapter is available.' };
            if (path.includes('/jobs/') && prepared === 2) json = { jobId: id, isComplete: true,
                launch: { readerUrl: '/reader/' + id + '/1?translation=' + id + '&target=en', pageCount: 1, chapterNumber: '4' } };
            return route.fulfill({ json });
        });
        await page.goto('/library?section=reading');
        await page.getByRole('button', { name: 'Read', exact: true }).click({ timeout: 5000 });
        await expect(page.getByText('Check the external reader?')).toBeVisible();
        expect(prepared).toBe(1);
        expect(opened).toBe(0);
        await page.getByRole('button', { name: 'Cancel' }).click();
        await page.locator('.mh-card-report-menu:visible button').first().click({ timeout: 3000 });
        await page.getByText('External reader', { exact: true }).filter({ visible: true }).click({ timeout: 3000 });
        await expect.poll(() => opened).toBe(1);
        expect(await page.evaluate(() => window.lastOpened)).toBe(url);
        expect(prepared).toBe(1);
        await page.getByRole('button', { name: 'Read', exact: true }).click({ timeout: 5000 });
        await expect(page.locator('.translation')).toHaveText('Translated dialogue');
        expect(opened).toBe(1);
    });
}
