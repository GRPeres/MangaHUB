const { test, expect } = require('@playwright/test');

async function openCatalogAction(page, action) {
    await page.goto('/catalog');
    await page.getByRole('button', { name: 'Add', exact: true }).click();
    await page.getByText(action, { exact: true }).click();
}

test('mobile title suggestions scroll with the dialog and selecting the last result fills the title', async ({ page }) => {
    await openCatalogAction(page, 'Add manga');
    const title = page.getByRole('textbox', { name: 'Title', exact: true });
    await title.fill('MangaDex');
    const first = page.getByRole('button', { name: 'Use metadata: MangaDex result 1' });
    const last = page.getByRole('button', { name: 'Use metadata: MangaDex result 5' });
    await expect(first).toBeInViewport();
    await expect(last).not.toBeInViewport();
    const dialog = page.getByRole('dialog', { name: 'Add catalog manga' });
    const bounds = await dialog.boundingBox();
    await page.mouse.move(bounds.x + bounds.width / 2, bounds.y + bounds.height * .75);
    await page.mouse.wheel(0, 1250);
    await expect(last).toBeInViewport();
    await last.tap();
    await expect(title).toHaveValue('MangaDex result 5');
});

test('mobile genre picker adds, removes, and submits selected genres', async ({ page }) => {
    await openCatalogAction(page, 'Find titles');
    const genres = page.getByRole('textbox', { name: 'Genres', exact: true });
    await expect(genres).toBeEnabled();
    await genres.fill('Act');
    await page.getByText('Action', { exact: true }).tap();
    await genres.fill('Rom');
    await page.getByText('Romance', { exact: true }).tap();
    const selected = page.locator('[aria-label="Selected genres"]');
    await expect(selected).toContainText('Action');
    await expect(selected).toContainText('Romance');
    await selected.locator('.mud-chip').filter({ hasText: 'Action' }).getByRole('button').tap();
    await expect(selected).not.toContainText('Action');
    const pending = page.waitForRequest(request => new URL(request.url()).pathname === '/api/recommendations'
        && new URL(request.url()).searchParams.get('genres') === 'Romance');
    await page.getByRole('button', { name: 'Apply recommendation filters' }).tap();
    await pending;
});
