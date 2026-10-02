using System.IO.Compression;
using System.Net.Http.Headers;
using Google.Protobuf;

namespace DotSpark.Viewer;

/// <summary>
/// bytebin client (lucko/bytebin). spark POSTs the gzipped protobuf with
/// <c>Content-Encoding: gzip</c> and takes the key from the <c>Location</c> header; the viewer then
/// GETs <c>{bytebinUrl}/{key}</c> and hands the bytes straight to the generated parser, so the stored
/// representation must stay identical to what spark stores.
/// </summary>
public sealed class BytebinClient : IDisposable
{
    private readonly HttpClient _http;

    public BytebinClient(string baseUrl, string userAgent = "dotspark-plugin")
    {
        BaseUrl = baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    }

    public string BaseUrl { get; }

    public async Task<string> PostAsync(IMessage message, string contentType, string? userAgentExtra, CancellationToken token = default)
    {
        using var body = new MemoryStream();
        using (var gzip = new GZipStream(body, CompressionLevel.Fastest, leaveOpen: true))
        {
            message.WriteTo(gzip);
        }

        body.Position = 0;
        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "post")
        {
            Content = new StreamContent(body)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        request.Content.Headers.ContentEncoding.Add("gzip");
        if (userAgentExtra is not null)
        {
            request.Headers.UserAgent.ParseAdd(userAgentExtra);
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var key = response.Headers.Location?.ToString();
        if (string.IsNullOrEmpty(key))
        {
            throw new InvalidOperationException("bytebin did not return a Location header");
        }

        return key;
    }

    public void Dispose() => _http.Dispose();
}
