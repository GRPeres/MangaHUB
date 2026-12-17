const { test, expect } = require('@playwright/test');

async function reader(page) {
    const css = await (await page.request.get('/MangaHub.Web.styles.css')).text();
    const scope = css.match(/\.translated-layer\[(b-[\w-]+)\]/)[1];
    await page.route('**/reader-test', route => route.fulfill({
        contentType: 'text/html',
        body: `<meta name="viewport" content="width=device-width">
            <link rel="stylesheet" href="/MangaHub.Web.styles.css">
            <style>*{box-sizing:border-box;margin:0;padding:0;border:0}</style>
            <div style="position:relative;width:100%;height:600px">
                <img class="reader-page-image" style="width:100%;height:100%">
                <button id="next" style="position:absolute;inset:0 0 0 50%" onclick="this.textContent='Advanced'">Next</button>
                <div class="translated-layer" ${scope}>
                    ${[20,26].map(top => `<button class="sample" ${scope} style="left:72%;top:${top}%;width:22%;height:8%">
                        <span class="translation" ${scope}>I was hoping we could finish reading the story together tonight!</span>
                    </button>`).join('')}
                </div>
            </div>
            <script type="module">
                import {watchReader} from '/extraction-preview.js';
                const canvas = document.createElement('canvas');
                const ctx = canvas.getContext('2d');
                ctx.fillStyle = '#888';
                ctx.fillRect(0,0,300,150);
                document.querySelector('img').src = canvas.toDataURL();
                watchReader(document.querySelector('.translated-layer'));
            </script>`
    }));
    await page.goto('/reader-test');
}

test('mobile dialogue fits and taps advance through overlapping artwork bubbles', async ({ page }) => {
    await reader(page);
    const text = page.locator('.translation');
    await expect(text.first()).toHaveAttribute('style', /font-size/);
    for (const width of [375, 320]) {
        await page.setViewportSize({ width, height: 760 });
        await expect(page.locator('.compact')).toHaveCount(0);
        await expect.poll(() => text.evaluateAll(nodes => nodes.every(n =>
            n.scrollWidth <= n.clientWidth && n.scrollHeight <= n.clientHeight &&
            parseFloat(getComputedStyle(n).fontSize) < 12))).toBe(true);
    }
    const box = await text.first().boundingBox();
    expect(box.y + box.height).toBeLessThanOrEqual((await text.last().boundingBox()).y + 1);
    await page.touchscreen.tap(box.x + box.width / 2, box.y + box.height / 2);
    await expect(page.locator('#next')).toHaveText('Advanced');
});

test.describe('desktop', () => {
    test.use({ isMobile: false, hasTouch: false, viewport: { width: 1280, height: 800 } });
    test('compact bubbles remain interactive', async ({ page }) => {
        await reader(page);
        await expect(page.locator('.compact')).toHaveCount(2);
        await expect(page.locator('.sample').first()).toBeEnabled();
    });
});
