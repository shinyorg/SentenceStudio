using Shiny;
using SentenceStudio.Coach;
using Shiny.AiConversation;

namespace SentenceStudio.Features.Sam;

/// <summary>
/// Owns Sam's one live session, so every page's <see cref="SamView"/> (and its chat) talks to the same instance:
/// two instances of one session running turns at once would conflict. It also keeps the unread count the Fab's
/// badge shows: Sam's replies that finished while no panel was open.
/// </summary>
[Singleton(AsSelf = true)]
public class SamHost(IAiSessionManager manager)
{
    readonly SemaphoreSlim gate = new(1, 1);
    readonly HashSet<string> unreadIds = [];
    IAiSession? session;
    CancellationTokenSource? watch;
    int openPanels;

    public event EventHandler<IAiSession>? SessionChanged;

    /// <summary>Raised (on any thread) when <see cref="UnreadCount"/> changes.</summary>
    public event EventHandler<int>? UnreadChanged;

    /// <summary>Sam's replies the learner has not seen since last closing the panel.</summary>
    public int UnreadCount
    {
        get
        {
            lock (this.unreadIds)
                return this.unreadIds.Count;
        }
    }

    /// <summary>Sam's latest conversation, or a new one.</summary>
    public async Task<IAiSession> GetSession()
    {
        IAiSession result;
        var started = false;
        await this.gate.WaitAsync();
        try
        {
            if (this.session == null)
            {
                var latest = await manager.Query(new SessionQuery(null, null, null, null, CoachProfiles.Sam, 0, 1));
                if (latest.Count > 0)
                    this.session = await manager.Get(latest[0].SessionId);

                this.session ??= await manager.Start(new AiSessionSettings { Profile = CoachProfiles.Sam });
                started = true;
            }
            result = this.session;
        }
        finally
        {
            this.gate.Release();
        }
        if (started)
            this.Watch(result);
        return result;
    }

    /// <summary>Starts a fresh conversation with Sam; the old one stays saved.</summary>
    public async Task<IAiSession> NewConversation()
    {
        IAiSession next;
        await this.gate.WaitAsync();
        try
        {
            var old = this.session;
            this.session = next = await manager.Start(new AiSessionSettings { Profile = CoachProfiles.Sam });
            if (old != null)
                await old.DisposeAsync();
        }
        finally
        {
            this.gate.Release();
        }
        this.Watch(next);
        this.ClearUnread();
        this.SessionChanged?.Invoke(this, next);
        return next;
    }

    /// <summary>A Sam panel opened or closed. While any is open, replies are read as they arrive.</summary>
    public void SetPanelOpen(bool open)
    {
        var count = Interlocked.Add(ref this.openPanels, open ? 1 : -1);
        if (count < 0)
            Interlocked.Exchange(ref this.openPanels, 0);
        if (open)
            this.ClearUnread();
    }

    void ClearUnread()
    {
        bool changed;
        lock (this.unreadIds)
        {
            changed = this.unreadIds.Count > 0;
            this.unreadIds.Clear();
        }
        if (changed)
            this.UnreadChanged?.Invoke(this, 0);
    }

    // one background loop over the live session's events: a reply that completes with no panel open is unread
    void Watch(IAiSession target)
    {
        this.watch?.Cancel();
        var cts = this.watch = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var e in target.GetEvents(cts.Token))
                {
                    if (e is MessageUpdated { Message: { Role: MessageRole.Assistant, Status: MessageStatus.Complete } message })
                        this.OnReply(message.MessageId);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[sam] unread watch ended: {ex.Message}");
            }
        });
    }

    void OnReply(string messageId)
    {
        if (Volatile.Read(ref this.openPanels) > 0)
            return;

        int count;
        lock (this.unreadIds)
        {
            if (!this.unreadIds.Add(messageId))
                return;
            count = this.unreadIds.Count;
        }
        this.UnreadChanged?.Invoke(this, count);
    }
}
