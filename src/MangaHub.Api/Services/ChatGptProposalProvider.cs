using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace MangaHub.Api.Services;

public sealed class ChatGptProposalProvider(IConfiguration configuration, IHttpClientFactory clients)
{
    private static readonly SemaphoreSlim CredentialLock = new(1);
    private string? Path => configuration["MangaHub:IssueProposals:ChatGptCredentialFile"];
    public bool Enabled => !string.IsNullOrWhiteSpace(Path);
    public bool IsConnected => Enabled && File.Exists(Path);
    private DateTimeOffset? lastVerifiedAt;
    private readonly object statusLock = new();
    private readonly SemaphoreSlim automaticCheck = new(1);
    private DateTimeOffset nextAutomaticCheck;

    public DateTimeOffset? LastVerifiedAt
    {
        get { lock (statusLock) return IsConnected ? lastVerifiedAt : null; }
    }

    private sealed record Credentials(string client_id, string access_token, string refresh_token, DateTimeOffset expires_at);

    public async Task VerifyIfDueAsync(string? model, CancellationToken token)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(model) || !await automaticCheck.WaitAsync(0, token)) return;
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now < nextAutomaticCheck || LastVerifiedAt is { } verified && now - verified < TimeSpan.FromMinutes(30)) return;
            nextAutomaticCheck = now.AddMinutes(5);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await DraftAsync(model, "Reply with only OK.", "Connection test.", timeout.Token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is (HttpRequestException
            or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException
            or KeyNotFoundException or OperationCanceledException))
        {
            // The status remains unverified; detailed errors are available in Operations.
        }
        finally { automaticCheck.Release(); }
    }

    public async Task<string> DraftAsync(string model, string instructions, string input, CancellationToken token, bool webResearch = false)
    {
        try
        {
            var text = await SendDraftAsync(model, instructions, input, token, webResearch);
            lock (statusLock) lastVerifiedAt = DateTimeOffset.UtcNow;
            return text.Text;
        }
        catch
        {
            lock (statusLock) lastVerifiedAt = null;
            throw;
        }
    }

    public record Completion(string Text, int? InputTokens, int? OutputTokens);

    public Task<Completion> TranslateAsync(string model, string instructions, List<object> content, CancellationToken token) =>
        SendDraftAsync(model, instructions, content, token, false);

    internal Task<Completion> TranslateChapterAsync(string model, string instructions, List<object> content, CancellationToken token) =>
        SendDraftAsync(model, instructions, content, token, false, chapter: true);

    private async Task<Completion> SendDraftAsync(string model, string instructions, object input, CancellationToken token, bool webResearch, bool chapter = false)
    {
        var credentials = await GetCredentialsAsync(token);
        using var client = clients.CreateClient();
        if (chapter) client.Timeout = TimeSpan.FromMinutes(4);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
        request.Headers.Authorization = new("Bearer", credentials.access_token);
        request.Headers.UserAgent.ParseAdd("MangaHub/1.0");
        request.Content = JsonContent.Create(new
        {
            model, store = false, stream = true, instructions,
            input = new[] { new { role = "user", content = input } },
            tools = webResearch ? new[] { new { type = "web_search" } } : []
        });
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
        {
            string? code = null;
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                try
                {
                    using var failure = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                    code = ReadFailureCode(failure.RootElement);
                }
                catch (JsonException) { }
            }
            throw new ChatGptRequestException($"OpenAI returned HTTP {(int)response.StatusCode}", code, webResearch)
            {
                CanRetryWithoutImages = (int)response.StatusCode >= 500 || code is "invalid_image" or "image_too_large"
                    or "invalid_image_format" or "unsupported_image" or "invalid_image_url" or "context_length_exceeded"
            };
        }
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        var result = new StringBuilder();
        var evidence = webResearch ? new IssueProposalResearch.Evidence() : null;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].TrimStart();
            if (!data.StartsWith('{')) continue;
            using var evt = JsonDocument.Parse(data);
            var node = evt.RootElement;
            evidence?.Observe(node);
            switch (node.GetProperty("type").GetString())
            {
                case "response.output_text.delta":
                    result.Append(node.GetProperty("delta").GetString());
                    if (result.Length > (chapter ? 160000 : 24000)) throw new InvalidOperationException("ChatGPT response exceeded the local response limit.");
                    break;
                case "response.completed":
                    if (string.IsNullOrWhiteSpace(result.ToString()))
                        throw new ChatGptRequestException("ChatGPT returned no proposal", null, webResearch) { CanRetryWithoutImages = true };
                    int? Count(string name) => node.TryGetProperty("response", out var completed)
                        && completed.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object
                        && usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                        && value.TryGetInt32(out var count) ? count : null;
                    return new(evidence?.Complete(node.GetProperty("response"), result.ToString()) ?? result.ToString(),
                        Count("input_tokens"), Count("output_tokens"));
                case "response.failed":
                case "response.incomplete":
                case "error":
                    throw new ChatGptRequestException("OpenAI did not complete the response", ReadFailureCode(node), webResearch);
            }
        }
        throw new ChatGptRequestException("The OpenAI stream ended before completion", null, webResearch) { CanRetryWithoutImages = true };
    }

    private static string? ReadFailureCode(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) return null;
        if (node.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object) node = response;
        if (node.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) node = error;
        else if (node.TryGetProperty("incomplete_details", out var incomplete) && incomplete.ValueKind == JsonValueKind.Object) node = incomplete;
        foreach (var field in new[] { "code", "reason" })
            if (node.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 and <= 64 } code
                && code.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')) return code;
        return null;
    }

    private async Task<Credentials> GetCredentialsAsync(CancellationToken token)
    {
        await CredentialLock.WaitAsync(token);
        try
        {
            var path = Path ?? throw new InvalidOperationException("ChatGPT is not configured.");
            if (!File.Exists(path)) throw new InvalidOperationException("Connect ChatGPT using the MangaHub companion.");
            var saved = JsonSerializer.Deserialize<Credentials>(await File.ReadAllTextAsync(path, token))
                ?? throw new InvalidOperationException("ChatGPT credentials are missing.");
            if (saved.expires_at > DateTimeOffset.UtcNow.AddMinutes(2)) return saved;
            using var client = clients.CreateClient();
            using var response = await client.PostAsync("https://auth.openai.com/api/accounts/oauth/token", new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token", ["client_id"] = saved.client_id,
                    ["refresh_token"] = saved.refresh_token, ["resource"] = "https://api.openai.com/v1"
                }), token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("ChatGPT renewal failed. Reconnect using the MangaHub companion.");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            var root = json.RootElement;
            if (root.TryGetProperty("scope", out var scope) && !(scope.GetString() ?? "").Split(' ').Contains("chatgpt.tokens.use.direct"))
                throw new InvalidOperationException("ChatGPT plan permission is missing.");
            var renewed = saved with
            {
                access_token = root.GetProperty("access_token").GetString()!,
                refresh_token = root.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString()! : saved.refresh_token,
                expires_at = DateTimeOffset.UtcNow.AddSeconds(root.GetProperty("expires_in").GetInt32())
            };
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using (var stream = new FileStream(temporary, options))
                    await JsonSerializer.SerializeAsync(stream, renewed, cancellationToken: CancellationToken.None);
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return renewed;
        }
        finally { CredentialLock.Release(); }
    }
}

public sealed class ChatGptRequestException(string failure, string? code, bool webResearch)
    : InvalidOperationException(failure + (code is null ? "" : $" ({code})")
        + (webResearch ? " with web research enabled." : "."))
{
    public bool CanRetryWithoutImages { get; init; }
}
