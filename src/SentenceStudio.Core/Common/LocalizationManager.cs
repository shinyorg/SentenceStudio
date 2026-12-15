using System.ComponentModel;
using System.Globalization;
using System.Resources;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SentenceStudio.Resources.Strings;

namespace SentenceStudio;

/// <summary>
/// The app's language. <see cref="SetCulture"/> switches the UI and formatting cultures for the whole process and raises
/// <see cref="PropertyChanged"/>, which the XAML <c>{loc:Translate Key}</c> bindings (to the string indexer) listen to.
/// Code reads strings through the generated, compile-time checked <see cref="AppResourcesLocalized"/>: injected, or
/// <see cref="Strings"/> where there is no DI. Both read <see cref="CultureInfo.CurrentUICulture"/> on every call.
/// </summary>
public class LocalizationManager : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    static readonly Lazy<LocalizationManager> instance = new(() => new LocalizationManager());
    static ILogger<LocalizationManager>? logger;

    // explicit-culture lookups (GetString(key, culture)); IStringLocalizer only reads the current UI culture
    readonly ResourceManager resources = new(typeof(AppResources));

    LocalizationManager()
    {
        var factory = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions()),
            NullLoggerFactory.Instance
        );
        this.Typed = new AppResourcesLocalized(new StringLocalizer<AppResources>(factory));
    }

    public static LocalizationManager Instance => instance.Value;

    /// <summary>The typed strings for code outside DI (static helpers, models). Inside DI inject <see cref="AppResourcesLocalized"/>.</summary>
    public static AppResourcesLocalized Strings => Instance.Typed;

    public AppResourcesLocalized Typed { get; }

    public static void Initialize(ILogger<LocalizationManager> log)
    {
        logger = log;
    }

    /// <summary>
    /// String-key lookup for the XAML Translate binding and for keys computed at runtime. Use <see cref="Strings"/> for
    /// a key known at compile time. An unknown key returns the key itself.
    /// </summary>
    public string this[string resourceKey] => this.Typed.Localizer[resourceKey];

    /// <summary>True when AppResources.resx has the key.</summary>
    public bool HasKey(string resourceKey) => !this.Typed.Localizer[resourceKey].ResourceNotFound;

    /// <summary>
    /// A string for a key computed at runtime, in the current language or in <paramref name="culture"/>.
    /// An unknown key returns the key itself.
    /// </summary>
    public string GetString(string key, CultureInfo? culture = null)
        => culture is null
            ? this.Typed.Localizer[key]
            : this.resources.GetString(key, culture) ?? key;

    public void SetCulture(CultureInfo culture)
    {
        try
        {
            logger?.LogDebug("Current Culture: {CultureName}", CultureInfo.CurrentUICulture.Name);
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;

            logger?.LogDebug("New Culture: {CultureName}", CultureInfo.CurrentUICulture.Name);
            // string.Empty: every indexer binding ({loc:Translate}) re-reads
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Error setting culture");
        }
    }
}
