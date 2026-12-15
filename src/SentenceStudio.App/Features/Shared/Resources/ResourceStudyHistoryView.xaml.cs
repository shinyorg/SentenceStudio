using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Progress;

namespace SentenceStudio.Features.Shared.Resources;

/// <summary>
/// The original's Components/ResourceStudyHistory (issue #219): a resource's study history for the active learner -
/// how much and how recently (sessions, minutes by activity, the last session), then how well (the word-status
/// spread). The wording comes from the shared <see cref="ResourceStudyText"/>.
/// <c>&lt;res:ResourceStudyHistoryView ResourceId="{Binding ResourceId}" /&gt;</c>
/// </summary>
public partial class ResourceStudyHistoryView : ContentView
{
    public static readonly BindableProperty ResourceIdProperty = BindableProperty.Create(
        nameof(ResourceId), typeof(string), typeof(ResourceStudyHistoryView), null,
        propertyChanged: (b, _, _) => ((ResourceStudyHistoryView)b).state.Load()
    );

    public string? ResourceId
    {
        get => (string?)this.GetValue(ResourceIdProperty);
        set => this.SetValue(ResourceIdProperty, value);
    }

    readonly ResourceStudyHistoryState state;

    public ResourceStudyHistoryView()
    {
        this.state = new ResourceStudyHistoryState(this);
        this.InitializeComponent();
        this.Root.BindingContext = this.state;
    }

    internal IServiceProvider? Services => this.Handler?.MauiContext?.Services;

    protected override void OnHandlerChanged()
    {
        base.OnHandlerChanged();
        if (this.Handler is null)
            this.state.Cancel();
        else
            this.state.Load();
    }
}

/// <summary>What <see cref="ResourceStudyHistoryView"/> shows. State is Loading, Failed, Content or None.</summary>
public partial class ResourceStudyHistoryState(ResourceStudyHistoryView view) : ObservableObject
{
    static string T(string key) => LocalizationManager.Instance[key];

    [ObservableProperty] public partial string State { get; set; } = "None";
    [ObservableProperty] public partial string StudyTitle { get; set; } = LocalizationManager.Strings.ResourceEdit_StudyHistory;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasStudyEmpty))] public partial string? StudyEmpty { get; set; }
    [ObservableProperty] public partial string MasteryTitle { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMasteryEmpty))] public partial string? MasteryEmpty { get; set; }
    public bool HasStudyEmpty => this.StudyEmpty is not null;
    public bool HasMasteryEmpty => this.MasteryEmpty is not null;
    [ObservableProperty] public partial bool IsRetrying { get; set; }
    public ObservableCollection<ResourceStudyLine> Study { get; } = [];
    public ObservableCollection<ResourceStudyLine> Mastery { get; } = [];

    CancellationTokenSource? lifetime;
    string? loadedResourceId;
    long generation;

    public void Cancel()
    {
        this.lifetime?.Cancel();
        this.lifetime?.Dispose();
        this.lifetime = null;
        this.loadedResourceId = null;
    }

    public void Load()
    {
        var resourceId = view.ResourceId;
        var ready = view.Services is not null && !String.IsNullOrWhiteSpace(resourceId);
        if (ready && !String.Equals(this.loadedResourceId, resourceId, StringComparison.Ordinal))
        {
            this.loadedResourceId = resourceId;
            _ = this.LoadAsync();
        }
    }

    [RelayCommand]
    Task Retry() => this.LoadAsync();

    async Task LoadAsync()
    {
        var services = view.Services;
        var resourceId = view.ResourceId;
        if (services is null || String.IsNullOrWhiteSpace(resourceId))
            return;

        this.lifetime ??= new CancellationTokenSource();
        var token = this.lifetime.Token;
        var current = ++this.generation;
        this.IsRetrying = true;
        if (this.State != "Content")
            this.State = "Loading";

        try
        {
            var owner = services.GetRequiredService<IPreferencesService>().Get(UserProfileRepository.ActiveProfileIdKey, String.Empty);
            var summary = await services.GetRequiredService<ResourceStudySummaryService>().GetAsync(owner, resourceId, token);
            if (current != this.generation)
                return;

            // no owner, or a resource the owner does not hold: nothing shows (the service logs)
            if (summary is null)
            {
                this.State = "None";
                return;
            }

            var culture = CultureInfo.CurrentUICulture;
            var text = ResourceStudyText.From(summary, T, culture);
            this.StudyTitle = text.StudyTitle;
            this.StudyEmpty = text.StudyEmpty;
            this.MasteryTitle = text.MasteryTitle;
            this.MasteryEmpty = text.MasteryEmpty;
            Replace(this.Study, text.StudyEmpty is null ? text.Study : []);
            Replace(this.Mastery, text.MasteryEmpty is null ? text.Mastery : []);
            this.State = "Content";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            services.GetService<ILogger<ResourceStudyHistoryView>>()?.LogError(ex, "Resource study history failed to load for resource {ResourceId}.", resourceId);
            if (current == this.generation)
            {
                this.StudyTitle = LocalizationManager.Strings.ResourceEdit_StudyHistory;
                this.State = "Failed";
            }
        }
        finally
        {
            if (current == this.generation)
                this.IsRetrying = false;
        }
    }

    static void Replace(ObservableCollection<ResourceStudyLine> target, IEnumerable<ResourceStudyLine> lines)
    {
        target.Clear();
        foreach (var line in lines)
            target.Add(line);
    }
}
