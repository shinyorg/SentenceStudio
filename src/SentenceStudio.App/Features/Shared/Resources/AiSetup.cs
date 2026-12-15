using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Shared.Resources;

/// <summary>What the content pages show when an AI call throws <see cref="AiNotConfiguredException"/>: the reason, with a way to Settings.</summary>
public static class AiSetup
{
    public static async Task Prompt(INavigator navigator, IToaster toaster)
    {
        var result = await toaster.SnackbarAsync(
            new AiNotConfiguredException().Message,
            LocalizationManager.Strings.Nav_Settings
        );
        if (result == SnackbarResult.ActionInvoked)
            await navigator.NavigateTo("//Settings");
    }
}
