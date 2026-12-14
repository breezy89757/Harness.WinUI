// Harness.WinUI — Licensed under the MIT License.

using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Harness.Core.Config;

namespace Harness.Core.Background;

/// <summary>
/// Where the background host listens and the token it asks for. The host writes it (host\endpoint.json in the data folder,
/// the token DPAPI-encrypted for this user) and the app reads it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed record HostEndpoint(string Url, string Token)
{
    public static string DefaultPath => AppPaths.Combine(Path.Combine("host", "endpoint.json"));

    /// <summary>The saved endpoint, or null when no host has ever written one (or it can't be read).</summary>
    public static HostEndpoint? Load(string? path = null)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(path ?? DefaultPath));
            if (stored is null)
                return null;
            var token = ProtectedData.Unprotect(Convert.FromBase64String(stored.ProtectedToken), null, DataProtectionScope.CurrentUser);
            return new HostEndpoint(stored.Url, Encoding.UTF8.GetString(token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or CryptographicException)
        {
            return null;
        }
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var token = ProtectedData.Protect(Encoding.UTF8.GetBytes(Token), null, DataProtectionScope.CurrentUser);
        File.WriteAllText(path, JsonSerializer.Serialize(new Stored(Url, Convert.ToBase64String(token))));
    }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private sealed record Stored(string Url, string ProtectedToken);
}
