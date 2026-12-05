using Alcifra.Messenger.Client.Display;

namespace Alcifra.Messenger.Views;

/// <summary>
/// The screens on show that an arrival reloads (<see cref="MessengerScreens.Arrived"/>, #26): the list of conversations
/// while its page is in front, a thread while its page is in front or it is the top of the split's active pane. A screen
/// is in here only while it shows; one covered, closed or in a pane out of sight reads itself when it comes back. Each
/// reads through <see cref="ReloadOnArrival"/>, on its page's dispatcher, and waits while the app is not in front.
/// </summary>
internal sealed class OpenScreens
{
    private readonly Lock _gate = new();
    private readonly List<Showing> _showing = [];

    /// <summary>
    /// <paramref name="conversation"/>'s thread (null: the list) is on show on <paramref name="page"/>: arrivals for it
    /// run <paramref name="reload"/>, its pull-down's read, until the returned handle is disposed.
    /// </summary>
    public IDisposable Show(Page page, Guid? conversation, Func<Task> reload)
    {
        var screen = new Showing(conversation, new ReloadOnArrival(conversation, () => page.Dispatcher.DispatchAsync(reload)));
        var window = page.Window;
        void Paused(object? sender, EventArgs e) => screen.Pause();
        void Resumed(object? sender, EventArgs e) => screen.Resume();
        if (window is not null)
        {
            window.Stopped += Paused;
            window.Resumed += Resumed;
        }

        lock (_gate)
        {
            _showing.Add(screen);
        }

        return new Shown(() =>
        {
            screen.Stop();
            if (window is not null)
            {
                window.Stopped -= Paused;
                window.Resumed -= Resumed;
            }

            lock (_gate)
            {
                _showing.Remove(screen);
            }
        });
    }

    /// <summary>Something new arrived, in <paramref name="conversation"/> where the host knows.</summary>
    public void Arrived(Guid? conversation)
    {
        Showing[] showing;
        lock (_gate)
        {
            showing = [.. _showing];
        }

        foreach (var screen in showing)
        {
            screen.Reload.Arrived(conversation);
        }
    }

    /// <summary>
    /// Whether <paramref name="conversation"/>'s THREAD is on show right now — in front and the app active, its page in
    /// front or the top of the split's active pane. The list is never "showing" a conversation: its preview does not
    /// show the chat. What the host asks to keep an OS notification off what is already on screen (owner decision
    /// 2026-12-05).
    /// </summary>
    public bool Shows(Guid conversation)
    {
        lock (_gate)
        {
            return _showing.Any(s => s.InFront && s.Conversation == conversation);
        }
    }

    // One screen on show: what it is of, and whether the app is in front right now (paused when the window stops).
    private sealed class Showing(Guid? conversation, ReloadOnArrival reload)
    {
        public Guid? Conversation { get; } = conversation;

        public ReloadOnArrival Reload { get; } = reload;

        public bool InFront { get; private set; } = true;

        public void Pause()
        {
            InFront = false;
            Reload.Paused();
        }

        public void Resume()
        {
            InFront = true;
            Reload.Resumed();
        }

        public void Stop() => Reload.Stop();
    }

    private sealed class Shown(Action hide) : IDisposable
    {
        private Action? _hide = hide;

        public void Dispose() => Interlocked.Exchange(ref _hide, null)?.Invoke();
    }
}
