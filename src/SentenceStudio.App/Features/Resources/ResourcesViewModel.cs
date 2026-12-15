using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Common;
using SentenceStudio.Fonts;
using SentenceStudio.Features.Shared.Resources;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Resources;

/// <summary>One row/card of the resource list.</summary>
public sealed class ResourceListItem(LearningResource resource)
{
    public LearningResource Resource { get; } = resource;
    public string Id => this.Resource.Id;
    public string Title => this.Resource.Title ?? "";
    public string Subtitle => $"{this.Resource.MediaType} • {this.Resource.Language}";
    public string Created => this.Resource.CreatedAt.ToLocalTime().ToString("d");
    public string Icon => MediaTypeIcon(this.Resource.MediaType);

    public static string MediaTypeIcon(string? mediaType) => mediaType switch
    {
        "Video" => MaterialSymbolsFont.Videocam,
        "Podcast" => MaterialSymbolsFont.Mic,
        "Image" => MaterialSymbolsFont.Image,
        "Vocabulary List" => MaterialSymbolsFont.Style,
        "Article" => MaterialSymbolsFont.Article,
        _ => MaterialSymbolsFont.Folder
    };
}

/// <summary>A filter choice; <see cref="Value"/> "All" means no filter.</summary>
public sealed record FilterOption(string Value, string Name)
{
    public override string ToString() => this.Name;
}

/// <summary>The original Resources page: search, filter and list the learner's resources (grid or list).</summary>
[ShellMap<ResourcesPage>("Resources")]
public partial class ResourcesViewModel(
    LearningResourceRepository resourceRepo,
    UserProfileRepository profileRepo,
    ISharedIngestProcessor sharedIngest,
    IPreferencesService preferences,
    INavigator navigator,
    IToaster toaster,
    ILogger<ResourcesViewModel> logger
) : ObservableObject, IPageLifecycleAware, IDisposable
{
    const string ViewModeKey = "resources-view-mode";

    public IReadOnlyList<FilterOption> MediaTypes { get; } =
        [new("All", LocalizationManager.Strings.Resources_AllTypes), .. Constants.MediaTypes.Select(x => new FilterOption(x, x))];
    public IReadOnlyList<FilterOption> Languages { get; } =
        [new("All", LocalizationManager.Strings.Resources_AllLanguages), .. Constants.Languages.Select(x => new FilterOption(x, x))];

    public ObservableCollection<ResourceListItem> Items { get; } = [];

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string CountText { get; set; } = "";
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial bool IsCreatingStarter { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGrid), nameof(IsList))]
    public partial int ViewModeIndex { get; set; }

    [ObservableProperty] public partial FilterOption? SelectedType { get; set; }
    [ObservableProperty] public partial FilterOption? SelectedLanguage { get; set; }

    public bool IsGrid => this.ViewModeIndex == 0;
    public bool IsList => this.ViewModeIndex == 1;

    bool loaded;
    CancellationTokenSource? searchDelay;

    public async void OnAppearing()
    {
        if (!this.loaded)
        {
            this.ViewModeIndex = preferences.Get(ViewModeKey, "grid") == "list" ? 1 : 0;
            this.SelectedType = this.MediaTypes[0];
            this.SelectedLanguage = this.Languages[0];
            this.loaded = true;
        }

        // shared content waiting in the share-sheet inbox lands in the Shared Inbox resource
        _ = this.DrainSharedIngest();
        await this.Filter();
    }

    public void OnDisappearing() { }

    public void Dispose()
    {
        this.searchDelay?.Cancel();
        this.searchDelay?.Dispose();
    }

    async Task DrainSharedIngest()
    {
        try
        {
            var result = await sharedIngest.DrainAsync();
            if (result.ResourceId is not null)
                await this.Filter();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Shared ingest drain failed");
        }
    }

    partial void OnViewModeIndexChanged(int value)
    {
        if (this.loaded)
            preferences.Set(ViewModeKey, value == 1 ? "list" : "grid");
    }

    partial void OnSelectedTypeChanged(FilterOption? value)
    {
        if (this.loaded)
            _ = this.Filter();
    }

    partial void OnSelectedLanguageChanged(FilterOption? value)
    {
        if (this.loaded)
            _ = this.Filter();
    }

    // the original searched when the box lost focus; here a short pause in typing does it
    partial void OnSearchTextChanged(string value)
    {
        this.searchDelay?.Cancel();
        if (!this.loaded)
            return;

        var cts = new CancellationTokenSource();
        this.searchDelay = cts;
        _ = Task.Delay(350, cts.Token).ContinueWith(
            t => MainThread.BeginInvokeOnMainThread(() => _ = this.Filter()),
            cts.Token,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default
        );
    }

    [RelayCommand]
    Task Search() => this.Filter();

    async Task Filter()
    {
        if (String.IsNullOrWhiteSpace(this.SearchText))
            await this.LoadResources();
        else
            await this.SearchResources();
    }

    string TypeFilter => this.SelectedType?.Value ?? "All";
    string LanguageFilter => this.SelectedLanguage?.Value ?? "All";

    async Task LoadResources()
    {
        if (this.Items.Count == 0)
            this.State = "Loading";
        try
        {
            var languages = this.LanguageFilter == "All" ? new List<string>() : [this.LanguageFilter];
            var resources = await resourceRepo.GetAllResourcesLightweightAsync(this.TypeFilter, languages);
            logger.LogInformation("LoadResources: {Count} resources", resources.Count);
            this.Show(resources);
        }
        catch (Exception ex)
        {
            this.Show([]);
            await toaster.DangerAsync(LocalizationManager.Strings.Resources_LoadFailedFormat(ex.Message));
        }
    }

    async Task SearchResources()
    {
        try
        {
            var results = await resourceRepo.SearchResourcesAsync(this.SearchText);
            var type = this.TypeFilter;
            var language = this.LanguageFilter;
            var filtered = results
                .Where(r => type == "All" || r.MediaType == type)
                .Where(r => language == "All" || r.Language == language)
                .ToList();
            this.Show(filtered);
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.Resources_SearchFailedFormat(ex.Message));
        }
    }

    void Show(List<LearningResource> resources)
    {
        this.Items.Clear();
        foreach (var r in resources)
            this.Items.Add(new ResourceListItem(r));

        this.CountText = LocalizationManager.Strings.Resources_ResourcesCountFormat(resources.Count);
        this.State = resources.Count == 0 ? "Empty" : "Content";
    }

    [RelayCommand]
    Task Add() => navigator.NavigateTo("ResourceAdd");

    [RelayCommand]
    Task Edit(ResourceListItem item) => navigator.NavigateToResourceEdit(item.Id);

    [RelayCommand]
    async Task CreateStarter()
    {
        if (this.IsCreatingStarter)
            return;

        try
        {
            var profile = await profileRepo.GetOrCreateDefaultAsync();
            if (String.IsNullOrEmpty(profile.NativeLanguage))
            {
                await toaster.DangerAsync(LocalizationManager.Strings.Resources_SetNativeLanguage);
                return;
            }

            // default to the target language or the first available
            var targetLang = profile.TargetLanguage ?? Constants.Languages.FirstOrDefault() ?? "Korean";

            // guard: don't create duplicates
            if (await resourceRepo.StarterResourceExistsAsync(targetLang))
            {
                await toaster.SuccessAsync(LocalizationManager.Strings.Resources_StarterExists);
                await this.LoadResources();
                return;
            }

            this.IsCreatingStarter = true;
            await resourceRepo.GetStarterVocabulary(profile.NativeLanguage, targetLang);
            await this.LoadResources();
            await toaster.SuccessAsync(LocalizationManager.Strings.Resources_StarterSuccessFormat(targetLang));
        }
        catch (AiNotConfiguredException)
        {
            this.IsCreatingStarter = false;
            await AiSetup.Prompt(navigator, toaster);
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.Resources_StarterFailedFormat(ex.Message));
        }
        finally
        {
            this.IsCreatingStarter = false;
        }
    }
}
