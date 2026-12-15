using SentenceStudio.Abstractions;
using Shiny.Maui.Controls;

namespace SentenceStudio.Features.Dashboard;

/// <summary>
/// Where Shiny's walkthroughs record "already seen" (<see cref="Walkthrough.RememberRunKey"/>): the app's own
/// preferences, which every head stores, instead of MAUI Preferences, which some heads only keep in memory.
/// </summary>
public sealed class DashboardTourStore(IPreferencesService preferences) : IWalkthroughStore
{
    const string Prefix = "walkthrough.";

    public bool HasRun(string key) => preferences.Get(Prefix + key, false);

    public void SetHasRun(string key, bool value) => preferences.Set(Prefix + key, value);
}
