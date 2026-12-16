"""Repeatable, loopback-only extraction and translation checks. No provider by default."""
import argparse
import hashlib
import http.cookiejar
import json
import math
import re
import statistics
import sys
import time
import unicodedata
import urllib.error
import urllib.request
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path('.artifacts/lab-benchmark')
BASE = 'http://localhost:15089'
API = '/api/admin/text-extraction'


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def login():
    client = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect(),
                                         urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))

    def call(path='', data=None):
        url = BASE + (path if path.startswith('/auth/') else API + path)
        body = None if data is None else json.dumps(data).encode()
        with client.open(urllib.request.Request(url, body, {'Content-Type': 'application/json',
                                                            'Origin': BASE}), timeout=95) as response:
            return json.load(response)

    user = call('/auth/login', json.loads(sys.stdin.readline()))
    if user['role'] != 'admin':
        raise ValueError('Staging administrator required')
    return call


def digest(data):
    return hashlib.sha256(json.dumps(data, sort_keys=True).encode()).hexdigest()


def wait(call, job, seconds):
    deadline = time.monotonic() + seconds
    while job['state'] in ('Queued', 'Running', 'Waiting for memory'):
        if time.monotonic() > deadline:
            call('/cancel', job['id'])
            raise TimeoutError('OCR deadline exceeded')
        time.sleep(.6)
        update = call('/run')
        if not update or update['id'] != job['id']:
            raise ValueError('Lab run replaced')
        job = update
    if job['state'] != 'Completed':
        raise RuntimeError(job.get('error') or job['state'])
    return job


def extract(call, chapter, index, engine, fresh):
    job = call('/run', dict(chapterId=chapter, pageIndex=index, engine=engine,
                            mode='measure' if fresh else 'page', direction='auto'))
    wait(call, job, 150)
    page = call(f'/page/{chapter}/{index}')
    return next(r for r in page['results'] if r['engine'] == engine and r['direction'] == 'auto')


def eligible(result):
    return [r for r in result['output']['regions']
            if r['type'] in ('dialogue', 'narration', 'uncertain') and r['text'].strip()]


def source_key(result):
    return digest([result['page'], result['engine'], result['engineVersion'], result['output']['regions']])


def dialogue_counts(result):
    regions = eligible(result)
    texts = {normalize(r['text']) for r in regions if r['type'] == 'dialogue'}
    # Reject credit and promo pages even when some of their lines look like speech.
    if any(re.search(r'https?://|discord\.gg|scanlations?|translated by|typesett(?:er|ing)|support us|recruiting',
                     text) for text in texts):
        return 0, 0
    counts = [sum(ch.isalpha() for ch in text) for text in texts]
    distinct = sum(n >= 3 for n in counts)
    if distinct < .6 * len(regions):
        return 0, 0
    return distinct, sum(min(n, 60) for n in counts)


def build_panel(chapters, language, engine, size, probe=None):
    # Interleave storage variants and take at most one page per series.
    pools = defaultdict(list)
    for c in chapters:
        if c['language'] == language and engine in c['engines'] and c['pages'] >= (5 if probe else 1):
            pools[c['quality'], c['archived']].append(c)
    for pool in pools.values():
        pool.sort(key=lambda c: digest(c['id']))
    seen, panel = set(), []
    probes = 0
    while len(panel) < size and any(pools.values()):
        for key in sorted(pools):
            if not pools[key] or len(panel) == size:
                continue
            c = pools[key].pop()
            if c['series'] in seen:
                continue
            index = int(digest(c['id'])[:8], 16) % c['pages']
            if probe:
                # Try at most two interior pages per chapter, with a hard total OCR budget.
                margin = max(2, c['pages'] // 5)
                candidates = sorted(range(margin, c['pages'] - margin), key=lambda i: digest([c['id'], i]))
                for index in candidates[:2]:
                    if probes >= size * 6:
                        raise ValueError(f'OCR sampling limit reached: found {len(panel)}/{size} dialogue pages')
                    probes += 1
                    count, letters = dialogue_counts(probe(c['id'], index))
                    if count >= 4 and letters >= 60:
                        print(f'Dialogue page {len(panel)+1}: {count} distinct lines after {probes} probes', flush=True)
                        break
                else:
                    continue
            seen.add(c['series'])
            panel.append(dict(chapter=c['id'], index=index, quality=c['quality'], archived=c['archived']))
    if len(panel) != size:
        raise ValueError(f'Only {len(panel)} distinct eligible series; reduce --pages')
    return panel


def normalize(text):
    return ' '.join(unicodedata.normalize('NFKC', text).casefold().split())


def similarity(a, b):
    # Character trigram F1 measures wording overlap, NOT semantic correctness.
    def grams(s):
        s = '  ' + normalize(s) + '  '
        return Counter(s[i:i+3] for i in range(len(s)-2))
    left, right = grams(a), grams(b)
    return 2 * sum((left & right).values()) / (sum(left.values()) + sum(right.values()))


def assess(result, batch, reference):
    page = result['page']
    lines = batch['lines']
    actual = {line['id']: line['translation'].strip() for line in lines}
    skipped = {line['id']: line['skipReason'] for line in lines if line.get('skipReason')}
    expected = {r['id']: r['text'] for r in eligible(result)}
    if (batch['pages'] != [page] or len(lines) != len(actual) or actual.keys() != expected.keys()
            or any(reason not in ('credits','watermark','page-number','effect','unreadable') for reason in skipped.values())
            or any(line['page'] != page['pageIndex'] for line in lines)
            or any(bool(text) == (key in skipped) for key, text in actual.items())):
        raise ValueError('Page, count or region mismatch')
    unchanged, number_flags, overlaps = [], [], []
    for key, text in actual.items():
        if key in skipped:
            if reference.get(str(key)):
                overlaps.append(0)
            continue
        original = expected[key]
        if normalize(text) == normalize(original):
            unchanged.append(key)
        if Counter(re.findall(r'\d+', text)) != Counter(re.findall(r'\d+', original)):
            number_flags.append(key)
        if reference.get(str(key)):
            overlaps.append(similarity(reference[str(key)], text))
    return dict(lines=len(actual)-len(skipped), skipped=skipped, textFallback=batch.get('textFallback', False),
                unchanged=unchanged, numberFlags=number_flags, overlaps=overlaps,
                images=batch['images'], ms=batch['elapsedMs'], input=batch['inputTokens'],
                output=batch['outputTokens'], model=batch.get('model'))


def summary(rows):
    groups = defaultdict(list)
    for row in rows:
        groups[row['quality'], row['mode']].append(row)
    totals = []
    for (quality, mode), group in sorted(groups.items()):
        ok = [r for r in group if 'error' not in r]
        latencies = sorted(r['ms'] for r in ok if not r.get('cold'))
        scores = [v for r in ok for v in r.get('overlaps', [])]
        tokens = [n for r in ok for n in (r.get('input'), r.get('output'))]
        translated = sum(r['lines'] for r in ok)
        requested = translated + sum(len(r.get('skipped', {})) for r in ok)
        totals.append(dict(quality=quality, mode=mode, attempted=len(group), passed=len(ok),
            translationCoverage=translated/requested if requested and mode in ('text','hybrid','image') else None,
            failed=len(group)-len(ok), regions=sum(r['lines'] for r in ok),
            skipped=sum(len(r.get('skipped', {})) for r in ok),
            textFallbacks=sum(r.get('textFallback', False) for r in ok),
            coldMs=[r['ms'] for r in ok if r.get('cold')], warmOrRequestCount=len(latencies),
            medianMs=statistics.median(latencies) if latencies else None,
            p95Ms=latencies[math.ceil(.95*len(latencies))-1] if latencies else None,
            peakMiB=max((r['peakMiB'] for r in ok if r.get('peakMiB') is not None), default=None),
            images=sum(r.get('images', 0) for r in ok),
            reportedTokens=sum(tokens) if tokens and None not in tokens else None,
            unchanged=sum(len(r.get('unchanged', [])) for r in ok),
            numberFlags=sum(len(r.get('numberFlags', [])) for r in ok),
            reviewedLines=len(scores), wordingF1=statistics.mean(scores) if scores else None))
    return totals


def save(path, data):
    tmp = path.with_suffix('.tmp')
    tmp.write_text(json.dumps(data, indent=2, ensure_ascii=False), encoding='utf-8')
    tmp.replace(path)


def gate(scores, language, engine):
    groups = [s for s in scores if s['language'] == language and s['engine'] == engine]
    issues = []
    if sum(s['pages'] for s in groups) < 30:
        issues.append('Insufficient evidence: need 30 reviewed pages')
    if sum(s.get('effectCount', 0) for s in groups) < 20:
        issues.append('Insufficient evidence: need 20 reviewed sound effects')
    for s in groups:
        limits = dict(recall=.95, precision=.95, placement=.95, accuracy=.95, order=.90, speechRetained=.95)
        for key, minimum in limits.items():
            if s.get(key) is None or s[key] < minimum:
                issues.append(f"{s['quality']}: {key} missing or below {minimum}")
        if s.get('effectCount') and s.get('effectLeakage') != 0:
            issues.append(f"{s['quality']}: sound effects leaked or not scored")
        if s.get('warmMs') is None or s['warmMs'] > 5000:
            issues.append(f"{s['quality']}: warm mean missing or above 5s")
        if s.get('peakMiB') is None or s['peakMiB'] >= 768:
            issues.append(f"{s['quality']}: peak memory missing or at least 768 MiB")
    return issues


def run(args, call):
    state = call()
    if not state['enabled'] or (args.modes and not state['canTranslate']):
        raise ValueError('Requested staging capability is disabled')
    if args.modes and args.language == args.target.lower():
        raise ValueError('Select a different target language')
    ROOT.mkdir(parents=True, exist_ok=True)
    stamp = datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%S%fZ')
    if args.gate:
        scores = []
        if state['references']:
            job = call('/run', dict(chapterId='00000000-0000-0000-0000-000000000000',
                                    pageIndex=0, engine=args.engine, mode='benchmark', direction='auto'))
            scores = wait(call, job, 3600)['scores']
        problems = gate(scores, args.language, args.engine)
        result = dict(language=args.language, engine=args.engine, scores=scores, blockers=problems)
        save(ROOT / f'gate-{stamp}.json', result)
        print(json.dumps(result, indent=2))
        return 2 if problems else 0
    path = ROOT / f'{args.panel}.json'
    settings = dict(language=args.language, engine=args.engine, target=args.target)
    if args.dialogue:
        settings['sampling'] = 'dialogue-v1'
    if path.exists():
        panel = json.loads(path.read_text(encoding='utf-8'))
        if panel['settings'] != settings or len(panel['pages']) != args.pages:
            raise ValueError('Panel settings changed. Use a new panel name.')
    else:
        if args.modes:
            raise ValueError('Run locally first and inspect the panel before enabling OpenAI.')
        probe = (lambda chapter, index: extract(call, chapter, index, args.engine, False)) if args.dialogue else None
        panel = dict(settings=settings, pages=build_panel(state['chapters'], args.language, args.engine, args.pages, probe))
        save(path, panel)
    if args.pages * len(args.modes) > args.request_limit:
        raise ValueError('Worst-case request count exceeds --request-limit')
    retries = args.request_limit - args.pages * len(args.modes)
    report = ROOT / f'{args.panel}-{stamp}.json'
    rows = []
    print('Report:', report, flush=True)
    for page in panel['pages']:
        chapter, index = page['chapter'], page['index']
        meta = dict(chapter=chapter, index=index, quality=page['quality'], archived=page['archived'])
        row = dict(meta, mode='fresh-ocr' if args.fresh else 'ocr-record')
        rows.append(row)
        try:
            result = extract(call, chapter, index, args.engine, args.fresh)
            output = result['output']
            if result['language'] != args.language or result['quality'] != page['quality']:
                raise ValueError('Page metadata changed')
            if 'hash' not in page:
                if args.modes:
                    raise ValueError('Unverified page')
                page['hash'] = result['page']['hash']
            if result['page'] != dict(chapterId=chapter, pageIndex=index, hash=page['hash']):
                raise ValueError('Page changed')
            key = source_key(result)
            if args.modes and (page.get('source') != key or result['engineVersion'] in ('ocr-2','ocr-3')):
                raise ValueError('OCR changed or legacy effects filter. Recheck locally with updated staging.')
            if page.get('source') != key:
                if any(page.get('reference', {}).values()):
                    raise ValueError('Reviewed OCR changed; use a new panel')
                page.update(source=key, reference={str(r['id']): '' for r in eligible(result)})
                save(path, panel)
            row.update(version=result['engineVersion'], source=key, lines=len(eligible(result)),
                       effects=sum(r['type']=='effect' for r in output['regions']),
                       uncertain=sum(r['type']=='uncertain' for r in output['regions']),
                       ms=output['elapsedMs'], peakMiB=output.get('peakMiB'), cold=output['cold'])
        except (OSError, ValueError, RuntimeError, StopIteration) as exc:
            row['error'] = str(exc) or type(exc).__name__
        if 'error' not in row and row['lines']:
            for mode in args.modes:
                attempt = dict(meta, mode=mode)
                rows.append(attempt)
                try:
                    batch = call('/translate', dict(chapterId=chapter, start=index, count=1,
                        engine=args.engine, direction='auto', mode=mode, target=args.target,
                        expectedPageHash=page['hash'], allowTextFallback=retries > 0))
                    if batch.get('textFallback'):
                        retries -= 1
                    attempt.update(assess(result, batch, page['reference']))
                except (ValueError, OSError) as exc:
                    attempt['error'] = str(exc)
                    break
        failed = any('error' in r for r in rows)
        save(report, dict(settings=settings, panel=digest(panel), modes=args.modes,
                          complete=not failed and page == panel['pages'][-1],
                          summary=summary(rows), rows=rows))
        print(f'{chapter} page {index+1}:', rows[-1].get('error','OK'), flush=True)
        if failed:
            return 1
    print(json.dumps(summary(rows), indent=2))
    if args.modes and not any(r['mode'] in args.modes and r['lines'] for r in rows):
        print('No regions translated. Check the panel and skip reasons.')
        return 2
    return 0


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--panel', default='english')
    parser.add_argument('--language', default='en')
    parser.add_argument('--target', default='pt-BR', choices=['pt-BR','en','es','ja','fr'])
    parser.add_argument('--engine', default='small', choices=['small','hybrid','manga','korean'])
    parser.add_argument('--fresh', action='store_true')
    parser.add_argument('--dialogue', action='store_true', help='Select dialogue-rich interior pages using local OCR')
    parser.add_argument('--gate', action='store_true', help='Score reviewed OCR references locally, no translation')
    parser.add_argument('--pages', type=int, default=5)
    parser.add_argument('--request-limit', type=int, default=0)
    parser.add_argument('--modes', nargs='+', default=[], choices=['text','hybrid','image'])
    args = parser.parse_args()
    if (args.gate and (args.modes or args.dialogue) or not re.fullmatch(r'[a-zA-Z0-9_-]{1,48}', args.panel) or not 1 <= args.pages <= 60
            or len(set(args.modes)) != len(args.modes) or not 0 <= args.request_limit <= 180):
        parser.error('Invalid panel name, page count, request limit or duplicate mode')
    sys.exit(run(args, login()))
