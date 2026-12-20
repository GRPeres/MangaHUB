namespace MangaHub.Core.Dto;

public record BetaSettings(bool Available, bool Enabled, string[] Targets, string? PreferredLanguages = null);
public record TranslationPolicy(bool Enabled, int DailyPages, string Mode);
public record ReaderBubble(double[] Bounds, string Text, double[][][]? Polygons = null, bool AllCaps = false, int VerticalAngle = 0);
public record ReaderTranslation(string Target, int Width, int Height, ReaderBubble[] Bubbles, bool Fallback);
public record TranslationPageEvent(bool Generating, ReaderTranslation? Page = null, string? Error = null,
    bool Retryable = false, bool BudgetExhausted = false);
public record TranslationReview(int Naturalness, int Readability, int Coherence, int Placement,
    string? Comment, int? ProblemPage);
public record TranslationGroup(string Version, int Started, int Finished, int Abandoned, int Reviews,
    double[] Ratings, int Generated, int CacheHits, int Failures, int Fallbacks, double AverageMs, long Tokens, int UnknownUsage);
public record TranslationReport(string Title, string Chapter, string Version, TranslationReview Review);
public record TranslationDashboard(TranslationPolicy Policy, int Used, TranslationGroup[] Groups, TranslationReport[] Reports,
    TranslationTiming[]? Timings = null);
public record TranslationCall(int Pages, int ImageBytes, int? InputTokens, int? OutputTokens, double Ms, bool Received);
public record TranslationTiming(DateTimeOffset Finished, string Path, string Title, string Chapter, string Mode,
    string Outcome, int Pages, int OcrCalls, double TotalMs, Dictionary<string,double> Stages, TranslationCall[] Calls);

public record LabChapter(Guid Id, string Series, string Title, string Number, string Language,
    string Quality, int Pages, bool Archived, string[] Engines);
public record LabRequest(Guid ChapterId, int PageIndex, string Mode, string Engine, string Direction = "auto");
public record LabPage(Guid ChapterId, int PageIndex, string Hash);
public record LabRegion(int Id, double[] Bounds, string Text, int ReadingOrder, string Type,
    double? Confidence = null, double[][][]? Polygons = null, int VerticalAngle = 0);
public record LabReference(LabPage Page, LabRegion[] Regions, string Direction = "auto");
public record LabOutput(int Width, int Height, LabRegion[] Regions, int ElapsedMs, int? PeakMiB, bool Cold,
    string? DetectorVersion = null);
public record LabResult(LabPage Page, string Language, string Quality, string Engine, string EngineVersion, LabOutput Output, string Direction = "auto");
public record LabPreview(LabPage Page, string Image, LabResult[] Results, LabReference? Reference);
public record LabScore(string Language, string Quality, string Engine, int Pages, double? Recall,
    double? Precision, double? Placement, double? Accuracy, double? Order, double? WarmMs, int? PeakMiB,
    double? SpeechRetained = null, double? EffectLeakage = null, int DialogueCount = 0, int EffectCount = 0);
public record LabRun(Guid Id, LabRequest Request, string State, int Done, int Total, string? Error = null, LabScore[]? Scores = null);
public record LabState(bool Enabled, LabChapter[] Chapters, LabPage[] References, LabRun? Run, bool CanTranslate = false);
public record TranslationRequest(Guid ChapterId, int Start, int Count, string Engine, string Direction, string Mode, string Target,
    string? ExpectedPageHash = null, bool AllowTextFallback = true);
public record TranslatedLine(int Page, int Id, string Translation, string? SkipReason = null)
{
    public static bool IsSkipMarker(string text) =>
        text.Trim().Trim('[', ']', '<', '>').Trim().Equals("skip", StringComparison.OrdinalIgnoreCase);
}
public record TranslationBatch(LabPage[] Pages, TranslatedLine[] Lines, int Images, int ElapsedMs,
    int? InputTokens, int? OutputTokens, string? Model = null, bool TextFallback = false);
