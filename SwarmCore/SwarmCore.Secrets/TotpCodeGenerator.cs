using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace SwarmCore.Secrets;

public enum TotpHashAlgorithm
{
    Sha1 = 0,
    Sha256 = 1,
    Sha512 = 2,
}

/// <summary>Parsed TOTP parameters. Never returns secret bytes in <see cref="ToString"/>.</summary>
public sealed record TotpParameters(
    byte[] Secret,
    TotpHashAlgorithm Algorithm = TotpHashAlgorithm.Sha1,
    int Digits = 6,
    int PeriodSeconds = 30,
    string? Issuer = null,
    string? AccountName = null)
{
    public override string ToString() => $"TotpParameters({Algorithm}, {Digits} digits, {PeriodSeconds}s, redacted)";
}

/// <summary>Generated one-time TOTP code. Never exposes the code in <see cref="ToString"/>.</summary>
public sealed record TotpCode(string Code, long TimeStep, DateTimeOffset ExpiresAtUtc)
{
    public override string ToString() => "[TotpCode redacted]";
}

public interface ITotpCodeGenerator
{
    TotpCode GenerateCode(TotpParameters parameters, DateTimeOffset? utcNow = null);
    bool TryGenerateFromUriOrSeed(string secretOrUri, out TotpCode? code, DateTimeOffset? utcNow = null);
}

/// <summary>Parses standard <c>otpauth://totp/...</c> URIs and raw Base32 seeds.</summary>
public static class TotpUriParser
{
    public static bool TryParse(string? input, out TotpParameters? parameters)
    {
        parameters = null;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var trimmed = input.Trim();

        if (trimmed.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
            if (!string.Equals(uri.Host, "totp", StringComparison.OrdinalIgnoreCase)) return false;

            var label = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
            string? labelIssuer = null;
            string? account = null;
            if (!string.IsNullOrEmpty(label))
            {
                var colon = label.IndexOf(':');
                if (colon > 0)
                {
                    labelIssuer = label[..colon].Trim();
                    account = label[(colon + 1)..].Trim();
                }
                else
                {
                    account = label.Trim();
                }
            }

            var query = ParseQuery(uri.Query);
            if (!query.TryGetValue("secret", out var secretText) || !TryDecodeBase32(secretText, out var secretBytes))
                return false;

            var algorithm = TotpHashAlgorithm.Sha1;
            if (query.TryGetValue("algorithm", out var algText) && !string.IsNullOrWhiteSpace(algText))
            {
                switch (algText.Trim().ToUpperInvariant())
                {
                    case "SHA1": algorithm = TotpHashAlgorithm.Sha1; break;
                    case "SHA256": algorithm = TotpHashAlgorithm.Sha256; break;
                    case "SHA512": algorithm = TotpHashAlgorithm.Sha512; break;
                    default: return false;
                }
            }

            var digits = 6;
            if (query.TryGetValue("digits", out var digitsText) && !string.IsNullOrWhiteSpace(digitsText))
            {
                if (!int.TryParse(digitsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out digits)
                    || digits is < 6 or > 8)
                    return false;
            }

            var period = 30;
            if (query.TryGetValue("period", out var periodText) && !string.IsNullOrWhiteSpace(periodText))
            {
                if (!int.TryParse(periodText, NumberStyles.Integer, CultureInfo.InvariantCulture, out period)
                    || period is < 10 or > 300)
                    return false;
            }

            var issuer = query.TryGetValue("issuer", out var qIssuer) && !string.IsNullOrWhiteSpace(qIssuer)
                ? qIssuer.Trim()
                : labelIssuer;

            parameters = new TotpParameters(secretBytes, algorithm, digits, period, issuer, account);
            return true;
        }

        if (TryDecodeBase32(trimmed, out var rawBytes))
        {
            parameters = new TotpParameters(rawBytes);
            return true;
        }

        return false;
    }

    internal static bool TryDecodeBase32(string? base32, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(base32)) return false;

        var cleaned = new List<char>(base32.Length);
        foreach (var ch in base32)
        {
            if (char.IsWhiteSpace(ch) || ch is '-' or '=') continue;
            cleaned.Add(char.ToUpperInvariant(ch));
        }
        if (cleaned.Count < 8) return false;

        var buffer = 0;
        var bitsLeft = 0;
        var output = new List<byte>((cleaned.Count * 5) / 8);

        foreach (var ch in cleaned)
        {
            var val = ch switch
            {
                >= 'A' and <= 'Z' => ch - 'A',
                >= '2' and <= '7' => 26 + (ch - '2'),
                _ => -1,
            };
            if (val < 0) return false;

            buffer = (buffer << 5) | val;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                output.Add((byte)((buffer >> bitsLeft) & 0xFF));
            }
        }

        if (output.Count == 0) return false;
        bytes = output.ToArray();
        return true;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return dict;
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            var key = Uri.UnescapeDataString(pair[0]).Trim();
            var value = pair.Length > 1 ? Uri.UnescapeDataString(pair[1]).Trim() : "";
            if (key.Length > 0) dict[key] = value;
        }
        return dict;
    }
}

/// <summary>Host-only RFC 6238 TOTP generator.</summary>
public sealed class Rfc6238TotpCodeGenerator : ITotpCodeGenerator
{
    public TotpCode GenerateCode(TotpParameters parameters, DateTimeOffset? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (parameters.Secret is null || parameters.Secret.Length == 0)
            throw new ArgumentException("TOTP secret bytes are required.", nameof(parameters));
        if (parameters.Digits is < 6 or > 8)
            throw new ArgumentOutOfRangeException(nameof(parameters), "TOTP digits must be between 6 and 8.");
        if (parameters.PeriodSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(parameters), "TOTP period must be positive.");

        var now = (utcNow ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var unixSeconds = now.ToUnixTimeSeconds();
        var timeStep = unixSeconds >= 0
            ? unixSeconds / parameters.PeriodSeconds
            : (unixSeconds - parameters.PeriodSeconds + 1) / parameters.PeriodSeconds;

        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, timeStep);

        byte[] hash = parameters.Algorithm switch
        {
            TotpHashAlgorithm.Sha1 => HMACSHA1.HashData(parameters.Secret, counter),
            TotpHashAlgorithm.Sha256 => HMACSHA256.HashData(parameters.Secret, counter),
            TotpHashAlgorithm.Sha512 => HMACSHA512.HashData(parameters.Secret, counter),
            _ => throw new ArgumentOutOfRangeException(nameof(parameters), "Unsupported TOTP algorithm."),
        };

        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24)
            | ((hash[offset + 1] & 0xFF) << 16)
            | ((hash[offset + 2] & 0xFF) << 8)
            | (hash[offset + 3] & 0xFF);

        var modulo = 1L;
        for (var i = 0; i < parameters.Digits; i++) modulo *= 10L;

        var otp = (binary % modulo).ToString(CultureInfo.InvariantCulture).PadLeft(parameters.Digits, '0');
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds((timeStep + 1) * parameters.PeriodSeconds);
        return new TotpCode(otp, timeStep, expiresAt);
    }

    public bool TryGenerateFromUriOrSeed(string secretOrUri, out TotpCode? code, DateTimeOffset? utcNow = null)
    {
        code = null;
        if (!TotpUriParser.TryParse(secretOrUri, out var parameters) || parameters is null)
            return false;
        code = GenerateCode(parameters, utcNow);
        return true;
    }
}
