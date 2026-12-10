using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NexusSSH.Core.Services;

/// <summary>Eine Version, die neuer ist als die laufende. <see cref="Url"/> führt zur Release-Seite.</summary>
public sealed record UpdateInfo(string Version, string Name, string Url)
{
    /// <summary>Das Tag des Releases, wie GitHub es nennt (<c>v0.7.0</c>) – Teil der Adresse seiner Dateien.</summary>
    public string Tag { get; init; } = string.Empty;

    /// <summary>Die Dateien des Releases, soweit GitHub Größe und SHA-256 nennt (<see cref="UpdateSetup.Choose"/> wählt).</summary>
    public IReadOnlyList<UpdateAsset> Assets { get; init; } = [];
}

/// <summary>Eine Datei eines Releases: Name, Größe, SHA-256 (Hex, klein) und Adresse – alles aus der Antwort von GitHub.</summary>
public sealed record UpdateAsset(string Name, long Size, string Sha256, Uri Url);

/// <summary>
/// Sucht an einer Release-Quelle nach einer neueren Version. Wirft nie: Offline, Zeitüberschreitung oder eine
/// unlesbare Antwort bedeuten „kein Update" – eine Update-Prüfung darf die App nicht stören.
/// </summary>
public interface IUpdateService
{
    Task<UpdateInfo?> CheckAsync(Version current, CancellationToken cancellationToken = default);
}

/// <summary>
/// Liest das neueste Release eines öffentlichen GitHub-Repos (ohne Anmeldung). Schickt nur eine GET-Anfrage an
/// <c>api.github.com</c> – kein Konto, keine Daten des Benutzers.
/// </summary>
public sealed class GitHubUpdateService(HttpClient http, string repository) : IUpdateService
{
    public async Task<UpdateInfo?> CheckAsync(Version current, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/latest");
            // GitHub verlangt einen User-Agent; sonst 403.
            request.Headers.UserAgent.ParseAdd("NexusSSH-UpdateCheck");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return UpdateCheck.Parse(json, current);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>Der reine Teil: aus der Release-Antwort von GitHub ein <see cref="UpdateInfo"/> machen, wenn sie neuer ist.</summary>
public static class UpdateCheck
{
    /// <summary>Öffentliches GitHub-Repo, dessen Releases die App auf eine neuere Version prüft. Einzige Stelle zum Ändern.</summary>
    public const string Repository = "Ariazonaa/NexusSSH";
    /// <summary>
    /// <c>null</c>, wenn das JSON unlesbar ist, es ein Entwurf oder eine Vorabversion ist, oder die Version nicht
    /// neuer als <paramref name="current"/> ist.
    /// </summary>
    public static UpdateInfo? Parse(string json, Version current)
    {
        GitHubRelease? release;
        try
        {
            release = JsonSerializer.Deserialize(json, UpdateJsonContext.Default.GitHubRelease);
        }
        // Auch ArgumentException: Die wirft der JSON-Leser bei einem halben UTF-16-Zeichen im Text (gefunden von den
        // Zufallstests) – für den Aufrufer ist das dieselbe unlesbare Eingabe.
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            return null;
        }

        if (release is null || release.Draft || release.Prerelease || string.IsNullOrWhiteSpace(release.TagName))
        {
            return null;
        }

        if (ParseVersion(release.TagName) is not { } latest || latest <= Normalize(current))
        {
            return null;
        }

        var name = string.IsNullOrWhiteSpace(release.Name) ? release.TagName : release.Name;
        return new UpdateInfo(latest.ToString(3), name, release.HtmlUrl ?? string.Empty)
        {
            Tag = release.TagName,
            Assets = [.. (release.Assets ?? []).Select(Asset).OfType<UpdateAsset>()],
        };
    }

    // Eine Datei nur mit Name, Größe, SHA-256 und einer absoluten Adresse; ob sie taugt, entscheidet UpdateSetup.
    private static UpdateAsset? Asset(GitHubAsset? asset)
    {
        const string Prefix = "sha256:";
        if (asset is not { Name: { Length: > 0 } name, Size: > 0, Digest: { } digest, DownloadUrl: { } address }
            || !digest.StartsWith(Prefix, StringComparison.Ordinal)
            || !Uri.TryCreate(address, UriKind.Absolute, out var url))
        {
            return null;
        }

        var sha = digest[Prefix.Length..];
        return sha.Length == 64 && sha.All(char.IsAsciiHexDigitLower) ? new UpdateAsset(name, asset.Size, sha, url) : null;
    }

    /// <summary>
    /// Die Seite des Releases, die der Hinweis öffnet. Die Adresse stand in einer Antwort aus dem Netz: nur eine Seite unter den Releases
    /// von <paramref name="repository"/> bei GitHub, über https am gewöhnlichen Port, ohne Anmeldedaten darin; sonst <c>null</c>.
    /// </summary>
    public static Uri? ReleasePage(UpdateInfo? update, string repository)
        => update?.Url is { Length: > 0 } url
            && Uri.TryCreate(url, UriKind.Absolute, out var page)
            && page is { Scheme: "https", Host: "github.com", IsDefaultPort: true, UserInfo.Length: 0 }
            && page.AbsolutePath.StartsWith($"/{repository}/releases/", StringComparison.Ordinal)
                ? page
                : null;

    /// <summary>Liest die Version aus einem Tag wie <c>v0.21.0</c> oder <c>0.21</c>; <c>null</c> ohne <c>X.Y</c> davor.</summary>
    public static Version? ParseVersion(string tag)
    {
        var span = tag.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V'))
        {
            span = span[1..];
        }

        // Nur die führende Zahl (major.minor[.patch]); alles ab einem Vorab-Zusatz (-rc1) oder Metadaten (+abc) weg.
        var end = 0;
        while (end < span.Length && (char.IsAsciiDigit(span[end]) || span[end] == '.'))
        {
            end++;
        }

        return Version.TryParse(span[..end], out var version) ? Normalize(version) : null;
    }

    // Auf drei Stellen bringen, damit der Vergleich nicht an einer gesetzten/nicht gesetzten Revision hängt.
    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), 0);
}

/// <summary>
/// Meldet ein Update von <paramref name="inner"/> nur, wenn <paramref name="hasPackage"/> am Release etwas für diese Fassung
/// findet – ein Release ohne ihr Paket ist für sie kein Update (der Hinweis führte sonst zu einer Seite ohne Datei für sie).
/// </summary>
public sealed class PackagedUpdateService(IUpdateService inner, Func<UpdateInfo, bool> hasPackage) : IUpdateService
{
    public async Task<UpdateInfo?> CheckAsync(Version current, CancellationToken cancellationToken = default)
        => await inner.CheckAsync(current, cancellationToken).ConfigureAwait(false) is { } update && hasPackage(update) ? update : null;
}

/// <summary>
/// Die Archiv-, DEB- und RPM-Pakete aus <c>tools/package-linux.sh</c> für die jeweilige Architektur, mit Adresse
/// unter <c>github.com/&lt;Repo&gt;/releases/download/&lt;Tag&gt;/</c>. Die Linux-Fassung
/// installiert sich nicht selbst: Ihr Hinweis führt zur Seite des Releases, und das nur, wenn dort ein Paket für sie liegt. Das Setup
/// für Windows (<see cref="UpdateSetup.Choose"/>) ist keins davon, und keins davon ist ein Setup.
/// </summary>
public static class LinuxPackages
{
    public static IReadOnlyList<UpdateAsset> In(UpdateInfo update, string repository, Architecture architecture)
    {
        (string Tar, string Deb, string Rpm)? names = architecture switch
        {
            Architecture.X64 => ("x64", "amd64", "x86_64"),
            Architecture.Arm64 => ("arm64", "arm64", "aarch64"),
            _ => null,
        };
        if (names is not { } arch || repository.Length == 0 || update.Tag.Length == 0 || update.Version.Length == 0)
        {
            return [];
        }

        var tarball = $"NexusSSH-{update.Version}-linux-{arch.Tar}.tar.gz";
        var deb = $"nexusssh_{update.Version}_{arch.Deb}.deb";
        var rpm = $"nexusssh-{update.Version}-1.{arch.Rpm}.rpm";
        var prefix = $"https://github.com/{repository}/releases/download/{Uri.EscapeDataString(update.Tag)}/";
        return
        [
            .. update.Assets.Where(asset =>
                (asset.Name == tarball || asset.Name == deb || asset.Name == rpm)
                && asset.Url.AbsoluteUri == prefix + asset.Name
                && asset.Size is > 0 and <= UpdateSetup.MaxSize),
        ];
    }
}

/// <summary>Die Felder von <c>releases/latest</c>, die wir brauchen.</summary>
internal sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubAsset?>? Assets { get; set; }
}

/// <summary>Eine Datei eines Releases: was GitHub zum Herunterladen und Prüfen nennt.</summary>
internal sealed class GitHubAsset
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("digest")]
    public string? Digest { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? DownloadUrl { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(GitHubRelease))]
internal sealed partial class UpdateJsonContext : JsonSerializerContext;
