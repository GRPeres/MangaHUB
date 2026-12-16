# Text extraction lab (dev only)

Use **Operations > Test text extraction** as a real admin. OCR runs locally
without LLM calls. Only the optional translation trials below use OpenAI.
No production reader calls, runtime model downloads or images in PostgreSQL.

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

## Development checks

Build the isolated Compose stack with project name mh-ocr-test and LAB_CONTEXT=.
Use empty .artifacts/lab-active and .artifacts/lab-archive folders (absolute paths),
a fresh test volume and the default loopback binding. Run scripts/ocr/test_stack.py
with NumPy and OpenCV installed. It creates disposable accounts and fixtures, so
do not point it at a real staging instance. Run scripts/ocr/test_engine.py with
the Dockerfile dependencies and OCR_MODELS pointing at the directory populated
by scripts/ocr/models.py. Run dotnet test MangaHub.sln for API and scoring tests.
