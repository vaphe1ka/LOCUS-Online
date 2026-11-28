using Microsoft.AspNetCore.Http.Features;

namespace Locus.Server;

// Shared bounded transport for map and replay ingress. Callers reserve
// quota before StoreAsync, and own durable lifecycle finalization.
internal static class BinaryIngress
{
    internal static int SetBodyLimit(HttpContext http, long maximum, string contentType, out long length)
    {
        length = 0;
        var request = http.Request;
        if (!string.Equals(request.ContentType, contentType, StringComparison.OrdinalIgnoreCase) ||
            request.Headers.ContainsKey("Content-Encoding")) return 415;
        if (request.ContentLength is not long size || request.Headers.ContainsKey("Transfer-Encoding"))
            return 411;
        if (size < 1) return 400;
        if (size > maximum) return 413;
        var limit = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is null || limit.IsReadOnly) return 503;
        limit.MaxRequestBodySize = size;
        length = size;
        return 0;
    }

    internal static int ReadReference(HttpContext http, long maximum, out BlobReference? blob)
    {
        blob = null;
        var error = SetBodyLimit(http, maximum, "application/octet-stream", out var length);
        if (error != 0) return error;
        if (!http.Request.Headers.TryGetValue("X-Content-SHA256", out var hashes) || hashes.Count != 1 ||
            hashes[0] is not string hash) return 400;
        try { blob = BlobReference.FromDigest(new(length, hash)); }
        catch (ArgumentException) { return 400; }
        return 0;
    }

    internal static async Task<int> StoreAsync(IBlobStore store, Stream body, BlobReference blob, CancellationToken ct)
    {
        try { await store.PutAsync(body, new(blob.Bytes, blob.Sha256), ct); return 0; }
        catch (BlobContentMismatchException) { return 400; }
        catch (BadHttpRequestException error) { return error.StatusCode; }
        catch (OperationCanceledException) { return 408; }
        catch (IOException) { return 503; }
        catch (UnauthorizedAccessException) { return 503; }
    }
}
