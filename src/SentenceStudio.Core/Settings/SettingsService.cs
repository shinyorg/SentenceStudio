using Shiny;
using Shiny.DocumentDb;

namespace SentenceStudio.Settings;

public interface ISettingsService
{
    /// <summary>The current settings: loaded once at startup, never null after <see cref="Load"/>.</summary>
    AppSettings Current { get; }
    /// <summary>Loads the stored settings the first time; later calls return the same task.</summary>
    Task EnsureLoaded();
    Task Load(CancellationToken ct = default);
    Task Save(AppSettings settings, CancellationToken ct = default);
    event EventHandler<AppSettings>? Changed;
}

[Singleton(Type = typeof(ISettingsService))]

public class SettingsService(IDocumentStore store) : ISettingsService
{
    public AppSettings Current { get; private set; } = new();
    public event EventHandler<AppSettings>? Changed;
    Task? loading;

    public Task EnsureLoaded() => this.loading ??= this.Load();

    public async Task Load(CancellationToken ct = default)
    {
        var stored = await store.Get<AppSettings>(AppSettings.DocumentId, cancellationToken: ct);
        this.Current = stored ?? new AppSettings();
        this.Changed?.Invoke(this, this.Current);
    }

    public async Task Save(AppSettings settings, CancellationToken ct = default)
    {
        settings.Id = AppSettings.DocumentId;
        await store.Upsert(settings, cancellationToken: ct);
        this.Current = settings;
        this.Changed?.Invoke(this, settings);
    }
}
