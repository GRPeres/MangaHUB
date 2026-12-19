const { test, expect } = require('@playwright/test');

async function reader(page) {
    const css = await (await page.request.get('/MangaHub.Web.styles.css')).text();
    const scope = css.match(/\.translated-layer\[(b-[\w-]+)\]/)[1];
    await page.route('**/reader-test', route => route.fulfill({
        contentType: 'text/html',
        body: `<meta name="viewport" content="width=device-width">
            <link rel="stylesheet" href="/MangaHub.Web.styles.css">
            <link rel="stylesheet" href="/css/app.css">
            <style>*{box-sizing:border-box;margin:0;padding:0;border:0}</style>
            <div class="reader-page-frame" style="width:min(100%,400px);height:600px">
                <img class="reader-page-image" style="width:100%;height:100%">
                <div class="translated-layer" ${scope}>
                    <button class="sample" ${scope} style="left:5%;top:10%;width:15%;height:8%">
                        <span class="translation" ${scope}>Back</span>
                    </button>
                    <button class="sample" ${scope} style="left:42%;top:60%;width:15%;height:8%">
                        <span class="translation" ${scope}>Center</span>
                    </button>
                    ${[20,26].map(top => `<button class="sample" ${scope} style="left:72%;top:${top}%;width:22%;height:8%">
                        <span class="translation" ${scope}>I was hoping we could finish reading the story together tonight!</span>
                    </button>`).join('')}
                </div>
                <button class="reader-page-hit-area reader-page-hit-area-previous" onclick="this.textContent='Previous'"></button>
                <button class="reader-page-hit-area reader-page-hit-area-next" onclick="this.textContent='Advanced'"></button>
            </div>
            <script type="module">
                import {watchReader} from '/extraction-preview.js';
                const canvas = document.createElement('canvas');
                canvas.width = 400;
                canvas.height = 600;
                const ctx = canvas.getContext('2d');
                ctx.fillStyle = '#888';
                ctx.fillRect(0,0,400,600);
                document.querySelector('img').src = canvas.toDataURL();
                watchReader(document.querySelector('.translated-layer'));
            </script>`
    }));
    await page.goto('/reader-test');
}

test('mobile dialogue fits and taps advance through overlapping artwork bubbles', async ({ page }) => {
    await reader(page);
    const text = page.locator('.sample:nth-child(n+3) .translation');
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
    await expect(page.locator('.reader-page-hit-area-next')).toHaveText('Advanced');
    const left = await page.locator('.translation').first().boundingBox();
    await page.touchscreen.tap(left.x + left.width / 2, left.y + left.height / 2);
    await expect(page.locator('.reader-page-hit-area-previous')).toHaveText('Previous');
});

test('reader uses opaque black and white backgrounds and follows text axes', async ({ page }) => {
    await page.setViewportSize({ width: 400, height: 760 });
    await reader(page);
    await expect(page.locator('.translation').first()).toHaveAttribute('style', /font-size/);
    await page.evaluate(() => {
        const canvas = document.createElement('canvas');
        canvas.width = 400;
        canvas.height = 600;
        const ctx = canvas.getContext('2d');
        ctx.fillStyle = '#fee1be';
        ctx.fillRect(0, 0, 400, 600);
        const gradient = ctx.createLinearGradient(0, 180, 0, 260);
        gradient.addColorStop(0, '#182147');
        gradient.addColorStop(1, '#586674');
        ctx.fillStyle = gradient;
        ctx.fillRect(0, 180, 400, 80);
        for (let i=0; i<400; i+=6) {
            ctx.fillStyle = ['#212121','#757575','#555555','#eee','#aaa'][i/6%5];
            ctx.fillRect(i, 300, 6, 120);
        }
        const nodes = document.querySelectorAll('.sample');
        const boxes = [[40,40,200,100],[40,180,200,80],[40,320,200,80],[310,20,40,200]];
        boxes.forEach(([x,y,w,h],i) => {
            Object.assign(nodes[i].style, { left:x/4+'%', top:y/6+'%', width:w/4+'%', height:h/6+'%' });
            nodes[i].firstElementChild.textContent = ['Across the valley','At midnight','The wind rose.','A distant voice'][i];
        });
        nodes[0].dataset.lines = JSON.stringify([[[.1,.18],[.575,40/600],[.6,72/600],[.125,140/600]]]);
        document.querySelector('img').src = canvas.toDataURL();
    });
    const text = page.locator('.translation');
    await expect(text.first()).toHaveCSS('rotate', /-19.*deg/);
    await expect(text.first()).toHaveCSS('background-color', 'rgb(255, 255, 255)');
    await expect(text.first()).toHaveCSS('color', 'rgb(0, 0, 0)');
    await expect(text.nth(1)).toHaveCSS('background-color', 'rgb(0, 0, 0)');
    await expect(text.nth(1)).toHaveCSS('color', 'rgb(255, 255, 255)');
    await expect(text.nth(2)).toHaveCSS('background-color', 'rgb(0, 0, 0)');
    expect(await text.evaluateAll(nodes => nodes.every(node =>
        getComputedStyle(node, '::before').content === 'none' &&
        getComputedStyle(node).backgroundImage === 'none'))).toBe(true);
    await expect(text.last()).toHaveCSS('rotate', '90deg');
    await expect(page.locator('.compact')).toHaveCount(0);
    await page.setViewportSize({ width: 320, height: 760 });
    await expect(page.locator('.translated-layer')).toHaveCSS('height', '480px');
});

test('ink and tinted paper never bleed through the translated box', async ({ page }) => {
    await reader(page);
    await expect(page.locator('.translation').first()).toHaveAttribute('style', /font-size/);
    await page.evaluate(() => {
        const canvas = document.createElement('canvas');
        canvas.width = 400;
        canvas.height = 600;
        const ctx = canvas.getContext('2d');
        ctx.fillStyle = '#888';
        ctx.fillRect(0,0,400,600);
        ctx.fillStyle = '#5858bb';
        ctx.fillRect(174,367,48,34);
        ctx.fillStyle = 'black';
        ctx.fillRect(197,367,2,34);
        document.querySelector('img').src = canvas.toDataURL();
    });
    const center = page.locator('.translation').nth(1);
    await expect(center).toHaveCSS('background-color', 'rgb(0, 0, 0)');
    await expect(page.locator('.translation').first()).toHaveCSS('background-color', 'rgb(255, 255, 255)');
});

test.describe('desktop', () => {
    test.use({ isMobile: false, hasTouch: false, viewport: { width: 1280, height: 800 } });
    test('desktop page turns win at both edges while center bubbles remain interactive', async ({ page }) => {
        await reader(page);
        await expect(page.locator('.translation').first()).toHaveAttribute('style', /font-size/);
        await page.locator('.sample').nth(1).click({ trial: true });
        for (const index of [0, 2]) {
            const box = await page.locator('.translation').nth(index).boundingBox();
            await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
        }
        await expect(page.locator('.reader-page-hit-area-next')).toHaveText('Advanced');
        await expect(page.locator('.reader-page-hit-area-previous')).toHaveText('Previous');
    });
});
