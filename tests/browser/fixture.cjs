const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(__dirname, '../../.artifacts/browser-wwwroot/wwwroot');
const mime = { '.html': 'text/html', '.json': 'application/json', '.js': 'text/javascript',
    '.css': 'text/css', '.wasm': 'application/wasm', '.png': 'image/png', '.svg': 'image/svg+xml' };
const rows = Array.from({ length: 5 }, (_, i) => ({
    source: 'mangadex', sourceId: 'demo-' + i, title: 'MangaDex result ' + (i + 1),
    authors: 'Sample creator', coverUrl: '/icon-512.v2.png', category: 'Action',
    description: 'A sample adventure long enough to exercise mobile scrolling.',
    mediaType: 'manga', publishingStatus: 'ongoing', chapterCount: 50,
    firstPublishYear: 2023, openLibraryKey: '', myAnimeListId: '', mangaDexId: 'demo-' + i, mangaUpdatesId: '',
}));
const user = { id: '00000000-0000-0000-0000-000000000001', username: 'Preview',
    role: 'admin', preferredLanguage: 'en', sessionToken: '' };

http.createServer((req, res) => {
    const url = new URL(req.url, 'http://127.0.0.1');
    if (url.pathname === '/api/metadata/search/stream') {
        res.writeHead(200, { 'content-type': 'application/x-ndjson' });
        res.end(JSON.stringify(rows) + '\n');
    } else if (url.pathname === '/api/recommendations') {
        res.writeHead(200, { 'content-type': 'application/json' });
        res.end(JSON.stringify({ picks: [], seeds: [], genreOptions: ['Action', 'Adventure', 'Romance'] }));
    } else if (url.pathname.startsWith('/api/') || url.pathname.startsWith('/auth/')) {
        const data = url.pathname === '/auth/me' ? user : url.pathname.includes('count') ? 0 : [];
        res.writeHead(200, { 'content-type': 'application/json' });
        res.end(JSON.stringify(data));
    } else {
        const resolved = path.resolve(root, '.' + url.pathname);
        if (!resolved.startsWith(root + path.sep) && resolved !== root) {
            res.writeHead(404).end();
            return;
        }
        const file = fs.existsSync(resolved) && fs.statSync(resolved).isFile()
            ? resolved : path.join(root, 'index.html');
        res.writeHead(200, { 'content-type': mime[path.extname(file)] || 'application/octet-stream' });
        fs.createReadStream(file).pipe(res);
    }
}).listen(5182, '127.0.0.1');
