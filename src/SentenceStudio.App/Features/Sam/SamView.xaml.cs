using Shiny.Maui.Controls;

namespace SentenceStudio.Features.Sam;

/// <summary>
/// Sam, the floating assistant, as a drop-in view: a Fab in the corner that opens a panel with a chat on Sam's
/// session (shared by every page through <see cref="SamHost"/>).
/// </summary>
public partial class SamView : ContentView
{
    public static readonly BindableProperty ScreenNameProperty = BindableProperty.Create(
        nameof(ScreenName), typeof(string), typeof(SamView), null,
        propertyChanged: (b, _, n) => ((SamView)b).model?.SetScreen((string?)n)
    );

    public static readonly BindableProperty IsOpenProperty = BindableProperty.Create(
        nameof(IsOpen), typeof(bool), typeof(SamView), false, BindingMode.TwoWay,
        propertyChanged: (b, _, n) => ((SamView)b).model?.SetOpen((bool)n)
    );

    SamViewModel? model;

    public SamView()
    {
        this.InitializeComponent();

        // DetentValue.Ratio is init-only, so XAML can't build them: half the screen, then all of it
        this.Panel.Detents.Clear();
        this.Panel.Detents.Add(DetentValue.Half);
        this.Panel.Detents.Add(DetentValue.Full);
        this.HandlerChanged += (_, _) => this.Wire();
    }

    /// <summary>What the learner is looking at, told to Sam so "this" and "here" mean something.</summary>
    public string? ScreenName
    {
        get => (string?)this.GetValue(ScreenNameProperty);
        set => this.SetValue(ScreenNameProperty, value);
    }

    /// <summary>Opens or closes the panel from the page.</summary>
    public bool IsOpen
    {
        get => (bool)this.GetValue(IsOpenProperty);
        set => this.SetValue(IsOpenProperty, value);
    }

    void Wire()
    {
        this.model?.Dispose();
        this.model = null;

        var services = this.Handler?.MauiContext?.Services;
        if (services == null)
            return;

        this.model = ActivatorUtilities.CreateInstance<SamViewModel>(services);
        this.model.SetScreen(this.ScreenName);
        this.model.OpenChanged += open => this.IsOpen = open;
        this.BindingContext = this.model;
        if (this.IsOpen)
            this.model.SetOpen(true);
    }
}
