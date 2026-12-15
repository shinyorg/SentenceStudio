using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SentenceStudio.Coach;
using SentenceStudio.Settings;
using Shiny;
using Shiny.AiConversation;

namespace SentenceStudio.Features.Sam;

public partial class SamViewModel : ObservableObject, IDisposable
{
    readonly SamHost host;
    readonly CoachPersona persona;
    readonly CoachWorkspace workspace;
    readonly ISettingsService settings;
    readonly INavigator navigator;
    string? screen;

    public SamViewModel(SamHost host, CoachPersona persona, CoachWorkspace workspace, ISettingsService settings, INavigator navigator)
    {
        this.host = host;
        this.persona = persona;
        this.workspace = workspace;
        this.settings = settings;
        this.navigator = navigator;
        this.PersonaName = persona.DisplayName;
        this.OpenText = LocalizationManager.Strings.Coach_OpenNamedFormat(this.PersonaName);
        host.SessionChanged += this.OnSessionChanged;
        host.UnreadChanged += this.OnUnreadChanged;
        persona.Changed += this.OnPersonaChanged;
        this.UnreadText = UnreadLabel(host.UnreadCount);
    }

    public event Action<bool>? OpenChanged;

    public string AiMissingMessage { get; } = new AiNotConfiguredException().Message;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChatState))]
    public partial IAiSession? Session { get; set; }

    public string ChatState => this.Session == null ? "Loading" : "Ready";
    [ObservableProperty] public partial string PersonaName { get; set; }
    [ObservableProperty] public partial string OpenText { get; set; }
    [ObservableProperty] public partial bool IsAiMissing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClosed))]
    public partial bool IsOpen { get; set; }

    public bool IsClosed => !this.IsOpen;

    /// <summary>The Fab badge: Sam's replies since the panel was last closed, or empty (no badge).</summary>
    [ObservableProperty] public partial string UnreadText { get; set; } = "";

    static string UnreadLabel(int count) => count > 0 ? count.ToString() : "";

    partial void OnIsOpenChanged(bool value)
    {
        this.host.SetPanelOpen(value);
        this.OpenChanged?.Invoke(value);
        if (value)
            _ = this.Load();
    }

    public void SetScreen(string? name) => this.screen = name;

    public void SetOpen(bool open)
    {
        if (this.IsOpen != open)
            this.IsOpen = open;
    }

    async Task Load()
    {
        try
        {
            this.workspace.CurrentScreen = this.screen;
            await this.settings.EnsureLoaded();
            this.IsAiMissing = !this.settings.Current.HasAi;
            await this.persona.RefreshAsync();
            this.Session ??= await this.host.GetSession();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[sam] load failed: {ex}");
        }
    }

    [RelayCommand]
    void Open() => this.IsOpen = true;

    [RelayCommand]
    void Close() => this.IsOpen = false;

    [RelayCommand]
    async Task NewConversation() => this.Session = await this.host.NewConversation();

    [RelayCommand]
    async Task FullScreen()
    {
        this.IsOpen = false;
        await this.navigator.NavigateTo("Coach");
    }

    [RelayCommand]
    async Task OpenSettings()
    {
        this.IsOpen = false;
        await this.navigator.NavigateTo("//Settings");
    }

    void OnSessionChanged(object? sender, IAiSession session)
        => MainThread.BeginInvokeOnMainThread(() => this.Session = session);

    void OnUnreadChanged(object? sender, int count)
        => MainThread.BeginInvokeOnMainThread(() => this.UnreadText = UnreadLabel(count));

    void OnPersonaChanged() => MainThread.BeginInvokeOnMainThread(() =>
    {
        this.PersonaName = this.persona.DisplayName;
        this.OpenText = LocalizationManager.Strings.Coach_OpenNamedFormat(this.PersonaName);
    });

    public void Dispose()
    {
        this.host.SessionChanged -= this.OnSessionChanged;
        this.host.UnreadChanged -= this.OnUnreadChanged;
        this.persona.Changed -= this.OnPersonaChanged;
        if (this.IsOpen)
            this.host.SetPanelOpen(false);
    }
}
