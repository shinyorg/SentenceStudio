using System.Windows.Input;
using Shiny;
using Shiny.AiConversation.Maui;
using Shiny.Maui.Controls.Chat;

namespace SentenceStudio.Features.Conversations;

/// <summary>
/// The conversation's <see cref="AiChatView"/>. ChatView's input and bubble actions are not in the visual tree, so
/// this hands them the page's binding context; then they can bind to view model commands like any other view.
/// </summary>
public class ConversationChatView : AiChatView
{
    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();
        var actions = (this.InputActions?.Cast<BindableObject>() ?? []).Concat(this.CustomBubbleActions?.Cast<BindableObject>() ?? []);
        foreach (var action in actions)
            SetInheritedBindingContext(action, this.BindingContext);
    }
}

/// <summary>A bubble action that runs a command with the bubble's text ("Listen").</summary>
public class CommandBubbleAction : ChatBubbleAction
{
    public static readonly BindableProperty TitleProperty = BindableProperty.Create(nameof(Title), typeof(string), typeof(CommandBubbleAction), null, propertyChanged: (b, _, n) => ((CommandBubbleAction)b).Text = n as string);
    public static readonly BindableProperty CommandProperty = BindableProperty.Create(nameof(Command), typeof(ICommand), typeof(CommandBubbleAction));

    /// <summary>Bindable <see cref="ChatBubbleAction.Text"/> (for {loc:Translate}).</summary>
    public string? Title { get => (string?)this.GetValue(TitleProperty); set => this.SetValue(TitleProperty, value); }
    public ICommand? Command { get => (ICommand?)this.GetValue(CommandProperty); set => this.SetValue(CommandProperty, value); }

    /// <summary>Only partner bubbles: the learner's own lines are not read aloud.</summary>
    public bool PartnerOnly { get; set; } = true;

    public override async Task InvokeAsync(ChatMessage message)
    {
        await base.InvokeAsync(message);
        var isPartner = message.SenderId == AiChatSettings.BotId;
        if (isPartner || !this.PartnerOnly)
            this.Command?.Execute(message.Body);
    }
}

/// <summary>An input action that offers phrases in an action sheet and puts the chosen one in the composer.</summary>
public class PhrasePickerInputAction : ChatInputAction
{
    public static readonly BindableProperty TitleProperty = BindableProperty.Create(nameof(Title), typeof(string), typeof(PhrasePickerInputAction), null, propertyChanged: (b, _, n) => ((PhrasePickerInputAction)b).Text = n as string);
    public static readonly BindableProperty PhrasesProperty = BindableProperty.Create(nameof(Phrases), typeof(IReadOnlyList<string>), typeof(PhrasePickerInputAction));

    public string? Title { get => (string?)this.GetValue(TitleProperty); set => this.SetValue(TitleProperty, value); }
    public IReadOnlyList<string>? Phrases { get => (IReadOnlyList<string>?)this.GetValue(PhrasesProperty); set => this.SetValue(PhrasesProperty, value); }

    public override async Task InvokeAsync(ChatView chatView)
    {
        await base.InvokeAsync(chatView);
        var dialogs = chatView.Handler?.MauiContext?.Services.GetService<IDialogs>();
        var phrases = this.Phrases ?? [];
        if (dialogs is not null && phrases.Count > 0)
        {
            var choice = await dialogs.ActionSheet(this.Title ?? "", LocalizationManager.Strings.Common_Cancel, null, phrases.ToArray());
            if (!String.IsNullOrWhiteSpace(choice) && phrases.Contains(choice))
                chatView.EntryText = choice;
        }
    }
}
