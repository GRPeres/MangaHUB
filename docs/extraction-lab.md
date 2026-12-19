# Text extraction lab (dev only)

Use **Operations > Test text extraction** as a real admin. OCR runs locally
without LLM calls. Only optional translation trials and the separately gated
reader beta use OpenAI. No runtime model downloads or images in PostgreSQL.

## Admin reader beta

Off by default. Deploy the dev API and web together, with one API replica,
working OCR and an authorized lab translator. In staging set LAB_TRANSLATE=true,
LAB_READER_BETA=true and LAB_READER_PAGES=50 (or set the API environment keys
MangaHub__Extraction__TranslationEnabled, MangaHub__Extraction__Beta__Enabled and
MangaHub__Extraction__Beta__DailyPages respectively). Optionally restrict eligible
admins using MangaHub__Extraction__Beta__Accounts__0, __1, etc. with account UUIDs.
Test accounts and non-admins cannot participate. No manual schema migration.
Use a staging shelf with a MangaDex title. The beta uses the reader's own
MangaDexCachePath, **not** the lab's read-only inventory snapshot.

Under Account > Reading opt in or out. The first supported language fallback
offers enrollment; declining retains the original choices. Enrollment checks
native languages first, then reuses matching versioned pages for the source
chapter in preferred target order. Targets: en, pt-BR, pt, fr, es, ja.
Translations stay in PostgreSQL across archival. The cache uses MangaDex title
and chapter IDs, page count and index, and translation version. Original and
Data Saver share normalized bubbles, with separate page hashes recorded on
first use of each encoding. A change to a known hash requires a fresh translation.
Startup imports legacy entries that still have their local chapter mapping.
Opt-in includes background translation. Release sync already collects all languages.
The existing prefetch job checks the next update for Reading and On hiatus,
and the opening chapter of Planned entries. Reader look-ahead has priority over
updates, then Planned. There is no translation of the historical backlog.
Background translation collects ordered OCR text, types and coordinates one page
at a time, releasing the reader lock between pages. It sends the untranslated
pages together. A group closes at chapter end, the remaining page allowance,
48 dialogue pages, 240 regions or 32,000 source characters, whichever comes
first (the page crossing a threshold stays intact). Image mode groups at most
three pages. Hybrid starts a new group before the fourth uncertain page.
It selects all uncertain pages (uncertain regions, missing confidence or a score
below 80%) and includes the lowest-confidence page if space remains. A clear
group still gets one representative image. Selected images are resized to fit 1280 by
1800, stripped of metadata and sent as JPEG, up to 8 MiB combined. Unsupported
images are omitted. Text mode sends no images.

Requests include title, source title when different, chapter number, categories,
synopsis and a shared glossary per MangaDex series and source/target language
pair. Groups can include translated excerpts from two preceding pages.
New glossary pairs are accepted only when present in corresponding source and
translated lines. Earlier terms win conflicts, with at most 80 entries per pair.
Glossary matches are evidence of use, not human verification of correctness.
Immediate page requests use the same metadata and glossary but do not wait
for the group. Hybrid sends an image there only for uncertain OCR.

Each group has a four-minute request timeout. Page validation is independent;
valid pages are cached before one text-only retry for invalid or missing pages.
Cache hits and verified layout-only OCR upgrades do not trigger retranslation.
It shares the reader's daily allowance, including failed attempts, with no separate
reserve. A stopped batch can reuse saved pages during a later eligible sweep.
Only fully prepared chapters contribute translated availability to Shelf Updates;
the source language is not added to account preferences or native release alerts.
Preloading does not open a reader session or advance progress.

A reader session expires after 24 hours;
reopen from Shelf to renew. Toggle the original in the toolbar. Mobile translations
fit inline and pass taps through to the page. Desktop readers can expand compact
bubbles. After completing a chapter, readers can rate four dimensions
and flag a page. Reviews and session measurements are separate from general analytics.

Admin settings > Translation beta controls the pause switch, text/hybrid/image mode
and daily UTC page limit. Saved policy overrides the initial environment default.
The budget counts attempted uncached pages with text, including failures, not
tokens or requests. Image retries can add one provider call. Pausing prevents
new translations, not a request already sent. Cached pages don't use budget.
The dashboard counts launches, completions and unfinished sessions after 24h
(a proxy, not proof of abandonment). It lists the 100 latest comments/page reports.
Beta data persists separately from 30-day diagnostic cleanup in extraction_lab.
The admin lab's standalone experiments are not part of the reader budget.

## TrueNAS staging

Use deploy.truenas.extraction.yml as a **new** Compose app with its own project
name, not a production override. No Watchtower, public tunnel or scheduling worker.
Use one API replica. Build from dev or set LAB_CONTEXT to the checked-out repo.
Set these variables in the staging environment (or substitute them privately in
the TrueNAS YAML editor; never commit the populated file):

- LAB_DB_PASSWORD, LAB_JWT and LAB_OCR_TOKEN: three distinct random 64-character hex strings.
- LAB_ACTIVE: absolute host directory ending in the active cache's /mangadex.
- LAB_ARCHIVE: absolute host directory ending in the HDD archive's /mangadex.
  Verify both paths before deploying. They are mounted read-only under /lab.
  The app's own cache lives at a different path.
- Default web binding: 127.0.0.1:15089. Use an SSH tunnel
  `ssh -N -L 15089:127.0.0.1:15089 truenas_admin@192.168.0.73` and visit
  http://localhost:15089. Register the first staging user privately (first user
  becomes admin). Use a separate browser profile. Do not expose an unclaimed app.

After startup, populate **only the fresh staging chapter index**. Confirm container
names with docker ps. Example if the new app is named mangahub-lab:

```sh
set -o pipefail
sudo docker exec ix-mangahub-postgres-1 pg_dump -U mangahub -d mangahub --data-only --no-owner --no-privileges --column-inserts -t public.series -t public.chapters |
  sudo docker exec -i ix-mangahub-lab-postgres-1 psql -X -1 -v ON_ERROR_STOP=1 -U mangahub -d mangahub
```

This reads production and inserts into empty staging tables. Never reverse the
source and destination. The snapshot does not follow new chapters. Inventory
checks actual file presence; an unavailable mount may hide entries. Do not run
maintenance jobs to import missing files. Keep the staging database volume to
preserve reviewed references.

## Translation preview

Select a region in the lab's Translation preview and enter a temporary sample
translation. This exercises layout only: no provider call, saved translation
or change to OCR scoring. Samples reset when the page or region set changes.
Fit text chooses the smallest 25% zoom step that minimizes size fallbacks up
to 300%. Tap a translation or ellipsis to compare the full text with the
original. Textured backgrounds, overlaps and regions too small for 12px
lettering use the tap view instead of painting over the original.

## Evaluation

1. Expand the chapter selector. Inspect detected languages and variants. Only
   languages explicitly mapped in ExtractionRepository are offered. Use Compare
   engines for the Small baseline and Manga + multilingual hybrid. Chinese and
   Japanese also offer the dedicated manga recognizer. Korean uses v5 alone.
   Auto orders pages right to left, switching to left to right for strips at
   least 2.5 times as tall as wide. Override Reading order for other layouts.
   Reviewed pages remember this choice. Updating the lab requires rebuilding
   the API, web and OCR images together; old references default to Auto.
   Interior detection uses enclosed light and dark areas, with spacing as a
   fallback for open balloons. Outlines still show text bounds, not artwork.
2. Extract a page or chapter. Closing the page doesn't stop the server job.
   Cancellation stops further pages; a running inference can finish inside
   the sidecar. API restarts interrupt a run. Retry to reuse successful pages.
3. Check outlines, original text, order, bubble preview and confidence. Select a
   region to edit text, type, bounds and order. Remove false positives and add
   missed regions. A blank result is not a failed page. Save a reviewed page
   only after comparing with the source. Saving replaces its prior annotation.
4. Review about 30 pages across languages, both qualities and layouts, including
   blank pages, long strips, credits, vertical text, dense speech and dark art.
   Benchmark forces new inference on reviewed pages. Remove outdated references
   if their source file changed or is no longer available.
5. Scores group by engine, language and quality. Dialogue recall counts matched
   dialogue regions. Precision counts matched detections of any class. Placement
   uses IoU 0.75 rather than 0.5. Character accuracy uses normalized matched
   text without whitespace. Order compares matched pairs. N/A means no denominator.
   Confidence describes OCR, not classification or placement. Classification and
   reading order are heuristics. Check sample size before comparing results.
6. Target 95% recall, precision, placement and character accuracy, 90% ordering,
   warm average <=5 seconds, and peak below 768 MiB. Peak is container lifetime
   cgroup v2 memory.peak, not per-page attribution. Inspect memory.current at
   idle, after a chapter, and again after 125 seconds. Check memory.events for
   OOM kills. Docker Desktop measurements are not TrueNAS measurements.

Images over 16 MiB or 24 megapixels are rejected. Host memory pressure pauses
new work. Ordinary results expire on startup or a new run after 30 days;
references survive. Bump ExtractionRepository.Version when changing inference
or pinned artifacts. A page hash change invalidates that page's results.

Blue outlines indicate likely sound effects. The classifier uses bubble
boundaries, kana outside Japanese chapters, known sound words and unusual
geometry with low OCR confidence. This is a heuristic, not a guarantee.
Effects are omitted from translation and do not trigger hybrid image uploads.
If another region requires an image, artwork is still visible on the full page.

## Optional translation trials (dev only)

Translation is off by default. In the isolated staging Compose project set
`LAB_TRANSLATE=true` and `LAB_MODEL` to the Responses model used for your
ChatGPT integration. Authorize a separate staging connection using
`scripts/connect-mangahub-chatgpt.py` and a separate host ID. Do not reuse a
production refresh token. From the staging Compose directory, with that
project selected and the API running, install the protected credential:

    docker compose -f deploy.truenas.extraction.yml cp ./chatgpt.json mangahub-api:/lab-auth/chatgpt.json
    docker compose -f deploy.truenas.extraction.yml exec mangahub-api chmod 600 /lab-auth/chatgpt.json

Use the actual private file path outside the repository instead of ./chatgpt.json.
The writable lab-auth volume allows token renewal. Refresh the lab inventory.
No provider credential is required for OCR or manual preview.

In Admin > Operations > Test text extraction, extract a page or chapter first.
Select the OCR output (not the reviewed reference), turn on Translation preview
and try one page in Text only mode. OpenAI receives OCR text, language,
region types and coordinates. Hybrid includes the full image for any page
with uncertain regions or confidence below 80% or missing. Text and images
includes every page with text. Nothing is sent until confirmation.

Keep the lab open during sequential chapter requests. Stop takes effect after
the current group. Groups are limited to 1-3 pages, 100 regions, 10,000 OCR
characters and 12 MiB of images. On failure, earlier groups remain available.
Select a region to compare alternate modes for that target. Translations,
edits and ratings live only in the current lab view, keyed by page hash,
OCR engine, direction, mode and target. No translated reader files are created.

## Unattended checks

From the repo root, with the staging SSH tunnel open and the Windows
lab credential saved under the same Windows profile:

```powershell
# Pin five English pages from distinct series, then replay the same panel.
.\scripts\ocr\benchmark.ps1
# Force new timings on updated staging rather than reading cached measurements.
.\scripts\ocr\benchmark.ps1 --fresh
# Score all hand-reviewed OCR references; evaluate English/small by default.
.\scripts\ocr\benchmark.ps1 --gate
```

The command uses only localhost:15089. Credentials go via stdin, never command
arguments. It can run without an open browser. Keep one runner active at a time.
JSON reports and the editable panel live in .artifacts/lab-benchmark (ignored).
Use --panel NAME --pages 30 --language en --engine small to pin a larger set.
Storage labels describe the initial sample. The runner does not store images or
provider responses. Page indexes are zero-based in JSON, one-based in the UI.

The smoke test checks processing, not accuracy. Cached elapsed times are
historical; fresh OCR reports cold values separately from warm median and p95
(nearest rank). Peak memory is container lifetime. Avoid drawing conclusions
about the tail from a handful of samples.

For the independent OCR gate, correct the regions, labels, text and order
in the lab and save reviewed pages. Include dialogue-free pages, rotated
effects and short replies. The gate reruns all reviewed pages and engines.
It requires at least 30 pages and 20 labeled effects for the requested
language/engine across qualities. Each represented quality must meet the
OCR targets above, retain at least 95% of labeled dialogue as nonempty
translation input and leak no matched effects. Counts use one-to-one IoU
matches at 0.5. Unmatched or merged effects may evade this measure. Missing
measurements or failed checks return nonzero. A pass is a regression check
on this sample, not a guarantee about unseen pages or translation fidelity.

Keep the random OCR panel as a regression test. For a separate dialogue sample:

```powershell
.\scripts\ocr\benchmark.ps1 --panel dialogue-en --dialogue
```

The first run probes interior pages locally (two per chapter at most, six times
the panel size overall). It requires four distinct dialogue regions with at least
three letters each, covering at least 60% of eligible regions, and 60 letters overall, with each region contributing up to
60. It rejects common English credit markers. This favors OCR-readable dialogue,
not representative detection accuracy. Keep both flags for reruns; existing panels
reuse their pinned pages. Use a different name for a new sample.

For optional live tests, review the pinned pages first and add independent
translations to the panel's reference fields by OCR region ID, not reading
order. Leave unknown values empty. The runner never sends references.
After staging is updated and authorized, explicitly choose modes and set
a request ceiling. Example for the default five pages:

```powershell
.\scripts\ocr\benchmark.ps1 --modes text hybrid image --request-limit 15
```

This authorizes OpenAI requests, including full page images in image mode
and on uncertain hybrid pages. No requests by default. For five pages across
three modes, a limit of 15 disables retries; 25 allows one text-only fallback
for each image-bearing request. The interactive lab enables that fallback by
default. Cancellation, authentication failures and rate limits do not retry.

OCR excludes likely effects, credits, watermarks and page numbers from the
region list sent for translation. Full images can still show those elements.
The model must translate or explicitly skip every submitted ID. Missing or
duplicate IDs invalidate that attempt. Skips count against translation coverage
and score zero for reviewed lines. A passed response means valid structure;
check coverage and textFallbacks before comparing translation quality.
The cap limits calls, not tokens. Each mode gets one page at a time to
isolate the effect of images; this does not evaluate multi-page continuity.
Compare identical panel digests. Review unchanged lines and digit changes
as flags, not errors. Character trigram F1 is mean wording similarity on
reviewed lines only, not meaning or naturalness. Inspect reported tokens,
images, latency, sample counts and failures together. A failed request stops
the run with a partial report. No automatic promotion to the production reader.

## Development checks

Build the isolated Compose stack with project name mh-ocr-test and LAB_CONTEXT=.
Use empty .artifacts/lab-active and .artifacts/lab-archive folders (absolute paths),
a fresh test volume and the default loopback binding. Run scripts/ocr/test_stack.py
with NumPy and OpenCV installed. It creates disposable accounts and fixtures, so
do not point it at a real staging instance. Run scripts/ocr/test_engine.py with
the Dockerfile dependencies and OCR_MODELS pointing at the directory populated
by scripts/ocr/models.py. Run dotnet test MangaHub.sln for API and scoring tests.
