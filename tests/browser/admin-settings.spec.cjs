const { test, expect } = require('@playwright/test');

for (const width of [375, 1366]) {
    test('admin settings and translation budget at ' + width, async ({ page }) => {
        await page.setViewportSize({ width, height: 800 });
        let policy = { enabled: true, dailyPages: 100, mode: 'hybrid' };
        await page.route('**/api/admin/reader-translations/*', route => {
            if (route.request().method() === 'POST') policy = route.request().postDataJSON();
            const timings = [{
                path:'Reading', title:'Long series title with many words', chapter:'15.1', mode:'hybrid',
                finished:'2026-02-01T00:00:00Z', outcome:'Completed', pages:15, ocrCalls:12,
                totalMs:12000, stages:{OCR:3000,Provider:9000},
                calls:[{pages:15,imageBytes:2048,inputTokens:700,outputTokens:500,ms:9000,received:true}]
            }];
            timings.push({...timings[0],title:'Another series',finished:'2026-02-04T12:00:00Z',totalMs:16000});
            return route.fulfill({ json: { policy, used: 42, groups: [], reports: [], timings } });
        });
        await page.goto(width === 375 ? '/admin/translation-beta' : '/admin/settings');
        await expect(page.getByText('42 / 100 pages used today')).toBeVisible();
        await expect(page.getByRole('button', { name: 'Settings', exact: true })).toBeVisible();
        await page.getByLabel('Daily page budget (UTC)').fill('500');
        await page.getByRole('button', { name: 'Save', exact: true }).click();
        await expect(page.getByText('42 / 500 pages used today')).toBeVisible();
        expect(policy).toEqual({ enabled: true, dailyPages: 500, mode: 'hybrid' });
        await page.getByText('Translation performance',{exact:true}).click();
        await page.locator('summary').filter({hasText:'Long series'}).click();
        const expanded = page.locator('details[open]');
        await expect(expanded.getByText(/Tokens in: 700/)).toBeVisible();
        await expect(expanded.getByText('Provider',{exact:true})).toBeVisible();
        await expect(page.getByText(/2 successful/)).toBeVisible();
        const date = page.getByText('All 14 days',{exact:true}).first();
        await date.evaluate(el => el.scrollIntoView({block:'center',behavior:'instant'}));
        await date.click();
        const option = page.getByRole('option',{name:'2026-02-04'});
        await expect(option).toBeVisible();
        await option.evaluate(async el => {
            const menu = el.closest('.mud-popover');
            if (menu) await Promise.allSettled(menu.getAnimations({subtree:true}).map(a=>a.finished));
        });
        await option.click();
        await expect(page.getByText(/1 successful/)).toContainText('16.00 s');
        await expect(page.locator('summary').filter({hasText:'Long series'})).toHaveCount(0);
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
    });
}
