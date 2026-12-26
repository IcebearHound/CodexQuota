using System.Text.Json;

namespace Quota.Core;

internal static class CodexIdentity
{
    internal static string? UserName(JsonElement data) =>
        Label(data.Str("username")) ?? Label(data.Str("userName")) ?? Label(data.Str("preferred_username"))
        ?? Label(data.Str("name")) ?? Label(data.Str("displayName")) ?? Label(data.Str("display_name"));

    internal static string? Label(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        // Keep the @ so privacy mode can recognize emails even after the 40-character name limit.
        var separator = value.IndexOf('@');
        if (separator > 0 && value.Length > 40)
            value = System.Globalization.StringInfo.GetNextTextElement(value) + "…" + value[separator..];
        return AccountStore.TryCleanName(value);
    }

    internal static (string Name, string? Email) LoginDetails(JsonElement account, string profile)
    {
        var email = Email(account);
        var name = UserName(account);
        // Codex may return only an email over RPC. Use the same login's ID token for display only.
        if ((name is null || email is null) && ProfileClaims(profile) is { } claims)
        {
            var tokenEmail = Email(claims);
            if (email is null || string.Equals(email, tokenEmail, StringComparison.OrdinalIgnoreCase))
            {
                name ??= UserName(claims);
                email ??= tokenEmail;
            }
        }
        return (name ?? Label(email) ?? "ChatGPT", email);
    }

    private static string? Email(JsonElement data) => data.Str("email")?.Trim() is { Length: > 0 } email ? email : null;

    private static JsonElement? ProfileClaims(string profile)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(profile, "auth.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 16_000_000) return null;
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("tokens", out var tokens)
                ? DecodeClaims(tokens.Str("id_token")) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static JsonElement? DecodeClaims(string? token)
    {
        if (token is null) return null;
        var segments = token.Split('.');
        if (segments.Length != 3 || segments[1].Length > 100_000) return null;
        try
        {
            var payload = segments[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (Exception error) when (error is FormatException or JsonException) { return null; }
    }
}
