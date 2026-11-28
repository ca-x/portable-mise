using System.Text.Json;
using PortableMise.Models;

namespace PortableMise.Services;

public sealed record RegistryEntry(string Name, string Description, string[] Aliases)
{
    public bool Matches(string query) =>
        Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)
        || Aliases.Any(alias => alias.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        || Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Aliases.Any(alias => alias.Contains(query, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Caches `mise registry --json` on disk so completion works offline and stays cheap.</summary>
public sealed class RegistryCache(string appDirectory)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private IReadOnlyList<RegistryEntry>? cached;

    public async Task<IReadOnlyList<RegistryEntry>> GetAsync(AppSettings settings, IMiseService mise, CancellationToken cancellationToken = default)
    {
        if (cached != null) return cached;
        var path = CachePath();
        try
        {
            if (File.Exists(path) && DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(path) < Lifetime)
                return cached = Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException) { /* fall through to refresh */ }
        try
        {
            var result = await mise.RunAsync(settings, ["registry", "--json"], cancellationToken: cancellationToken).ConfigureAwait(false);
            result.EnsureSuccess();
            var entries = Parse(result.StandardOutput);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, result.StandardOutput, cancellationToken).ConfigureAwait(false);
            return cached = entries;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Completion is a convenience: degrade to no suggestions instead of surfacing errors.
            if (File.Exists(path))
            {
                try { return cached = Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)); }
                catch { return []; }
            }
            return [];
        }
    }

    internal string CachePath() =>
        Path.Combine(AppPaths.Resolve(new AppSettings(), appDirectory).CacheDirectory, "registry.json");

    internal static IReadOnlyList<RegistryEntry> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var entries = new List<RegistryEntry>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("short", out var name) || name.ValueKind != JsonValueKind.String) continue;
            string description = item.TryGetProperty("description", out var descriptionValue) && descriptionValue.ValueKind == JsonValueKind.String ? descriptionValue.GetString() ?? "" : "";
            var aliases = item.TryGetProperty("aliases", out var aliasesValue) && aliasesValue.ValueKind == JsonValueKind.Array
                ? aliasesValue.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString() ?? "").Where(a => a.Length > 0).ToArray()
                : [];
            entries.Add(new RegistryEntry(name.GetString()!, description, aliases));
        }
        return entries;
    }
}
