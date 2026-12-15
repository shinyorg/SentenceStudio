using Shiny;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Shiny.DocumentDb;
using SentenceStudio.Shared.Models.Numbers;

namespace SentenceStudio.Services.Numbers;

/// <summary>
/// Seeds the Number Drill reference data (contexts, sub-modes, counters) for a language from the embedded
/// <c>Resources/Numbers/{language}.json</c>. Idempotent: rows have fixed IDs (<see cref="NumberSyncIdentity"/>), new
/// ones are inserted and existing ones updated in one session. <see cref="NumberContentDocumentSeeder"/> runs it for
/// Korean at startup; callers may still run it on demand for another language, as the original did.
/// </summary>
[Singleton(AsSelf = true)]
public class NumberContentSeeder
{
    private readonly IDocumentStore _store;
    private readonly ILogger<NumberContentSeeder> _logger;

    public NumberContentSeeder(IDocumentStore store, ILogger<NumberContentSeeder> logger)
    {
        _store = store;
        _logger = logger;
    }

    public Task SeedAsync(string languageCode, CancellationToken ct = default)
        => SeedCoreAsync(languageCode, static () => { }, ct);

    public Task SeedAsync(string languageCode, Action assertSession, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(assertSession);
        return SeedCoreAsync(languageCode, assertSession, ct);
    }

    private async Task SeedCoreAsync(string languageCode, Action assertSession, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        assertSession();

        var jsonContent = await ReadSeedAsync(languageCode, ct);
        if (jsonContent is null)
            return;

        assertSession();
        var seedData = JsonSerializer.Deserialize(jsonContent, NumberContentSeedJsonContext.Default.NumberContentSeed);
        if (seedData is null)
        {
            _logger.LogWarning("Failed to deserialize number content seed for language {LanguageCode}", languageCode);
            return;
        }

        var contextIds = (await _store.Query<NumberContext>().ToList(ct)).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var subModeIds = (await _store.Query<NumberSubMode>().ToList(ct)).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var counterIds = (await _store.Query<NumberCounter>().Where(x => x.LanguageCode == languageCode).ToList(ct))
            .Select(x => x.Id)
            .ToHashSet(StringComparer.Ordinal);

        var contexts = seedData.Contexts.Select(dto => new NumberContext
        {
            Id = NumberSyncIdentity.ContextId(dto.Code),
            Code = dto.Code,
            DisplayName = dto.DisplayName,
            Icon = dto.Icon,
            DefaultSystem = Enum.Parse<NumberSystem>(dto.DefaultSystem),
            SortOrder = dto.SortOrder,
            IsActive = dto.IsActive
        }).ToList();
        var subModes = seedData.SubModes.Select(dto => new NumberSubMode
        {
            Id = NumberSyncIdentity.SubModeId(dto.Code),
            Code = dto.Code,
            DisplayName = dto.DisplayName,
            Phase = dto.Phase,
            IsActive = dto.IsActive
        }).ToList();
        var counters = seedData.Counters.Select(dto => new NumberCounter
        {
            Id = NumberSyncIdentity.CounterId(languageCode, dto.Counter),
            LanguageCode = languageCode,
            Counter = dto.Counter,
            Romanization = dto.Romanization,
            MeaningEn = dto.MeaningEn,
            System = Enum.Parse<NumberSystem>(dto.System),
            Notes = dto.Notes
        }).ToList();

        assertSession();
        await using var session = _store.OpenSession();
        foreach (var context in contexts)
            Queue(session, context, contextIds.Contains(context.Id));
        foreach (var subMode in subModes)
            Queue(session, subMode, subModeIds.Contains(subMode.Id));
        foreach (var counter in counters)
            Queue(session, counter, counterIds.Contains(counter.Id));
        await session.SaveChanges(ct);
        assertSession();

        _logger.LogInformation(
            "Number content seeding complete for {LanguageCode}: " +
            "Contexts ({ContextsInserted} inserted, {ContextsUpdated} updated), " +
            "SubModes ({SubModesInserted} inserted, {SubModesUpdated} updated), " +
            "Counters ({CountersInserted} inserted, {CountersUpdated} updated)",
            languageCode,
            contexts.Count(x => !contextIds.Contains(x.Id)), contexts.Count(x => contextIds.Contains(x.Id)),
            subModes.Count(x => !subModeIds.Contains(x.Id)), subModes.Count(x => subModeIds.Contains(x.Id)),
            counters.Count(x => !counterIds.Contains(x.Id)), counters.Count(x => counterIds.Contains(x.Id)));
    }

    private static void Queue<T>(IDocumentSession session, T document, bool exists) where T : class
    {
        if (exists)
            session.Update(document);
        else
            session.Add(document);
    }

    private async Task<string?> ReadSeedAsync(string languageCode, CancellationToken ct)
    {
        var assembly = typeof(NumberContentSeeder).Assembly;
        var suffix = $".Numbers.{languageCode}.json";
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        var stream = resourceName is null ? null : assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            _logger.LogWarning("Number content seed for {LanguageCode} not found (embedded resource '*{Suffix}').", languageCode, suffix);
            return null;
        }

        await using (stream)
        {
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync(ct);
        }
    }
}

/// <summary>Seeds the Korean Number Drill content once (bump <see cref="Version"/> after changing the JSON).</summary>
[Singleton(Type = typeof(IDocumentSeeder))]
public class NumberContentDocumentSeeder(NumberContentSeeder seeder) : IDocumentSeeder
{
    public string Name => "number-content-ko";
    public int Version => 1;

    public Task SeedAsync(IDocumentStore store, CancellationToken ct) => seeder.SeedAsync("ko", ct);
}

// DTOs for JSON deserialization
internal record NumberContentSeed(
    string LanguageCode,
    int Version,
    List<NumberContextDto> Contexts,
    List<NumberSubModeDto> SubModes,
    List<NumberCounterDto> Counters
);

internal record NumberContextDto(
    string Code,
    string DisplayName,
    string Icon,
    string DefaultSystem,
    int SortOrder,
    bool IsActive
);

internal record NumberSubModeDto(
    string Code,
    string DisplayName,
    int Phase,
    bool IsActive
);

internal record NumberCounterDto(
    string Counter,
    string Romanization,
    string MeaningEn,
    string System,
    string Notes
);
