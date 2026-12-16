using MangaHub.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MangaHub.Api.Data;

public sealed class DatabaseInitializer(MangaHubDbContext db)
{
    public async Task InitializeAsync()
    {
        await db.Database.EnsureCreatedAsync();
        await EnsureMangaEntryTableAsync();
    }

    private async Task EnsureMangaEntryTableAsync()
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS shelf_ranking_policy (
                id integer PRIMARY KEY CHECK (id = 1),
                revision integer NOT NULL,
                mix text NOT NULL,
                previous text
            );
            INSERT INTO shelf_ranking_policy (id, revision, mix)
                VALUES (1, 0, json_build_object('Taste',55,'Popularity',25,'Vector',30)::text) ON CONFLICT DO NOTHING;

            ALTER TABLE users ADD COLUMN IF NOT EXISTS "Role" character varying(40) NOT NULL DEFAULT 'user';
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "PreferredLanguage" character varying(128) NOT NULL DEFAULT 'en';
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "ShareCatalogRecommendationTaste" boolean NOT NULL DEFAULT false;
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "Email" character varying(320) NOT NULL DEFAULT '';
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "PendingEmail" character varying(320) NOT NULL DEFAULT '';
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "EmailConfirmedAt" timestamp with time zone NULL;
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "SessionInvalidBefore" timestamp with time zone NULL;
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "TemporaryAccountCreatedByUserId" uuid NULL;
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "TemporaryAccountExpiresAt" timestamp with time zone NULL;
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "TemporaryAccountLoginCount" integer NOT NULL DEFAULT 0;
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "GoogleSubject" character varying(255) NOT NULL DEFAULT '';
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "UsageAnalyticsEnabled" boolean NOT NULL DEFAULT false;
            ALTER TABLE users ADD COLUMN IF NOT EXISTS "AutoDeleteReadNotifications" boolean NOT NULL DEFAULT true;
            ALTER TABLE users ALTER COLUMN "PreferredLanguage" TYPE character varying(128);

            CREATE UNIQUE INDEX IF NOT EXISTS "IX_users_Email" ON users ("Email") WHERE "Email" <> '';
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_users_GoogleSubject" ON users ("GoogleSubject") WHERE "GoogleSubject" <> '';
            CREATE INDEX IF NOT EXISTS "IX_users_TemporaryAccountExpiresAt" ON users ("TemporaryAccountExpiresAt") WHERE "TemporaryAccountExpiresAt" IS NOT NULL;
            CREATE INDEX IF NOT EXISTS "IX_users_TemporaryAccountCreatedByUserId_TemporaryAccountExpiresAt" ON users ("TemporaryAccountCreatedByUserId", "TemporaryAccountExpiresAt") WHERE "TemporaryAccountExpiresAt" IS NOT NULL;
            CREATE TABLE IF NOT EXISTS password_reset_tokens (
                "Id" uuid PRIMARY KEY,
                "UserId" uuid NOT NULL,
                "TokenHash" character varying(128) NOT NULL,
                "ExpiresAt" timestamp with time zone NOT NULL,
                "UsedAt" timestamp with time zone NULL,
                "CreatedAt" timestamp with time zone NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_password_reset_tokens_TokenHash" ON password_reset_tokens ("TokenHash");
            CREATE INDEX IF NOT EXISTS "IX_password_reset_tokens_UserId_ExpiresAt" ON password_reset_tokens ("UserId", "ExpiresAt");
            CREATE TABLE IF NOT EXISTS email_verification_tokens (
                "Id" uuid PRIMARY KEY,
                "UserId" uuid NOT NULL,
                "TokenHash" character varying(128) NOT NULL,
                "ExpiresAt" timestamp with time zone NOT NULL,
                "UsedAt" timestamp with time zone NULL,
                "CreatedAt" timestamp with time zone NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_email_verification_tokens_TokenHash" ON email_verification_tokens ("TokenHash");
            CREATE INDEX IF NOT EXISTS "IX_email_verification_tokens_UserId_ExpiresAt" ON email_verification_tokens ("UserId", "ExpiresAt");

            CREATE TABLE IF NOT EXISTS usage_events (
                "Id" uuid PRIMARY KEY,
                "UserId" uuid NOT NULL,
                "OccurredAt" timestamp with time zone NOT NULL,
                "EventType" character varying(80) NOT NULL,
                "MangaEntryId" uuid NULL,
                "ChapterId" uuid NULL,
                "SessionId" character varying(80) NOT NULL DEFAULT '',
                "IdempotencyKey" character varying(160) NOT NULL DEFAULT '',
                "DurationSeconds" integer NULL,
                "MetadataJson" jsonb NOT NULL DEFAULT '{{}}'::jsonb
            );
            CREATE INDEX IF NOT EXISTS "IX_usage_events_UserId_OccurredAt" ON usage_events ("UserId", "OccurredAt");
            CREATE INDEX IF NOT EXISTS "IX_usage_events_UserId_EventType_OccurredAt" ON usage_events ("UserId", "EventType", "OccurredAt");
            CREATE INDEX IF NOT EXISTS "IX_usage_events_MangaEntryId" ON usage_events ("MangaEntryId");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_usage_events_UserId_IdempotencyKey" ON usage_events ("UserId", "IdempotencyKey") WHERE "IdempotencyKey" <> '';
            CREATE TABLE IF NOT EXISTS usage_daily_summaries (
                "Id" uuid PRIMARY KEY,
                "UserId" uuid NOT NULL,
                "Date" date NOT NULL,
                "ReaderSeconds" integer NOT NULL DEFAULT 0,
                "ChaptersCompleted" integer NOT NULL DEFAULT 0,
                "MangaStarted" integer NOT NULL DEFAULT 0,
                "MangaCompleted" integer NOT NULL DEFAULT 0,
                "ShelfChanges" integer NOT NULL DEFAULT 0,
                "CatalogChanges" integer NOT NULL DEFAULT 0,
                "Searches" integer NOT NULL DEFAULT 0,
                "NotificationOpens" integer NOT NULL DEFAULT 0,
                "SignIns" integer NOT NULL DEFAULT 0,
                "UpdatedAt" timestamp with time zone NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_usage_daily_summaries_UserId_Date" ON usage_daily_summaries ("UserId", "Date");
            CREATE TABLE IF NOT EXISTS maintenance_jobs (
                "Id" uuid PRIMARY KEY,
                "Type" character varying(80) NOT NULL,
                "Trigger" character varying(20) NOT NULL DEFAULT 'manual',
                "Status" character varying(20) NOT NULL,
                "RequestedByUserId" uuid NOT NULL,
                "RequestedAt" timestamp with time zone NOT NULL,
                "StartedAt" timestamp with time zone NULL,
                "CompletedAt" timestamp with time zone NULL,
                "Error" text NOT NULL DEFAULT ''
            );
            ALTER TABLE maintenance_jobs ADD COLUMN IF NOT EXISTS "Trigger" character varying(20) NOT NULL DEFAULT 'manual';
            CREATE INDEX IF NOT EXISTS "IX_maintenance_jobs_Status_RequestedAt" ON maintenance_jobs ("Status", "RequestedAt");
            CREATE INDEX IF NOT EXISTS "IX_maintenance_jobs_Type_Status_CompletedAt" ON maintenance_jobs ("Type", "Status", "CompletedAt");
            CREATE TABLE IF NOT EXISTS admin_issues (
                "Id" uuid PRIMARY KEY,
                "Kind" character varying(80) NOT NULL,
                "SubjectType" character varying(80) NOT NULL,
                "SubjectId" uuid NOT NULL,
                "Status" character varying(20) NOT NULL DEFAULT 'open',
                "Priority" character varying(20) NOT NULL DEFAULT 'normal',
                "TitleSnapshot" character varying(255) NOT NULL,
                "MetadataJson" jsonb NOT NULL DEFAULT '{{}}'::jsonb,
                "CreatedAt" timestamp with time zone NOT NULL,
                "UpdatedAt" timestamp with time zone NOT NULL,
                "ResolvedAt" timestamp with time zone NULL,
                "ResolvedByUserId" uuid NULL,
                "ResolutionNote" text NOT NULL DEFAULT ''
            );
            ALTER TABLE admin_issues ADD COLUMN IF NOT EXISTS "ReviewState" character varying(24) NOT NULL DEFAULT 'action_required';
            ALTER TABLE admin_issues ADD COLUMN IF NOT EXISTS "SnoozedUntil" timestamp with time zone NULL;
            ALTER TABLE admin_issues ADD COLUMN IF NOT EXISTS "LastCheckedAt" timestamp with time zone NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_admin_issues_OpenSubject" ON admin_issues ("Kind", "SubjectType", "SubjectId") WHERE "Status" = 'open';
            CREATE INDEX IF NOT EXISTS "IX_admin_issues_Status_UpdatedAt" ON admin_issues ("Status", "UpdatedAt");
            CREATE TABLE IF NOT EXISTS "IssueProposalSchedules" (
                "Id" integer PRIMARY KEY, "Enabled" boolean NOT NULL, "BatchIntervalMinutes" integer NOT NULL,
                "RequestIntervalSeconds" integer NOT NULL, "GroupSize" integer NOT NULL,
                "NextRunAt" timestamptz NULL, "RunId" uuid NULL, "LeaseUntil" timestamptz NULL, "LastError" text NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "ScheduledIssueProposals" (
                "Id" uuid PRIMARY KEY, "RunId" uuid NOT NULL, "GroupId" uuid NOT NULL, "EvidenceKey" text NOT NULL,
                "Text" text NOT NULL, "ReviewedAt" timestamptz NULL
            );
            ALTER TABLE "ScheduledIssueProposals"
                ADD COLUMN IF NOT EXISTS "IssueId" uuid NULL,
                ADD COLUMN IF NOT EXISTS "Action" text NULL,
                ADD COLUMN IF NOT EXISTS "EvidenceSnapshot" text NULL,
                ADD COLUMN IF NOT EXISTS "ReplacementId" text NULL,
                ADD COLUMN IF NOT EXISTS "ExpectedMalId" text NULL,
                ADD COLUMN IF NOT EXISTS "SnoozeDays" integer NULL,
                ADD COLUMN IF NOT EXISTS "SourceUrl" text NULL,
                ADD COLUMN IF NOT EXISTS "ActionValue" text NULL,
                ADD COLUMN IF NOT EXISTS "ActionLanguage" text NULL;
            ALTER TABLE "IssueProposalSchedules" ADD COLUMN IF NOT EXISTS "WebResearchEnabled" boolean NOT NULL DEFAULT true;
            ALTER TABLE "IssueProposalSchedules" ADD COLUMN IF NOT EXISTS "PendingManualBatch" text;
            ALTER TABLE "IssueProposalSchedules" ADD COLUMN IF NOT EXISTS "ManualBatchRunning" boolean NOT NULL DEFAULT false;
            ALTER TABLE "IssueProposalSchedules" ADD COLUMN IF NOT EXISTS "ManualStopRequested" boolean NOT NULL DEFAULT false;
            INSERT INTO "IssueProposalSchedules" ("Id","Enabled","BatchIntervalMinutes","RequestIntervalSeconds","GroupSize","LastError","WebResearchEnabled","ManualBatchRunning","ManualStopRequested")
            VALUES (1,false,1440,30,5,'',true,false,false) ON CONFLICT ("Id") DO NOTHING;
            CREATE TABLE IF NOT EXISTS admin_issue_reports (
                "Id" uuid PRIMARY KEY,
                "AdminIssueId" uuid NOT NULL,
                "ReporterUserId" uuid NOT NULL,
                "Reason" character varying(40) NOT NULL,
                "Note" text NOT NULL DEFAULT '',
                "SnapshotValue" text NOT NULL DEFAULT '',
                "CreatedAt" timestamp with time zone NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_admin_issue_reports_Issue_User" ON admin_issue_reports ("AdminIssueId", "ReporterUserId");
            CREATE INDEX IF NOT EXISTS "IX_admin_issue_reports_User_CreatedAt" ON admin_issue_reports ("ReporterUserId", "CreatedAt");

            UPDATE users
            SET "Role" = 'admin'
            WHERE "Id" = (
                SELECT "Id"
                FROM users
                ORDER BY "CreatedAt" ASC
                LIMIT 1
            )
            AND NOT EXISTS (SELECT 1 FROM users WHERE "Role" = 'admin');

            CREATE TABLE IF NOT EXISTS manga_entries (
                "Id" uuid PRIMARY KEY,
                "Title" character varying(255) NOT NULL,
                "Authors" text NOT NULL,
                "Category" character varying(120) NOT NULL DEFAULT '',
                "Description" text NOT NULL,
                "CoverUrl" text NOT NULL,
                "MetadataSource" character varying(40) NOT NULL DEFAULT '',
                "MyAnimeListId" character varying(80) NOT NULL DEFAULT '',
                "OpenLibraryKey" text NOT NULL,
                "FirstPublishYear" integer NULL,
                "MediaType" character varying(80) NOT NULL DEFAULT '',
                "PublishingStatus" character varying(80) NOT NULL DEFAULT '',
                "ChapterCount" integer NULL,
                "VolumeCount" integer NULL,
                "MangaDexUrl" text NOT NULL,
                "FallbackReaderUrl" text NOT NULL DEFAULT '',
                "ExternalReaderLatestChapter" numeric(10,3) NULL,
                "ExternalReaderLatestChapterObservedAt" timestamp with time zone NULL,
                "ReaderPreference" character varying(20) NOT NULL DEFAULT 'mangahub',
                "MangaDexId" character varying(80) NOT NULL,
                "MangaDexLatestChapter" numeric(10,3) NULL,
                "MangaDexLatestChapterPublishedAt" timestamp with time zone NULL,
                "MangaDexLatestChapterObservedAt" timestamp with time zone NULL,
                "MangaDexNonHiatusSince" timestamp with time zone NULL,
                "MangaDexLastSyncedAt" timestamp with time zone NULL,
                "MangaDexLastPrefetchedChapter" numeric(10,3) NULL,
                "MangaDexLastPrefetchedAt" timestamp with time zone NULL,
                "MangaDexLastBackfilledAt" timestamp with time zone NULL,
                "MangaDexLastMatchAttemptAt" timestamp with time zone NULL,
                "MangaUpdatesId" character varying(32) NOT NULL DEFAULT '',
                "MangaUpdatesLatestChapter" numeric(10,3) NULL,
                "MangaUpdatesStatus" text NOT NULL DEFAULT '',
                "MangaUpdatesCompleted" boolean NULL,
                "MangaUpdatesLastSyncedAt" timestamp with time zone NULL,
                "MangaUpdatesLastMatchAttemptAt" timestamp with time zone NULL,
                "LocalSeriesId" uuid NULL,
                "CreatedAt" timestamp with time zone NOT NULL,
                "UpdatedAt" timestamp with time zone NOT NULL
            );

            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "CreatedByUserId" uuid NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "RecommendationEmbedding" bytea NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "RecommendationEmbeddingModel" text NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "RecommendationEmbeddingFingerprint" text NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "Category" character varying(120) NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "CoverUrl" text NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MetadataSource" character varying(40) NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MyAnimeListId" character varying(80) NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MediaType" character varying(80) NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "PublishingStatus" character varying(80) NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "ChapterCount" integer NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "VolumeCount" integer NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexLatestChapter" numeric(10,3) NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexLatestChapterPublishedAt" timestamp with time zone NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "PublishingHiatusOverride" boolean NOT NULL DEFAULT false;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "PublishingHiatusSource" text NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "PublishingCompletionSource" text NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "CitedExternalChapter" numeric NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "CitedExternalLanguage" text NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "CitedExternalSource" text NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "CitedExternalCheckedAt" timestamptz NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexReleaseIntervalDays" double precision NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexReleaseIntervalSamples" integer NOT NULL DEFAULT 0;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "FallbackReaderUrl" text NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "ExternalReaderLatestChapter" numeric(10,3) NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "ExternalReaderLatestChapterObservedAt" timestamp with time zone NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "ReaderPreference" character varying(20) NOT NULL DEFAULT 'mangahub';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexUrl" text NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ALTER COLUMN "MangaDexUrl" SET DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexId" character varying(80) NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexLatestChapterObservedAt" timestamp with time zone NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexNonHiatusSince" timestamp with time zone NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexLastSyncedAt" timestamp with time zone NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexLastPrefetchedChapter" numeric(10,3) NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexLastPrefetchedAt" timestamp with time zone NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexLastBackfilledAt" timestamp with time zone NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaDexLastMatchAttemptAt" timestamp with time zone NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaUpdatesId" character varying(32) NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaUpdatesLatestChapter" numeric(10,3) NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaUpdatesStatus" text NOT NULL DEFAULT '';
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaUpdatesCompleted" boolean NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaUpdatesLastSyncedAt" timestamp with time zone NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MangaUpdatesLastMatchAttemptAt" timestamp with time zone NULL;

            CREATE TABLE IF NOT EXISTS app_migrations (
                "Name" text PRIMARY KEY,
                "AppliedAt" timestamp with time zone NOT NULL DEFAULT CURRENT_TIMESTAMP
            );

            WITH first_apply AS (
                INSERT INTO app_migrations ("Name")
                VALUES ('issue-proposal-validation-refresh-v1')
                ON CONFLICT ("Name") DO NOTHING
                RETURNING "Name"
            ), discarded AS (
                DELETE FROM "ScheduledIssueProposals"
                WHERE "ReviewedAt" IS NULL AND EXISTS (SELECT 1 FROM first_apply)
                RETURNING "Id"
            )
            UPDATE "IssueProposalSchedules"
            SET "PendingManualBatch" = json_build_object(
                    'IssueIds', json_build_array(),
                    'GroupSize', "GroupSize",
                    'RequestIntervalSeconds', "RequestIntervalSeconds",
                    'WebResearch', "WebResearchEnabled")::text,
                "RunId" = NULL, "LeaseUntil" = NULL, "ManualBatchRunning" = false,
                "ManualStopRequested" = false, "LastError" = ''
            WHERE "Id" = 1 AND EXISTS (SELECT 1 FROM first_apply)
              AND (EXISTS (SELECT 1 FROM discarded) OR "RunId" IS NOT NULL);

            WITH first_apply AS (
                INSERT INTO app_migrations ("Name")
                VALUES ('mangaupdates-numeric-id-repair-v1')
                ON CONFLICT ("Name") DO NOTHING
                RETURNING "Name"
            )
            UPDATE manga_entries
            SET "MangaUpdatesLastMatchAttemptAt" = NULL
            WHERE "MangaUpdatesId" = ''
              AND EXISTS (SELECT 1 FROM first_apply);

            WITH first_apply AS (
                INSERT INTO app_migrations ("Name")
                VALUES ('catalog-id-enrichment-v1')
                ON CONFLICT ("Name") DO NOTHING
                RETURNING "Name"
            )
            UPDATE manga_entries
            SET "MangaDexLastMatchAttemptAt" = CASE WHEN "MangaDexId" = '' THEN NULL ELSE "MangaDexLastMatchAttemptAt" END,
                "MangaUpdatesLastMatchAttemptAt" = CASE WHEN "MangaUpdatesId" = '' THEN NULL ELSE "MangaUpdatesLastMatchAttemptAt" END
            WHERE ("MangaDexId" = '' OR "MangaUpdatesId" = '')
              AND EXISTS (SELECT 1 FROM first_apply);

            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "UserId" uuid NULL;
            ALTER TABLE manga_entries ALTER COLUMN "UserId" DROP NOT NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "ReadingStatus" character varying(40) NULL;
            ALTER TABLE manga_entries ALTER COLUMN "ReadingStatus" DROP NOT NULL;
            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "Notes" text NULL;
            ALTER TABLE manga_entries ALTER COLUMN "Notes" DROP NOT NULL;

            UPDATE manga_entries
            SET "MangaDexId" = lower(regexp_replace(
                "MangaDexUrl",
                '^.*mangadex[.]org/title/([0-9a-f]{{8}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{12}}).*$',
                '\1',
                'i'))
            WHERE "MangaDexId" = ''
              AND "MangaDexUrl" ~* 'mangadex[.]org/title/[0-9a-f]{{8}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{12}}';

            UPDATE manga_entries
            SET "FallbackReaderUrl" = "MangaDexUrl"
            WHERE "FallbackReaderUrl" = ''
              AND "MangaDexId" = ''
              AND "MangaDexUrl" <> ''
              AND "MangaDexUrl" !~* 'mangadex[.]org/title/[0-9a-f]{{8}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{12}}';

            UPDATE manga_entries
            SET "ReaderPreference" = 'mangahub'
            WHERE "ReaderPreference" NOT IN ('mangahub', 'external', 'hybrid');

            CREATE TABLE IF NOT EXISTS user_manga_entries (
                "Id" uuid PRIMARY KEY,
                "UserId" uuid NOT NULL,
                "MangaEntryId" uuid NOT NULL,
                "ReadingStatus" character varying(40) NOT NULL,
                "CurrentChapter" character varying(40) NOT NULL DEFAULT '',
                "CurrentChapterLanguage" character varying(16) NOT NULL DEFAULT '',
                "IsRead" boolean NOT NULL DEFAULT false,
                "Score" integer NULL,
                "Category" character varying(120) NOT NULL DEFAULT '',
                "Summary" text NOT NULL DEFAULT '',
                "Notes" text NOT NULL,
                "CreatedAt" timestamp with time zone NOT NULL,
                "UpdatedAt" timestamp with time zone NOT NULL
            );

            CREATE TABLE IF NOT EXISTS site_activity (
                "Id" integer PRIMARY KEY,
                "LastActivityAt" timestamp with time zone NOT NULL
            );

            CREATE TABLE IF NOT EXISTS mangadex_language_latest_chapters (
                "Id" uuid PRIMARY KEY,
                "MangaEntryId" uuid NOT NULL,
                "Language" character varying(16) NOT NULL,
                "LatestChapter" numeric(10,3) NOT NULL,
                "SyncedAt" timestamp with time zone NOT NULL
            );

            CREATE TABLE IF NOT EXISTS notifications (
                "Id" uuid PRIMARY KEY,
                "UserId" uuid NOT NULL,
                "MangaEntryId" uuid NOT NULL,
                "Type" character varying(40) NOT NULL,
                "ChapterNumber" numeric(10,3) NOT NULL,
                "Language" character varying(16) NOT NULL,
                "Title" character varying(255) NOT NULL,
                "Body" text NOT NULL,
                "CreatedAt" timestamp with time zone NOT NULL,
                "ReadAt" timestamp with time zone NULL
            );
            CREATE TABLE IF NOT EXISTS web_push_subscriptions ("Id" uuid PRIMARY KEY, "UserId" uuid NOT NULL, "Endpoint" text NOT NULL, "P256dh" text NOT NULL, "Auth" text NOT NULL, "UpdatedAt" timestamp with time zone NOT NULL);
            ALTER TABLE web_push_subscriptions ADD COLUMN IF NOT EXISTS "DeviceLabel" character varying(120) NOT NULL DEFAULT '';

            ALTER TABLE user_manga_entries ADD COLUMN IF NOT EXISTS "CurrentChapter" character varying(40) NOT NULL DEFAULT '';
            ALTER TABLE user_manga_entries ADD COLUMN IF NOT EXISTS "CurrentChapterLanguage" character varying(16) NOT NULL DEFAULT '';
            ALTER TABLE user_manga_entries ADD COLUMN IF NOT EXISTS "ExternalReaderLatestChapter" character varying(40) NOT NULL DEFAULT '';
            ALTER TABLE user_manga_entries ADD COLUMN IF NOT EXISTS "IsRead" boolean NOT NULL DEFAULT false;
            ALTER TABLE user_manga_entries ADD COLUMN IF NOT EXISTS "Score" integer NULL;
            ALTER TABLE user_manga_entries ADD COLUMN IF NOT EXISTS "Category" character varying(120) NOT NULL DEFAULT '';
            ALTER TABLE user_manga_entries ADD COLUMN IF NOT EXISTS "Summary" text NOT NULL DEFAULT '';
            ALTER TABLE user_manga_entries ADD COLUMN IF NOT EXISTS "LastExternalReaderOpenedAt" timestamp with time zone NULL;
            ALTER TABLE user_manga_entries ADD COLUMN IF NOT EXISTS "LastExternalReaderVerifiedAt" timestamp with time zone NULL;
            ALTER TABLE user_manga_entries ADD COLUMN IF NOT EXISTS "ExternalReaderCheckPendingAt" timestamp with time zone NULL;

            CREATE OR REPLACE FUNCTION mangahub_current_chapter_is_later(current_value text, latest_value text)
            RETURNS boolean
            LANGUAGE plpgsql
            AS $$
            DECLARE
                current_match text[];
                latest_match text[];
                current_parts integer[];
                latest_parts integer[];
                part_index integer;
                current_part integer;
                latest_part integer;
                part_count integer;
            BEGIN
                current_match := regexp_match(COALESCE(current_value, ''), '[0-9]+[.,0-9]*');
                IF current_match IS NULL THEN
                    RETURN false;
                END IF;

                IF NULLIF(btrim(COALESCE(latest_value, '')), '') IS NULL THEN
                    RETURN true;
                END IF;

                latest_match := regexp_match(latest_value, '[0-9]+[.,0-9]*');
                IF latest_match IS NULL THEN
                    RETURN true;
                END IF;

                current_parts := regexp_split_to_array(replace(current_match[1], ',', '.'), '[.]')::integer[];
                latest_parts := regexp_split_to_array(replace(latest_match[1], ',', '.'), '[.]')::integer[];
                part_count := GREATEST(array_length(current_parts, 1), array_length(latest_parts, 1));

                FOR part_index IN 1..part_count LOOP
                    current_part := COALESCE(current_parts[part_index], -1);
                    latest_part := COALESCE(latest_parts[part_index], -1);
                    IF current_part > latest_part THEN
                        RETURN true;
                    ELSIF current_part < latest_part THEN
                        RETURN false;
                    END IF;
                END LOOP;

                RETURN false;
            END;
            $$;

            CREATE OR REPLACE FUNCTION mangahub_sync_external_reader_latest_chapter()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $$
            BEGIN
                IF EXISTS (
                    SELECT 1
                    FROM manga_entries
                    WHERE "Id" = NEW."MangaEntryId"
                      AND "FallbackReaderUrl" <> ''
                )
                AND mangahub_current_chapter_is_later(NEW."CurrentChapter", NEW."ExternalReaderLatestChapter") THEN
                    NEW."ExternalReaderLatestChapter" := btrim(NEW."CurrentChapter");
                END IF;
                RETURN NEW;
            END;
            $$;

            DROP TRIGGER IF EXISTS tr_mangahub_sync_external_reader_latest_chapter ON user_manga_entries;
            CREATE TRIGGER tr_mangahub_sync_external_reader_latest_chapter
            BEFORE INSERT OR UPDATE OF "CurrentChapter", "ExternalReaderLatestChapter" ON user_manga_entries
            FOR EACH ROW
            EXECUTE FUNCTION mangahub_sync_external_reader_latest_chapter();

            WITH first_apply AS (
                INSERT INTO app_migrations ("Name")
                VALUES ('external-reader-latest-chapter-floor-v1')
                ON CONFLICT ("Name") DO NOTHING
                RETURNING "Name"
            )
            UPDATE user_manga_entries AS shelf
            SET "ExternalReaderLatestChapter" = shelf."CurrentChapter"
            FROM manga_entries AS manga
            WHERE manga."Id" = shelf."MangaEntryId"
              AND manga."FallbackReaderUrl" <> ''
              AND mangahub_current_chapter_is_later(shelf."CurrentChapter", shelf."ExternalReaderLatestChapter")
              AND EXISTS (SELECT 1 FROM first_apply);

            ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "Language" character varying(16) NOT NULL DEFAULT 'en';
            ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "ImageQuality" character varying(20) NOT NULL DEFAULT 'original';
            ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "LastAccessedAt" timestamp with time zone NULL;
            ALTER TABLE chapters ADD COLUMN IF NOT EXISTS "LastReaderOpenedAt" timestamp with time zone NULL;

            CREATE TABLE IF NOT EXISTS archive_recovery_events (
                "Id" uuid PRIMARY KEY,
                "MangaDexId" character varying(80) NOT NULL,
                "ChapterSourceId" character varying(100) NOT NULL,
                "Action" character varying(30) NOT NULL,
                "OccurredAt" timestamp with time zone NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_archive_recovery_events_Action_OccurredAt" ON archive_recovery_events ("Action", "OccurredAt");

            INSERT INTO user_manga_entries ("Id", "UserId", "MangaEntryId", "ReadingStatus", "Notes", "CreatedAt", "UpdatedAt")
            SELECT gen_random_uuid(),
                   "UserId",
                   "Id",
                   COALESCE("ReadingStatus", 'planned'),
                   COALESCE("Notes", ''),
                   "CreatedAt",
                   "UpdatedAt"
            FROM manga_entries
            WHERE "UserId" IS NOT NULL
              AND NOT EXISTS (
                  SELECT 1
                  FROM user_manga_entries
                  WHERE user_manga_entries."UserId" = manga_entries."UserId"
                    AND user_manga_entries."MangaEntryId" = manga_entries."Id"
              );

            UPDATE manga_entries
            SET "CreatedByUserId" = "UserId"
            WHERE "CreatedByUserId" IS NULL AND "UserId" IS NOT NULL;

            CREATE INDEX IF NOT EXISTS "IX_manga_entries_OpenLibraryKey" ON manga_entries ("OpenLibraryKey");
            INSERT INTO admin_issues ("Id", "Kind", "SubjectType", "SubjectId", "TitleSnapshot", "MetadataJson", "CreatedAt", "UpdatedAt")
            SELECT gen_random_uuid(), 'cover-image', 'catalog-manga', m."Id", left(m."Title", 255),
                   jsonb_build_object('coverUrl', m."CoverUrl"), now(), now()
            FROM manga_entries m
            WHERE btrim(coalesce(m."CoverUrl", '')) = ''
              AND NOT EXISTS (SELECT 1 FROM admin_issues i
                  WHERE i."Kind" = 'cover-image' AND i."SubjectType" = 'catalog-manga' AND i."SubjectId" = m."Id")
            ON CONFLICT DO NOTHING;
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MyAnimeListId" ON manga_entries ("MyAnimeListId");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_Title" ON manga_entries ("Title");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MangaDexLatestChapterObservedAt" ON manga_entries ("MangaDexLatestChapterObservedAt");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_ExternalReaderLatestChapterObservedAt" ON manga_entries ("ExternalReaderLatestChapterObservedAt");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MangaDexLatestChapterPublishedAt" ON manga_entries ("MangaDexLatestChapterPublishedAt");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MangaDexNonHiatusSince" ON manga_entries ("MangaDexNonHiatusSince");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MangaDexLastSyncedAt" ON manga_entries ("MangaDexLastSyncedAt");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MangaDexLastPrefetchedAt" ON manga_entries ("MangaDexLastPrefetchedAt");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MangaDexLastBackfilledAt" ON manga_entries ("MangaDexLastBackfilledAt");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MangaDexLastMatchAttemptAt" ON manga_entries ("MangaDexLastMatchAttemptAt");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MangaUpdatesId" ON manga_entries ("MangaUpdatesId");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MangaUpdatesLastSyncedAt" ON manga_entries ("MangaUpdatesLastSyncedAt");
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MangaUpdatesLastMatchAttemptAt" ON manga_entries ("MangaUpdatesLastMatchAttemptAt");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_user_manga_entries_UserId_MangaEntryId" ON user_manga_entries ("UserId", "MangaEntryId");
            CREATE INDEX IF NOT EXISTS "IX_user_manga_entries_UserId_ReadingStatus" ON user_manga_entries ("UserId", "ReadingStatus");
            CREATE INDEX IF NOT EXISTS "IX_user_manga_entries_UserId_LastExternalReaderVerifiedAt" ON user_manga_entries ("UserId", "LastExternalReaderVerifiedAt");
            CREATE INDEX IF NOT EXISTS "IX_user_manga_entries_UserId_ExternalReaderCheckPendingAt" ON user_manga_entries ("UserId", "ExternalReaderCheckPendingAt");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_mangadex_language_latest_chapters_MangaEntryId_Language" ON mangadex_language_latest_chapters ("MangaEntryId", "Language");
            DROP INDEX IF EXISTS "IX_chapters_SeriesId_SourceId";
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_chapters_SeriesId_SourceId_ImageQuality" ON chapters ("SeriesId", "SourceId", "ImageQuality");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_notifications_UserId_MangaEntryId_Type_ChapterNumber_Language" ON notifications ("UserId", "MangaEntryId", "Type", "ChapterNumber", "Language");
            CREATE INDEX IF NOT EXISTS "IX_notifications_UserId_ReadAt_CreatedAt" ON notifications ("UserId", "ReadAt", "CreatedAt");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_web_push_subscriptions_Endpoint" ON web_push_subscriptions ("Endpoint");
            """);

        await db.Database.ExecuteSqlRawAsync($$"""
            CREATE TABLE IF NOT EXISTS media_types (
                "Code" character varying(24) PRIMARY KEY,
                "Label" character varying(80) NOT NULL
            );
            INSERT INTO media_types ("Code", "Label") VALUES
                ('unspecified', 'Unspecified'), ('manga', 'Manga'), ('manhwa', 'Manhwa'),
                ('manhua', 'Manhua'), ('webtoon', 'Webtoon'), ('light_novel', 'Light novel'),
                ('novel', 'Novel'), ('one_shot', 'One-shot'), ('doujinshi', 'Doujinshi'),
                ('other', 'Other'), ('imported', 'Imported format')
            ON CONFLICT ("Code") DO NOTHING;

            ALTER TABLE manga_entries ADD COLUMN IF NOT EXISTS "MediaTypeCode" character varying(24)
                GENERATED ALWAYS AS ({{MangaHubDbContext.MediaTypeCodeSql}}) STORED;
            DO $media_type$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'manga_entries'::regclass
                    AND conname = 'FK_manga_entries_media_types_MediaTypeCode') THEN
                    ALTER TABLE manga_entries ADD CONSTRAINT "FK_manga_entries_media_types_MediaTypeCode"
                        FOREIGN KEY ("MediaTypeCode") REFERENCES media_types ("Code") ON DELETE RESTRICT;
                END IF;
            END;
            $media_type$;
            CREATE INDEX IF NOT EXISTS "IX_manga_entries_MediaTypeCode" ON manga_entries ("MediaTypeCode");
            """);
    }
}
