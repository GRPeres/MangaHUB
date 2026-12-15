# MangaHub OpenSpec

This is the current development guide for MangaHub. Treat it as the first file to read before changing the app.

This Markdown OpenSpec reflects the project as it exists now.

## Purpose

MangaHub is a self-hosted manga tracking and reading app. The primary use case is replacing a spreadsheet-based reading list with a database-backed web app that tracks:

- catalog manga metadata
- personal shelf status
- current chapter
- score
- notes
- local read sources
- MangaDex read links
- metadata from MyAnimeList, with OpenLibrary as fallback

The app is designed for a personal TrueNAS deployment behind Cloudflare Tunnel.

## Current Product Model

MangaHub separates shared catalog data from user shelf data.

- Catalog: admin-managed manga entries shared across the app.
- Shelf: per-user reading list entries that point to catalog manga.
- Local library: optional local CBZ/archives scanned from the mounted library path.
- Remote metadata: MyAnimeList is the preferred source; OpenLibrary is secondary/fallback.
- Reading source: only chosen when the user reads. A catalog entry can point to MangaDex and/or local series.

Normal users should manage only their own shelf. Admins can manage catalog metadata, imports, users, and admin roles.

## Planned: On-demand manga translation

This is a phased feature on dev, not current production behavior. Extend
chapter resolution without replacing the reader, download queue, CBZ cache
or archive. Keep original images intact. Translation is an account opt-in.

### Phase 1: Admin extraction test

See [Text extraction lab](docs/extraction-lab.md) for staging, benchmarks and limitations.

Start with an admin-only diagnostic in Operations. Enforce admin access
on the API too. Select a cached chapter and page, run extraction explicitly,
and compare detected regions against the original at reader scale.

- Toggle outlines, reading order, recognized source text and confidence
  (when available). Distinguish dialogue, narration, effects and credits.
- Record page identity, source dimensions, stable region IDs within an
  extraction, normalized bounds, reading order, text and region type.
  Flag uncertain results; distinguish an empty page from extraction failure.
- Test vertical Japanese, Korean webtoons, Chinese, Latin lettering,
  overlapping bubbles and text over artwork. Compare against manually
  annotated examples, including blank pages. Check alignment on mobile
  and desktop at both reader qualities.
- Measure missed and false detections, placement, ordering, character
  errors, latency and peak memory on the 8 GB NAS. Initial targets:
  95% dialogue recall, placement and character accuracy, 90% correct
  ordering and under 5% false detections. Review results per language
  before choosing an engine or enabling translation.
- No translation requests, automatic jobs, progress changes, notifications,
  modified CBZs or public reader changes in this phase.

### Phase 2: Shared translation and reader overlay

Use detected regions and page context for multimodal translation. Return
translated text keyed by region ID. Validate missing or duplicate IDs
before publishing. Render responsive HTML bubbles over the original,
label AI translations and allow revealing the original text. Do not
redraw pages or create translated CBZs.

Share extraction across accounts and target languages. Bind it to the
actual source release and page layout, not just chapter number. Reuse
normalized coordinates across resolutions only for identical layouts.
Version extraction and translations independently. Retain metadata through
archive and restore; never apply stale coordinates to a different scan.

### Phase 3: Reader integration and reuse

For the requested chapter, keep existing chapter ordering, gap checks,
source selection and cache/archive behavior. For opted-in readers:

1. Prefer a readable human release in any preferred language, in account
   order, checking local and remote availability before considering AI.
2. Otherwise reuse a complete, compatible translation in any preferred
   language, in account order, with its source pages available.
3. Only on a read request with neither match, translate into the first
   preferred language. Prefer an existing usable source CBZ. Reuse its
   extraction and coalesce concurrent work for the same source and target.
4. If no source is usable or translation fails, retain the existing
   language picker and external reader fallback. A transient lookup
   failure is not proof that a preferred release is missing.

Example: A reads Spanish. B prefers English then Brazilian Portuguese
and triggers English overlays on A's Spanish release. C prefers German
then English and reuses English without generating German. D only reads
Brazilian Portuguese and reuses extraction for a new translation. A later
human English release takes precedence for B and C.

### Phase 4: Release discovery

For opted-in accounts, include translatable chapters in Updates without
generating translations during scans or preloads. Count a chapter once
across languages and sources. Verify eligibility and notification behavior
against the reader resolver before rollout. Preserve opt-out behavior.

## Architecture

See [docs/architecture.md](docs/architecture.md).

High-level flow:

```text
Blazor WebAssembly
  -> nginx static web container
  -> nginx /api and /auth reverse proxy
  -> ASP.NET Core API
  -> services
  -> repositories
  -> EF Core/PostgreSQL
```

Background workers run scheduled scans/sync-style work against the same database and mounted library.

## Repository Layout

```text
src/
  MangaHub.Api/
  MangaHub.Core/
  MangaHub.Infrastructure/
  MangaHub.Web/
  MangaHub.Workers/
tests/
  MangaHub.Api.Tests/
  MangaHub.Core.Tests/
docs/
  architecture.md
  api.md
  data-model.md
  deployment.md
  frontend.md
  operations.md
  development-notes.md
```

## Development Rules

- Prefer small, maintainable components over large page files.
- Keep API structure as controller -> service -> repository.
- Keep API DTOs as one type per file under the web/API DTO structure and API DTO folders.
- Put frontend API calls in one service per backend controller.
- Keep business rules in API services unless a frontend-only UI behavior requires local state.
- Use MudBlazor for UI controls and layout.
- Use MudBlazor Charts (`MudChart`) as the default chart library. Add a separate chart package only when a documented requirement exceeds its capabilities.
- Keep visual styles in `.razor.css` or shared `wwwroot/css/app.css`; avoid inline styling.
- Preserve local secret files as ignored files.
- Do not commit `deploy.truenas.local.yml`, `.env`, appsettings production secrets, database dumps, or manga archives.

## Deployment Target

Current production target:

- TrueNAS custom app / Docker Compose
- PostgreSQL container
- API container
- worker container
- Blazor/nginx web container
- cloudflared named tunnel container
- Postgres backup sidecar dumping to `/mnt/Shared/NAS/MangaHUBBackups`, retaining seven dumps and restore-validating each one in a disposable database

Current fixed public URL:

```text
https://mangahub.app
```

See [docs/deployment.md](docs/deployment.md) and [docs/operations.md](docs/operations.md).

## Critical Secrets

Secrets exist only in local/TrueNAS config:

- PostgreSQL password
- JWT secret
- Cloudflare Tunnel token
- MyAnimeList client id
- DuckDNS token, historical/test only

If a secret is pasted into chat or logs, treat it as exposed and rotate it before real production use.

## Verification

Before committing web changes:

```bash
dotnet build src/MangaHub.Web/MangaHub.Web.csproj
```

Before committing API/core/infrastructure changes:

```bash
dotnet build
dotnet test
```

For compose changes:

```bash
docker compose -f deploy.truenas.local.yml config
docker compose -f deploy.duckdns.yml --env-file deploy.env.example config
```
