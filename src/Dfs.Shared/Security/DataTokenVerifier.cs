using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dfs.Shared.Messages;

namespace Dfs.Shared.Security;

/// <summary>Verifies a chunk access token using the shared HMAC key.</summary>
public sealed class DataTokenVerifier
{
    private const long ClockSkewSeconds = 120;
    private readonly byte[] _key;
    private readonly TimeProvider _time;

    /// <summary>Creates a verifier with the same TOKEN_KEY used by the Metadata Server.</summary>
    public DataTokenVerifier(string tokenKey, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(tokenKey))
            throw new ArgumentException("TOKEN_KEY must not be empty.", nameof(tokenKey));
        _key = Encoding.UTF8.GetBytes(tokenKey);
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Builds the canonical delete token scope binding requestId and sorted chunkIds.</summary>
    public static string BuildDeleteScope(string requestId, IReadOnlyList<string> chunkIds)
    {
        var sorted = chunkIds.OrderBy(static id => id, StringComparer.Ordinal);
        return $"{requestId}:{string.Join(",", sorted)}";
    }

    /// <summary>Builds the canonical copy token scope binding chunkId, sourceAddress, and expectedSha256.</summary>
    public static string BuildCopyScope(string chunkId, string sourceAddress, string expectedSha256) =>
        $"{chunkId}@{sourceAddress.Trim()}#{expectedSha256.Trim().ToLowerInvariant()}";

    /// <summary>Throws TokenInvalid for a malformed or mismatched token, or TokenExpired after the allowed clock skew.</summary>
    public void Verify(string token, string chunkId, string operation)
    {
        if (operation is not ("r" or "w"))
            throw Invalid();
        VerifyInternal(token, chunkId, operation);
    }

    /// <summary>Verifies a signed DeleteChunk token ("d" operation) bound to requestId and sorted chunkIds.</summary>
    public void VerifyDelete(string? token, string requestId, IReadOnlyList<string> chunkIds)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(requestId) || chunkIds is null || chunkIds.Count == 0)
            throw Invalid();
        VerifyInternal(token, BuildDeleteScope(requestId, chunkIds), "d");
    }

    /// <summary>Verifies a signed CopyChunk token ("c" operation) bound to chunkId, sourceAddress, and expectedSha256.</summary>
    public void VerifyCopy(string? token, string chunkId, string sourceAddress, string expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(chunkId) ||
            string.IsNullOrWhiteSpace(sourceAddress) || string.IsNullOrWhiteSpace(expectedSha256))
            throw Invalid();
        VerifyInternal(token, BuildCopyScope(chunkId, sourceAddress, expectedSha256), "c");
    }

    /// <summary>Verifies a signed cluster node authentication token ("n" operation) bound to nodeId.</summary>
    public void VerifyNode(string? token, string nodeId)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(nodeId))
            throw Invalid();
        VerifyInternal(token, nodeId, "n");
    }

    /// <summary>Mints a short-lived signed cluster node authentication token ("n" operation).</summary>
    public string CreateNodeToken(string nodeId, TimeSpan? ttl = null) =>
        MintInternal(nodeId, nodeId, "n", ttl ?? TimeSpan.FromMinutes(15));

    /// <summary>Mints a short-lived signed chunk read token ("r" operation) for server-to-server repair.</summary>
    public string CreateReadToken(string userId, string chunkId, TimeSpan? ttl = null) =>
        MintInternal(userId, chunkId, "r", ttl ?? TimeSpan.FromMinutes(5));

    private string MintInternal(string userId, string scope, string operation, TimeSpan ttl)
    {
        var expiresAt = _time.GetUtcNow().Add(ttl).ToUnixTimeSeconds();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { u = userId, c = scope, op = operation, exp = expiresAt });
        var signature = HMACSHA256.HashData(_key, payload);
        return $"{EncodeBase64Url(payload)}.{EncodeBase64Url(signature)}";
    }

    private static string EncodeBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private void VerifyInternal(string token, string expectedScope, string expectedOperation)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(expectedScope) ||
            string.IsNullOrWhiteSpace(expectedOperation))
            throw Invalid();

        var parts = token.Split('.');
        if (parts.Length != 2) throw Invalid();

        try
        {
            var payload = DecodeBase64Url(parts[0]);
            var signature = DecodeBase64Url(parts[1]);
            var expected = HMACSHA256.HashData(_key, payload);
            if (signature.Length != expected.Length ||
                !CryptographicOperations.FixedTimeEquals(signature, expected))
                throw Invalid();

            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("u", out var user) || user.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(user.GetString()) ||
                !root.TryGetProperty("c", out var chunk) || chunk.ValueKind != JsonValueKind.String ||
                chunk.GetString() != expectedScope ||
                !root.TryGetProperty("op", out var op) || op.ValueKind != JsonValueKind.String ||
                op.GetString() != expectedOperation ||
                !root.TryGetProperty("exp", out var expiry) || expiry.ValueKind != JsonValueKind.Number ||
                !expiry.TryGetInt64(out var exp))
                throw Invalid();

            // Reject an out-of-range Unix timestamp before adding the permitted skew.
            _ = DateTimeOffset.FromUnixTimeSeconds(exp);
            if (_time.GetUtcNow().ToUnixTimeSeconds() > exp + ClockSkewSeconds)
                throw new DfsException(ErrorCode.TokenExpired, "Data token expired.");
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentOutOfRangeException)
        {
            throw Invalid();
        }
    }

    private static byte[] DecodeBase64Url(string value)
    {
        if (value.Length == 0 || value.Length % 4 == 1 ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw Invalid();

        var base64 = value.Replace('-', '+').Replace('_', '/');
        var bytes = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
        if (Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') != value)
            throw Invalid();
        return bytes;
    }

    private static DfsException Invalid() => new(ErrorCode.TokenInvalid, "Invalid data token.");
}
