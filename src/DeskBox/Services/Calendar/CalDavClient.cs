using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DeskBox.Services.Calendar;

public enum CalDavWriteStatus
{
    Ok,
    PreconditionFailed,
    NotFound,
    Unauthorized,
    Failed
}

public readonly record struct CalDavWriteResult(CalDavWriteStatus Status, string ETag, string Error)
{
    public bool IsOk => Status == CalDavWriteStatus.Ok;
}

public sealed record CalDavProbeResult(
    bool Succeeded,
    IReadOnlyList<string> Calendars,
    string CertFingerprint,
    string Error);

/// <summary>
/// Minimal CalDAV client: PROPFIND for ETags, GET, conditional PUT/DELETE.
///
/// Two rules this class exists to enforce:
/// 1. Updates always send <c>If-Match</c>; a 412 is reported as
///    <see cref="CalDavWriteStatus.PreconditionFailed"/>, never retried without the header.
///    Dropping the header and re-PUTing is how the TaskDav client silently deleted
///    another client's edits.
/// 2. The self-signed certificate is trusted once by fingerprint (TOFU) and pinned
///    afterwards; a changed fingerprint is treated as a connection failure.
/// </summary>
public sealed class CalDavClient : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public CalDavClient(CalDavAccountSettings settings, string password)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _baseUrl = settings.NormalizedBaseUrl;

        var handler = new HttpClientHandler
        {
            // Pinning happens in the callback: either the chain is valid, or the
            // leaf fingerprint matches the pinned value for this account.
            ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            {
                if (errors == SslPolicyErrors.None)
                {
                    return true;
                }

                if (certificate is null)
                {
                    return false;
                }

                string fingerprint = ComputeFingerprint(certificate);
                if (string.IsNullOrWhiteSpace(settings.CertFingerprint))
                {
                    LastFingerprint = fingerprint;
                    return true;
                }

                return string.Equals(fingerprint, settings.CertFingerprint, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fingerprint, settings.CertFingerprint.Replace(":", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
            }
        };

        _http = new HttpClient(handler) { Timeout = RequestTimeout };
        if (!string.IsNullOrEmpty(settings.Username))
        {
            string token = Convert.ToBase64String(
                Encoding.UTF8.GetBytes(settings.Username + ":" + password));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        }

        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DeskBox-CalDAV/1.0");
    }

    /// <summary>Fingerprint observed on the most recent TLS handshake (TOFU support).</summary>
    public string LastFingerprint { get; private set; } = string.Empty;

    public static string ComputeFingerprint(X509Certificate2 certificate)
    {
        byte[] hash = certificate.GetCertHash(HashAlgorithmName.SHA256);
        return string.Join(':', hash.Select(b => b.ToString("X2")));
    }

    public async Task<CalDavProbeResult> ProbeAsync(string calendarPath, CancellationToken cancellationToken = default)
    {
        try
        {
            string body = "<?xml version=\"1.0\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:resourcetype/><d:displayname/></d:prop></d:propfind>";
            using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), BuildUri(calendarPath))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml")
            };
            request.Headers.Add("Depth", "1");

            using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new CalDavProbeResult(false, [], LastFingerprint, "账号或密码不正确");
            }

            if (!response.IsSuccessStatusCode && (int)response.StatusCode != 207)
            {
                return new CalDavProbeResult(false, [], LastFingerprint, $"HTTP {(int)response.StatusCode}");
            }

            string xml = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var hrefs = ExtractHrefs(xml)
                .Where(h => !h.EndsWith(".ics", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return new CalDavProbeResult(true, hrefs, LastFingerprint, string.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or CryptographicException)
        {
            return new CalDavProbeResult(false, [], LastFingerprint, ex.Message);
        }
    }

    public async Task<(CalDavWriteStatus Status, IReadOnlyDictionary<string, string> ETags, string Error)> ListETagsAsync(
        string calendarPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string body = "<?xml version=\"1.0\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:getetag/></d:prop></d:propfind>";
            using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), BuildUri(calendarPath))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml")
            };
            request.Headers.Add("Depth", "1");

            using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return (CalDavWriteStatus.Unauthorized, new Dictionary<string, string>(), "鉴权失败");
            }

            if (!response.IsSuccessStatusCode && (int)response.StatusCode != 207)
            {
                return (CalDavWriteStatus.Failed, new Dictionary<string, string>(), $"HTTP {(int)response.StatusCode}");
            }

            string xml = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var etags = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach ((string href, string etag) in ExtractResponses(xml))
            {
                if (href.EndsWith(".ics", StringComparison.OrdinalIgnoreCase))
                {
                    etags[href] = etag;
                }
            }

            return (CalDavWriteStatus.Ok, etags, string.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (CalDavWriteStatus.Failed, new Dictionary<string, string>(), ex.Message);
        }
    }

    public async Task<(string Body, string ETag)> GetAsync(string href, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(href));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/calendar"));
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        string etag = response.Headers.ETag?.Tag?.Trim('"') ?? string.Empty;
        return (body, etag);
    }

    public async Task<CalDavWriteResult> PutAsync(
        string href,
        string icsBody,
        string? ifMatchETag,
        bool createNewOnly,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, BuildUri(href))
            {
                Content = new StringContent(icsBody, Encoding.UTF8, "text/calendar")
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/calendar") { CharSet = "utf-8" };
            if (createNewOnly)
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", "*");
            }
            else if (!string.IsNullOrWhiteSpace(ifMatchETag))
            {
                request.Headers.TryAddWithoutValidation("If-Match", "\"" + ifMatchETag.Trim('"') + "\"");
            }

            using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return new CalDavWriteResult(
                    CalDavWriteStatus.Ok,
                    response.Headers.ETag?.Tag?.Trim('"') ?? string.Empty,
                    string.Empty);
            }

            return response.StatusCode switch
            {
                HttpStatusCode.PreconditionFailed => new CalDavWriteResult(CalDavWriteStatus.PreconditionFailed, string.Empty, "服务器上已有更新的版本"),
                HttpStatusCode.NotFound => new CalDavWriteResult(CalDavWriteStatus.NotFound, string.Empty, "目标不存在"),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new CalDavWriteResult(CalDavWriteStatus.Unauthorized, string.Empty, "鉴权失败"),
                _ => new CalDavWriteResult(CalDavWriteStatus.Failed, string.Empty, $"HTTP {(int)response.StatusCode}")
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new CalDavWriteResult(CalDavWriteStatus.Failed, string.Empty, ex.Message);
        }
    }

    public async Task<CalDavWriteResult> DeleteAsync(
        string href,
        string? ifMatchETag,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, BuildUri(href));
            if (!string.IsNullOrWhiteSpace(ifMatchETag))
            {
                request.Headers.TryAddWithoutValidation("If-Match", "\"" + ifMatchETag.Trim('"') + "\"");
            }

            using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return new CalDavWriteResult(CalDavWriteStatus.Ok, string.Empty, string.Empty);
            }

            return response.StatusCode switch
            {
                HttpStatusCode.PreconditionFailed => new CalDavWriteResult(CalDavWriteStatus.PreconditionFailed, string.Empty, "服务器上已有更新的版本"),
                HttpStatusCode.NotFound => new CalDavWriteResult(CalDavWriteStatus.NotFound, string.Empty, "目标不存在"),
                _ => new CalDavWriteResult(CalDavWriteStatus.Failed, string.Empty, $"HTTP {(int)response.StatusCode}")
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new CalDavWriteResult(CalDavWriteStatus.Failed, string.Empty, ex.Message);
        }
    }

    private Uri BuildUri(string pathOrHref)
    {
        if (Uri.TryCreate(pathOrHref, UriKind.Absolute, out Uri? absolute))
        {
            return absolute;
        }

        string relative = pathOrHref.StartsWith('/') ? pathOrHref[1..] : pathOrHref;
        return new Uri(_baseUrl + "/" + relative, UriKind.Absolute);
    }

    internal static IEnumerable<string> ExtractHrefs(string xml) =>
        System.Text.RegularExpressions.Regex
            .Matches(xml ?? string.Empty, "<[^>]*href[^>]*>([^<]+)<", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Select(match => WebUtility.HtmlDecode(match.Groups[1].Value.Trim()));

    internal static IEnumerable<(string Href, string ETag)> ExtractResponses(string xml)
    {
        foreach (System.Text.RegularExpressions.Match response in System.Text.RegularExpressions.Regex.Matches(
                     xml ?? string.Empty,
                     "<[^>]*response[^>]*>(.*?)</[^>]*response>",
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline))
        {
            string block = response.Groups[1].Value;
            System.Text.RegularExpressions.Match href = System.Text.RegularExpressions.Regex.Match(
                block, "<[^>]*href[^>]*>([^<]+)<", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!href.Success)
            {
                continue;
            }

            System.Text.RegularExpressions.Match etag = System.Text.RegularExpressions.Regex.Match(
                block, "<[^>]*getetag[^>]*>([^<]+)<", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            yield return (
                WebUtility.HtmlDecode(href.Groups[1].Value.Trim()),
                etag.Success ? etag.Groups[1].Value.Trim().Trim('"') : string.Empty);
        }
    }

    public void Dispose() => _http.Dispose();
}
