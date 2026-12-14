const { defineConfig } = require('@playwright/test');

module.exports = defineConfig({
    testDir: '.',
    workers: 1,
    use: {
        baseURL: 'http://127.0.0.1:5182',
        viewport: { width: 375, height: 760 },
        isMobile: true,
        hasTouch: true,
        trace: 'retain-on-failure',
    },
    webServer: {
        command: 'node fixture.cjs',
        url: 'http://127.0.0.1:5182',
        reuseExistingServer: false,
    },
});
