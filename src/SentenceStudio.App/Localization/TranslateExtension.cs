namespace SentenceStudio.Localization;

/// <summary>
/// <c>Text="{loc:Translate Dashboard_Title}"</c>: a binding to <see cref="LocalizationManager"/>'s string indexer, so
/// text follows a language change in Settings without reloading the page. Keys are the AppResources.resx names.
/// An unknown key fails the build (Localization/TranslateKeys.targets, error SS1001) and throws here at runtime.
/// In code use the typed strings: an injected <see cref="SentenceStudio.Resources.Strings.AppResourcesLocalized"/>,
/// or <c>LocalizationManager.Strings.Key</c>.
/// </summary>
[ContentProperty(nameof(Key))]
[AcceptEmptyServiceProvider]
public class TranslateExtension : IMarkupExtension<BindingBase>
{
    public string Key { get; set; } = "";
    public string? StringFormat { get; set; }

    public BindingBase ProvideValue(IServiceProvider serviceProvider)
    {
        var known = LocalizationManager.Instance.HasKey(this.Key);
        if (!known)
            throw new InvalidOperationException($"{{loc:Translate {this.Key}}}: '{this.Key}' is not a key in AppResources.resx");

        return new Binding
        {
            Mode = BindingMode.OneWay,
            Path = $"[{this.Key}]",
            Source = LocalizationManager.Instance,
            StringFormat = this.StringFormat
        };
    }

    object IMarkupExtension.ProvideValue(IServiceProvider serviceProvider) => this.ProvideValue(serviceProvider);
}
