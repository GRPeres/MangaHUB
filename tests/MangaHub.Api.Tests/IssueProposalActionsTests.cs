using MangaHub.Api.Services;

namespace MangaHub.Api.Tests;

public sealed class IssueProposalActionsTests
{
    [Theory]
    [InlineData("ongoing", 1, 4, 24, 30)]
    [InlineData("completed", 1, 4, 24, 90)]
    [InlineData("hiatus", 1, 4, 24, null)]
    [InlineData("ongoing", 8, 4, 24, null)]
    [InlineData("ongoing", -1, 4, 24, null)]
    [InlineData("ongoing", 1, 12, 24, null)]
    [InlineData("ongoing", 1, 2, 26, null)]
    [InlineData("ongoing", 1, 28, null, null)]
    public void CoverageSnoozeRequiresFreshConsistentObservedEvidence(
        string status, int daysAgo, int gap, int? readable, int? expected)
    {
        var now = DateTimeOffset.UtcNow;
        var evidence = System.Text.Json.JsonSerializer.Serialize(new
        {
            checkedAt = now.AddDays(-daysAgo), latestAnyLanguageChapter = 28,
            affectedLanguageSets = new[] { new { latestReadableChapter = readable, chaptersBehind = gap } }
        });
        Assert.Equal(expected, IssueProposalEvidence.ConfirmedCoverageSnooze(evidence, status, now));
    }

    [Theory]
    [InlineData("current", "leave", null, false, true)]
    [InlineData("current", "leave", null, true, true)]
    [InlineData("old", "snooze", null, false, false)]
    [InlineData("current", "leave", 2, false, true)]
    [InlineData("current", "leave", 7, false, false)]
    [InlineData("current", "leave", 2, true, false)]
    [InlineData("current", "snooze", 10, false, true)]
    [InlineData("current", "snooze", 10, true, false)]
    public void DraftEligibilityOnlyDependsOnCurrentIssueEvidenceAndReview(
        string previousSnapshot, string action, int? reviewedDaysAgo, bool manual, bool blocked)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(blocked, IssueProposalActions.BlocksNewDraft("current", previousSnapshot, action,
            reviewedDaysAgo is { } days ? now.AddDays(-days) : null, now, manual));
    }

    [Theory]
    [InlineData("""{"proposals":[{"number":1,"action":"snooze","days":7,"reason":"Recheck"}]}""", "snooze", false)]
    [InlineData("""[{"number":1,"action":"leave","reason":"Uncertain"}]""", "leave", false)]
    [InlineData("""[{"number":1,"reason":"Recheck"}]""", "leave", true)]
    [InlineData("""[{"number":1,"action":"snooze","reason":"Recheck"}]""", "leave", true)]
    [InlineData("""[{"number":1,"action":"repair_mal","value":"12","reason":"ID"}]""", "candidate", true)]
    [InlineData("""[{"number":1,"action":"mark_hiatus","sourceUrl":"https://publisher.example/news","reason":"Hiatus"}]""", "mark_hiatus", false)]
    public void RetriesMalformedActionsButNotDeliberateLeaveOrMissingEvidence(string response, string action, bool retry)
    {
        var malformed = false;
        var draft = IssueProposalActions.Create(Guid.NewGuid(), "key", Guid.NewGuid(), "snapshot", 1,
            response, null, null, "mangadex-release-stalled", () => malformed = true);
        Assert.Equal(action, draft.Action);
        Assert.Equal(retry, malformed);
    }

    [Theory]
    [InlineData("https://publisher.example/cover.jpg", "", "replace_cover")]
    [InlineData("https://publisher.example/cover.jpg", "?utm_source=openai", "replace_cover")]
    [InlineData("https://publisher.example/cover.jpg", "?edition=2", "replace_cover")]
    [InlineData("https://publisher.example/cover.jpg", null, "replace_cover")]
    [InlineData("http://publisher.example/cover.jpg", "", "candidate")]
    [InlineData("https://127.0.0.1/cover.jpg", "", "candidate")]
    public void CoverProposalRequiresAnEvidenceUrlAndHttpsCandidateNotCitationMetadata(string cover, string? citationQuery, string expected)
    {
        const string sourceUrl = "https://publisher.example/manga";
        var response = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new { number = 1, action = "replace_cover", reason = "Publisher cover", value = cover, sourceUrl }
        });
        if (citationQuery is not null) response += "\n\nResearch sources:\n" + sourceUrl + citationQuery;
        var draft = IssueProposalActions.Create(Guid.NewGuid(), "key", Guid.NewGuid(), "snapshot", 1,
            response, null, null, "cover-image");
        Assert.Equal(expected, draft.Action);
    }

    [Theory]
    [InlineData("""{"output":[{"type":"web_search_call"}]}""", "no URL citations")]
    [InlineData("""{"output":[]}""", "no web search call")]
    public void UncitedResearchPreservesDiagnosticWithoutBlockingTheProposal(string providerOutput, string diagnostic)
    {
        using var provider = System.Text.Json.JsonDocument.Parse(providerOutput);
        const string response = """[{"number":1,"action":"mark_hiatus","reason":"A hiatus was suggested","sourceUrl":"https://publisher.example/hiatus"}]""";
        var draft = IssueProposalActions.Create(Guid.NewGuid(), "key", Guid.NewGuid(), "snapshot", 1,
            IssueProposalResearch.AttachSources(provider.RootElement, response), null, null, "mangadex-release-stalled");
        Assert.Equal("mark_hiatus", draft.Action);
        Assert.Equal("https://publisher.example/hiatus", draft.SourceUrl);
        Assert.Contains("A hiatus was suggested", draft.Text);
        Assert.Contains(diagnostic, draft.Text);
    }

    [Theory]
    [InlineData("refresh_chapters", "mangadex-release-stalled", "", "", "refresh_chapters")]
    [InlineData("clear_hiatus", "mangadex-language-coverage", "", "", "clear_hiatus")]
    [InlineData("mark_complete", "mangadex-release-stalled", "", "", "mark_complete")]
    [InlineData("record_external", "mangadex-language-coverage", "4.5", "pt-br", "record_external")]
    [InlineData("record_external", "mangadex-language-coverage", "4.5555", "en", "candidate")]
    [InlineData("repair_mal", "mangadex-identity-mismatch", "42", "", "repair_mal")]
    [InlineData("repair_mangaupdates", "mangadex-release-stalled", "abc123", "", "repair_mangaupdates")]
    [InlineData("repair_mangaupdates", "mangadex-release-stalled", "bad/path", "", "candidate")]
    public void ParsesAdditionalActions(string action, string kind, string value, string language, string expected)
    {
        const string sourceUrl = "https://publisher.example/announcement";
        var response = System.Text.Json.JsonSerializer.Serialize(new[] { new { number = 1, action, value, language, sourceUrl, reason = "Evidence" } });
        var draft = IssueProposalActions.Create(Guid.NewGuid(), "key", Guid.NewGuid(), "snapshot", 1,
            response + "\n\nResearch sources:\n" + sourceUrl, null, null, kind);
        Assert.Equal(expected, draft.Action);
    }
    [Theory]
    [InlineData("mangadex-release-stalled", "https://publisher.example/hiatus", "mark_hiatus")]
    [InlineData("mangadex-release-stalled", "https://other.example/page", "mark_hiatus")]
    [InlineData("mangadex-language-coverage", "https://publisher.example/hiatus", "candidate")]
    public void HiatusRequiresAStallIssueButNotAMatchingCitation(string kind, string citedUrl, string expected)
    {
        const string response = """[{"number":1,"action":"mark_hiatus","reason":"Publisher announced a hiatus","sourceUrl":"https://publisher.example/hiatus"}]""";
        var draft = IssueProposalActions.Create(Guid.NewGuid(), "key", Guid.NewGuid(), "snapshot", 1,
            response + "\n\nResearch sources:\n" + citedUrl, null, null, kind);
        Assert.Equal(expected, draft.Action);
    }
    [Fact]
    public void EvidenceOmitsPrivateMetadataAndOnlyIncludesAggregateLanguages()
    {
        var facts = IssueProposalEvidence.ReadIssueFacts("""
            {"maximumChapterGap":4,"fallbackReaderUrl":"http://private.local","userId":"secret",
             "affectedLanguageSets":[{"preferredLanguages":["en","pt-br"],"currentChapter":17,"userId":"secret"}]}
            """);
        Assert.Equal(2, facts.Count);
        Assert.Equal("4", facts["maximumChapterGap"]);
        Assert.Equal("en, pt-br", facts["affectedLanguages"]);
    }
    [Theory]
    [InlineData("snooze", 30, "snooze")]
    [InlineData("snooze", 999, "candidate")]
    [InlineData("delete", 30, "leave")]
    [InlineData("repair_mangadex", 30, "leave")]
    public void ParseOnlyAllowsSupportedValidatedActions(string action, int days, string expected)
    {
        var response = System.Text.Json.JsonSerializer.Serialize(new[] { new { number = 1, action, days, reason = "Evidence summary" } });
        var draft = IssueProposalActions.Create(Guid.NewGuid(), "key", Guid.NewGuid(), "snapshot", 1, response, null, null);
        Assert.Equal(expected, draft.Action);
    }

    [Fact]
    public void RepairUsesTheServerCandidateNotAModelProvidedId()
    {
        var candidate = Guid.NewGuid();
        var response = """[{"number":1,"action":"repair_mangadex","reason":"Verified match","replacementId":"invented"}]""";
        var draft = IssueProposalActions.Create(Guid.NewGuid(), "key", Guid.NewGuid(), "snapshot", 1, response, candidate.ToString(), "42");
        Assert.Equal("repair_mangadex", draft.Action);
        Assert.Equal(candidate.ToString(), draft.ReplacementId);
    }

    [Fact]
    public void KeepsACoverSourceWithoutAnImageAsANonApprovableCandidate()
    {
        const string response = """[{"number":1,"action":"replace_cover","reason":"Publisher page","sourceUrl":"https://publisher.example/book"}]""";
        var draft = IssueProposalActions.Create(Guid.NewGuid(), "key", Guid.NewGuid(), "snapshot", 1,
            response, null, null, "cover-image");
        Assert.Equal("candidate", draft.Action);
        Assert.Equal("https://publisher.example/book", draft.SourceUrl);
        Assert.Null(draft.ActionValue);
        Assert.False(IssueProposalActions.IsActionable(draft.Action));
    }

    [Fact]
    public void FingerprintIgnoresCheckTimeButNotChapterEvidence()
    {
        var original = IssueProposalActions.Fingerprint("""{"latestChapter":10,"checkedAt":"old"}""");
        Assert.Equal(original, IssueProposalActions.Fingerprint("""{"latestChapter":10,"checkedAt":"new"}"""));
        Assert.NotEqual(original, IssueProposalActions.Fingerprint("""{"latestChapter":11,"checkedAt":"new"}"""));
    }
}
