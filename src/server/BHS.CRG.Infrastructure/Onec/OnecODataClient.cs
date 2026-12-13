using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

namespace BHS.CRG.Infrastructure.Onec;

internal sealed class OnecODataClient(HttpClient client, OnecSourceConnection source)
{
    internal const int MaxMetadataBytes = 16 * 1024 * 1024;
    internal const int MaxJsonBytes = 2 * 1024 * 1024;

    internal Task<MemoryStream> GetMetadataAsync(CancellationToken ct) =>
        GetAsync(new Uri(source.Root, "$metadata"), "application/xml", MaxMetadataBytes, ct);

    internal Task<MemoryStream> GetPageAsync(string set, string projection, int size, int offset, CancellationToken ct,
        string? filter = null)
    {
        var query = FormattableString.Invariant(
            $"?$select={Uri.EscapeDataString(projection)}&$orderby=Ref_Key%20asc&$top={size}&$skip={offset}&$format=json");
        if (filter is not null)
            query += $"&$filter={Uri.EscapeDataString(filter)}";
        return GetJsonAsync(Uri.EscapeDataString(set) + query, ct);
    }

    internal Task<MemoryStream> GetByKeyAsync(string set, string projection, Guid key, CancellationToken ct) =>
        GetJsonAsync($"{Uri.EscapeDataString(set)}(guid'{key.ToString("D", CultureInfo.InvariantCulture)}')?$select={Uri.EscapeDataString(projection)}&$format=json", ct);

    private Task<MemoryStream> GetJsonAsync(string relative, CancellationToken ct) =>
        GetAsync(new Uri(source.Root, relative), "application/json", MaxJsonBytes, ct);

    private async Task<MemoryStream> GetAsync(Uri uri, string mediaType, int maxBytes, CancellationToken ct)
    {
        const int maxRetries = 2;
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
            request.Headers.Authorization = source.Authorization;
            request.Headers.TryAddWithoutValidation("MaxDataServiceVersion", "3.0");
            var failure = "source-unavailable";
            var pause = TimeSpan.FromMilliseconds(250 * (attempt + 1));
            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    if (!string.Equals(response.Content.Headers.ContentType?.MediaType, mediaType, StringComparison.OrdinalIgnoreCase))
                        throw new OnecODataException(mediaType == "application/xml" ? "incompatible-metadata" : "invalid-selection");
                    return await ReadLimitedAsync(response.Content, maxBytes, timeout.Token);
                }

                switch (response.StatusCode)
                {
                    case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                        throw new OnecODataException("source-access-denied");
                    case HttpStatusCode.NotFound:
                        throw new OnecODataException("source-resource-missing");
                    case HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or
                         HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout:
                        failure = "temporary-source-failure";
                        var delay = RetryAfter(response.Headers.RetryAfter);
                        if (delay > pause)
                            pause = delay;
                        break;
                    default:
                        throw new OnecODataException("unexpected-source-response");
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                failure = "source-timeout";
            }
            catch (HttpRequestException)
            {
                // Transport diagnostics may contain a remote address or arbitrary text.
            }
            catch (IOException)
            {
                // A response can be interrupted while reading its body.
            }

            ct.ThrowIfCancellationRequested();
            if (attempt == maxRetries)
                throw new OnecODataException(failure);

            await Task.Delay(pause, ct);
        }
    }

    private static TimeSpan RetryAfter(RetryConditionHeaderValue? header)
    {
        var delay = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow);
        // Longer delays would consume the budget for the entire snapshot.
        return delay > TimeSpan.FromMinutes(10) ? TimeSpan.FromMinutes(10) : delay ?? TimeSpan.Zero;
    }

    private static async Task<MemoryStream> ReadLimitedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
            throw new OnecODataException("source-response-limit");

        using var buffer = MemoryPool<byte>.Shared.Rent(32 * 1024);
        await using var body = await content.ReadAsStreamAsync(ct);
        var result = new MemoryStream();
        try
        {
            int read;
            while ((read = await body.ReadAsync(buffer.Memory, ct)) != 0)
            {
                if (result.Length + read > maxBytes)
                    throw new OnecODataException("source-response-limit");

                result.Write(buffer.Memory.Span[..read]);
            }

            result.Position = 0;
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
