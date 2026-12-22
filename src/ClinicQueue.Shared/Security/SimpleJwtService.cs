using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClinicQueue.Shared.Models;

namespace ClinicQueue.Shared.Security;

public record AuthTokenClaims(
    Guid UserId,
    string Email,
    string FullName,
    UserRole Role,
    int? DoctorId,
    DateTimeOffset ExpiresAt
);

public class SimpleJwtService
{
    private readonly byte[] _secretKey;
    private readonly TimeSpan _lifetime;

    public SimpleJwtService(string secret, TimeSpan? lifetime = null)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 16)
        {
            throw new ArgumentException("JWT secret must be at least 16 characters long.", nameof(secret));
        }

        _secretKey = Encoding.UTF8.GetBytes(secret);
        _lifetime = lifetime ?? TimeSpan.FromHours(12);
    }

    public (string Token, DateTimeOffset ExpiresAt) CreateToken(AppUser user)
    {
        var expiresAt = DateTimeOffset.UtcNow.Add(_lifetime);
        var header = new { alg = "HS256", typ = "JWT" };
        var payload = new
        {
            sub = user.Id.ToString(),
            email = user.Email,
            name = user.FullName,
            role = user.Role.ToString(),
            doctorId = user.DoctorId,
            exp = expiresAt.ToUnixTimeSeconds()
        };

        var headerB64 = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(header));
        var payloadB64 = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payload));
        var signingInput = $"{headerB64}.{payloadB64}";
        var signature = ComputeSignature(signingInput);

        return ($"{signingInput}.{Base64UrlEncode(signature)}", expiresAt);
    }

    public AuthTokenClaims? ValidateToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var parts = token.Split('.');
        if (parts.Length != 3) return null;

        try
        {
            var signingInput = $"{parts[0]}.{parts[1]}";
            var expectedSig = ComputeSignature(signingInput);
            var actualSig = Base64UrlDecode(parts[2]);

            if (!CryptographicOperations.FixedTimeEquals(expectedSig, actualSig))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            var root = doc.RootElement;

            var expUnix = root.GetProperty("exp").GetInt64();
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expUnix);
            if (expiresAt <= DateTimeOffset.UtcNow)
            {
                return null;
            }

            var userId = Guid.Parse(root.GetProperty("sub").GetString()!);
            var email = root.GetProperty("email").GetString()!;
            var name = root.GetProperty("name").GetString()!;
            var role = Enum.Parse<UserRole>(root.GetProperty("role").GetString()!, ignoreCase: true);
            int? doctorId = null;
            if (root.TryGetProperty("doctorId", out var docEl) && docEl.ValueKind == JsonValueKind.Number)
            {
                doctorId = docEl.GetInt32();
            }

            return new AuthTokenClaims(userId, email, name, role, doctorId, expiresAt);
        }
        catch
        {
            return null;
        }
    }

    private byte[] ComputeSignature(string input)
    {
        using var hmac = new HMACSHA256(_secretKey);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(input));
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }
}
