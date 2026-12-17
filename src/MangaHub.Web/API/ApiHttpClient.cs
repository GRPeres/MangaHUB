using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MangaHub.Web.Services;
using Microsoft.AspNetCore.Components.WebAssembly.Http;

namespace MangaHub.Web.API;

public sealed class ApiHttpClient(HttpClient http, SessionTokenStore tokens)
{
    public async Task ReadJsonLinesAsync<T>(string url, Action<T> onValue, CancellationToken cancellationToken, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        await AddAuthorizationAsync(request);
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
        request.SetBrowserResponseStreamingEnabled(true);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (JsonSerializer.Deserialize<T>(line, JsonSerializerOptions.Web) is { } value)
                onValue(value);
        }
    }

    public async Task<TResponse?> GetAsync<TResponse>(string url, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        await AddAuthorizationAsync(request);
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
        using var response = await http.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode ? await ReadJsonOrDefaultAsync<TResponse>(response) : default;
    }

    public async Task<TResponse?> SendAsync<TRequest, TResponse>(HttpMethod method, string url, TRequest payload)
    {
        using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(payload) };
        await AddAuthorizationAsync(request);
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
        using var response = await http.SendAsync(request);
        return response.IsSuccessStatusCode ? await ReadJsonOrDefaultAsync<TResponse>(response) : default;
    }

    public async Task<ApiCallResult<TResponse>> SendWithResultAsync<TRequest, TResponse>(HttpMethod method, string url, TRequest payload,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(payload) };
        await AddAuthorizationAsync(request);
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
        using var response = await http.SendAsync(request, cancellationToken);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
            return new ApiCallResult<TResponse>(default, (int)response.StatusCode, DescribeUnexpectedResponse(response));
        if (response.IsSuccessStatusCode)
        {
            return new ApiCallResult<TResponse>(await ReadJsonOrDefaultAsync<TResponse>(response), (int)response.StatusCode, "");
        }

        var body = await response.Content.ReadAsStringAsync();
        if (body.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
            return new ApiCallResult<TResponse>(default, (int)response.StatusCode, DescribeUnexpectedResponse(response));
        return new ApiCallResult<TResponse>(default, (int)response.StatusCode, ReadErrorMessage(body));
    }

    public async Task<bool> SendWithoutResponseAsync<TRequest>(HttpMethod method, string url, TRequest payload)
    {
        using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(payload) };
        await AddAuthorizationAsync(request);
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
        using var response = await http.SendAsync(request);
        return response.IsSuccessStatusCode;
    }

    public async Task<bool> DeleteAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, url);
        await AddAuthorizationAsync(request);
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
        using var response = await http.SendAsync(request);
        return response.IsSuccessStatusCode;
    }

    public async Task<TResponse?> SendMultipartAsync<TResponse>(string url, MultipartFormDataContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        await AddAuthorizationAsync(request);
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.Include);
        using var response = await http.SendAsync(request);
        return response.IsSuccessStatusCode ? await ReadJsonOrDefaultAsync<TResponse>(response) : default;
    }

    public string GetAbsoluteUrl(string url) => new Uri(http.BaseAddress!, url).ToString();

    private async Task AddAuthorizationAsync(HttpRequestMessage request)
    {
        var sessionToken = await tokens.GetAsync();
        if (!string.IsNullOrWhiteSpace(sessionToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);
        }
    }

    private static async Task<TResponse?> ReadJsonOrDefaultAsync<TResponse>(HttpResponseMessage response)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
        {
            return default;
        }

        var json = await response.Content.ReadAsStringAsync();
        return string.IsNullOrWhiteSpace(json)
            ? default
            : JsonSerializer.Deserialize<TResponse>(json, JsonSerializerOptions.Web);
    }

    private static string DescribeUnexpectedResponse(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        var reason = status is 408 or 504 or 522 or 524
            ? "The request timed out. Refresh before retrying to check whether the operation completed."
            : "The server or gateway returned a web page instead of a MangaHub API response.";
        var ray = response.Headers.TryGetValues("CF-Ray", out var values) ? values.FirstOrDefault() : null;
        return $"HTTP {status}: {reason}" + (string.IsNullOrWhiteSpace(ray) ? "" : $" Cloudflare Ray: {ray}.");
    }

    private static string ReadErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "The server did not provide a reason.";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return root.ValueKind == JsonValueKind.String ? root.GetString() ?? "" : body[..Math.Min(300, body.Length)];
            foreach (var property in new[] { "detail", "title", "message" })
            {
                if (root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return value.GetString()!;
                }
            }
        }
        catch (JsonException)
        {
            // Plain-text error responses are still useful to the caller.
        }

        return body.Length <= 300 ? body : body[..300] + "...";
    }
}
