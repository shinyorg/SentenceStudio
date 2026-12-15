using Shiny;

namespace SentenceStudio;

[Singleton(AsSelf = true)]

public partial class AppShell : ShinyShell
{
    public AppShell()
    {
        this.InitializeComponent();
    }
}
