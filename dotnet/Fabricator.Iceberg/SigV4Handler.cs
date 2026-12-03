// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Fabricator.Iceberg;

/// <summary>
/// Signs every request with AWS Signature Version 4, which engineered-wood's REST client does not do (it refuses
/// <c>rest.auth.type=sigv4</c>) and which S3-Tables-style catalogs require (RustFS's, AWS S3 Tables, Glue). It sits
/// in <c>RestCatalogOptions.HttpMessageHandler</c>; the keys come from the s3 secret the ATTACH names, the region and
/// the signing name from the ATTACH options (<c>sigv4_region</c>, <c>sigv4_service</c>), as DuckDB's iceberg
/// extension names them.
/// </summary>
internal sealed class SigV4Handler : DelegatingHandler
{
    private readonly string _accessKey;
    private readonly string _secretKey;
    private readonly string? _sessionToken;
    private readonly string _region;
    private readonly string _service;

    public SigV4Handler(HttpMessageHandler inner, string accessKey, string secretKey, string? sessionToken,
                        string region, string service)
        : base(inner)
    {
        _accessKey = accessKey;
        _secretKey = secretKey;
        _sessionToken = sessionToken;
        _region = region;
        _service = service;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
                                                                 CancellationToken cancellationToken)
    {
        byte[] body = Array.Empty<byte>();
        if (request.Content is not null)
        {
            // Buffer the body (it is hashed), and hand the server the same bytes.
            body = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var copy = new ByteArrayContent(body);
            foreach (var header in request.Content.Headers)
            {
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            request.Content = copy;
        }
        Sign(request, body, DateTime.UtcNow);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    internal void Sign(HttpRequestMessage request, byte[] body, DateTime now)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("ewiceberg: a request without a URI");
        string amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string day = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string payloadHash = Hex(SHA256.HashData(body));
        string host = uri.IsDefaultPort ? uri.Host : uri.Host + ":" + uri.Port.ToString(CultureInfo.InvariantCulture);

        request.Headers.Remove("x-amz-date");
        request.Headers.Remove("x-amz-content-sha256");
        request.Headers.Remove("x-amz-security-token");
        request.Headers.Remove("Authorization");
        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);

        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = host,
            ["x-amz-content-sha256"] = payloadHash,
            ["x-amz-date"] = amzDate,
        };
        if (!string.IsNullOrEmpty(_sessionToken))
        {
            request.Headers.TryAddWithoutValidation("x-amz-security-token", _sessionToken);
            headers["x-amz-security-token"] = _sessionToken!;
        }
        string signedHeaders = string.Join(";", headers.Keys);
        string canonicalHeaders = string.Concat(headers.Select(h => h.Key + ":" + h.Value.Trim() + "\n"));
        string canonicalRequest = string.Join("\n",
            request.Method.Method.ToUpperInvariant(),
            CanonicalPath(uri),
            CanonicalQuery(uri),
            canonicalHeaders,
            signedHeaders,
            payloadHash);

        string scope = $"{day}/{_region}/{_service}/aws4_request";
        string stringToSign = string.Join("\n",
            "AWS4-HMAC-SHA256", amzDate, scope, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))));
        byte[] key = Hmac(Encoding.UTF8.GetBytes("AWS4" + _secretKey), day);
        key = Hmac(key, _region);
        key = Hmac(key, _service);
        key = Hmac(key, "aws4_request");
        string signature = Hex(Hmac(key, stringToSign));
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={_accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
    }

    // The path as sent, each segment encoded once (S3's rule: no double encoding).
    private static string CanonicalPath(Uri uri)
    {
        string path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(path))
        {
            return "/";
        }
        return string.Join("/", path.Split('/').Select(s => Encode(Uri.UnescapeDataString(s))));
    }

    private static string CanonicalQuery(Uri uri)
    {
        string query = uri.Query.TrimStart('?');
        if (query.Length == 0)
        {
            return string.Empty;
        }
        var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p =>
            {
                int eq = p.IndexOf('=');
                string k = eq < 0 ? p : p.Substring(0, eq);
                string v = eq < 0 ? string.Empty : p.Substring(eq + 1);
                return (Key: Encode(Uri.UnescapeDataString(k.Replace('+', ' '))),
                        Value: Encode(Uri.UnescapeDataString(v.Replace('+', ' '))));
            })
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .ThenBy(p => p.Value, StringComparer.Ordinal);
        return string.Join("&", pairs.Select(p => p.Key + "=" + p.Value));
    }

    // RFC 3986 unreserved characters stay, everything else is %XX (upper case), as SigV4 requires.
    private static string Encode(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (byte b in Encoding.UTF8.GetBytes(s))
        {
            char c = (char)b;
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                || c == '-' || c == '_' || c == '.' || c == '~')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }
        return sb.ToString();
    }

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
