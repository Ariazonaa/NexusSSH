using NexusSSH.Core.Mock;
using NexusSSH.Core.Models;
using NexusSSH.Core.Services;

namespace NexusSSH.Linux.Tests;

/// <summary>
/// Beispieldaten, die mitschreiben, in welcher Reihenfolge sie beendet werden. Mit <see cref="Fail"/> scheitern einzelne
/// Schritte – nachdem sie in der Liste stehen.
/// </summary>
internal sealed class RecordingBackend : INexusBackend, ITransferQueue, IDisposable
{
    private readonly MockBackend _inner = new();

    /// <summary>Was geschah: <c>suspend</c>, <c>session &lt;Name&gt;</c>, <c>core</c>, <c>shell</c>.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Was beim Aufzeichnen zu tun ist, etwa nachsehen, ob die Einstellungen schon gespeichert sind.</summary>
    public Action<string>? Recording { get; set; }

    /// <summary>Ab hier zählt auch, wer sich von der Warteschlange abmeldet: das tut der Zustand des Fensters am Ende.</summary>
    public bool Ending { get; set; }

    public HashSet<string> Fail { get; } = [];

    private void Record(string call)
    {
        Calls.Add(call);
        Recording?.Invoke(call);
        if (Fail.Contains(call))
        {
            throw new InvalidOperationException(call);
        }
    }

    public IProfileStore Profiles => _inner.Profiles;

    public ITransferQueue Transfers => this;

    public IServerConnection Connect(ServerProfile profile, IServerConnection? share = null)
        => new Connection(_inner.Connect(profile, (share as Connection)?.Inner), () => Record("session " + profile.Name));

    public Task<ProbeReport> ProbeAsync(ServerProfile profile, CancellationToken cancellation = default) => _inner.ProbeAsync(profile, cancellation);

    public Task<IReadOnlyList<LocalShell>> LocalShellsAsync(CancellationToken cancellation = default) => _inner.LocalShellsAsync(cancellation);

    public event Action<string>? Warning
    {
        add => _inner.Warning += value;
        remove => _inner.Warning -= value;
    }

    public event Action<TunnelNotice>? TunnelChanged
    {
        add => _inner.TunnelChanged += value;
        remove => _inner.TunnelChanged -= value;
    }

    public void SetX11Display(int display) => _inner.SetX11Display(display);

    public void SetKeepAlive(int seconds, int missed) => _inner.SetKeepAlive(seconds, missed);

    public void RememberUnlockedKeys(bool remember) => _inner.RememberUnlockedKeys(remember);

    public void ForgetUnlockedKeys() => _inner.ForgetUnlockedKeys();

    public void SetTunnel(IServerConnection connection, string tunnelId, bool on)
        => _inner.SetTunnel((connection as Connection)?.Inner ?? connection, tunnelId, on);

    public void Dispose()
    {
        _inner.Dispose();
        Record("core");
    }

    // Die Warteschlange

    public IReadOnlyList<TransferItem> Items => [];

    private Action? _changed;

    public event Action? Changed
    {
        add => _changed += value;
        remove
        {
            _changed -= value;
            if (Ending && Calls is not [.., "shell"])
            {
                Record("shell");
            }
        }
    }

    public void Suspend() => Record("suspend");

    public void Cancel(string id)
    {
    }

    public void ClearFinished()
    {
    }

    public bool Retry(string id) => false;

    public void PauseAll()
    {
    }

    public void Pause(string id)
    {
    }

    public bool Move(string id, QueueMove move) => false;

    public void SetLimit(long bytesPerSecond)
    {
    }

    private sealed class Connection(IServerConnection inner, Action disposed) : IServerConnection
    {
        public IServerConnection Inner => inner;

        public ITerminalSession Terminal => inner.Terminal;

        public IRemoteFileSystem? Files => inner.Files;

        public IServerMonitor? Monitor => inner.Monitor;

        public ConnectionStatus Status => inner.Status;

        public event Action<ConnectionStatus>? StatusChanged
        {
            add => inner.StatusChanged += value;
            remove => inner.StatusChanged -= value;
        }

        public event Action<ConnectionPrompt>? PromptRequested
        {
            add => inner.PromptRequested += value;
            remove => inner.PromptRequested -= value;
        }

        public event Action<string>? Banner
        {
            add => inner.Banner += value;
            remove => inner.Banner -= value;
        }

        public void Dispose()
        {
            inner.Dispose();
            disposed();
        }
    }
}
