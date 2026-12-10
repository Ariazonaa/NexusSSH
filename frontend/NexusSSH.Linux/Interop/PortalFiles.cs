using System.Security.Cryptography;
using System.Text;
using Tmds.DBus.Protocol;

namespace NexusSSH.Linux.Interop;

/// <summary>Welcher Dialog: Dateien öffnen, einen Ordner wählen, speichern.</summary>
internal enum PickKind
{
    Open,
    Folder,
    Save,
}

/// <summary>Was gewählt werden soll.</summary>
/// <param name="Patterns">Muster wie <c>*.json</c>, unter dem Namen <paramref name="Filter"/>; ohne Angabe jede Datei.</param>
/// <param name="Folder">Wo der Dialog beginnt.</param>
/// <param name="Name">Beim Speichern: der vorgeschlagene Name.</param>
internal sealed record PickAsk(
    PickKind Kind,
    string Title,
    bool Many = false,
    string? Filter = null,
    IReadOnlyList<string>? Patterns = null,
    string? Folder = null,
    string? Name = null);

/// <summary>Was das Portal antwortete.</summary>
internal abstract record PortalAnswer
{
    private PortalAnswer()
    {
    }

    /// <summary>Gewählt: die Adressen, wie das Portal sie nennt.</summary>
    public sealed record Chosen(IReadOnlyList<string> Uris) : PortalAnswer;

    /// <summary>Der Benutzer hat abgebrochen.</summary>
    public sealed record Cancelled : PortalAnswer;

    /// <summary>Kein Portal, eines, das nicht (rechtzeitig) antwortet, verschwindet oder einen Fehler meldet: Dann wählt GTK.</summary>
    public sealed record Failed : PortalAnswer;
}

/// <summary>Eine Anfrage, wie sie am Bus läuft; die Tests stellen sie nach.</summary>
internal interface IPortalRequest
{
    /// <summary>Die Antwort auf <c>OpenFile</c>/<c>SaveFile</c>: der Pfad der Anfrage.</summary>
    Task<string> Accepted { get; }

    /// <summary>Das Signal <c>Response</c>: Code und gewählte Adressen.</summary>
    Task<(uint Code, IReadOnlyList<string> Uris)> Answered { get; }

    /// <summary>Das Portal ging, während gewartet wurde (sein Name verlor den Besitzer).</summary>
    Task Gone { get; }

    /// <summary>Schließt den Dialog einer Anfrage, auf die niemand mehr wartet.</summary>
    void Close(string handle);
}

/// <summary>
/// Dateien wählen über das Portal des Desktops (<c>org.freedesktop.portal.FileChooser</c>) – selbst gefragt, nicht über Avalonia: Dessen
/// Fassung wartet auf ein Portal, das hängt (etwa, weil sein Teil für den Desktop nicht läuft), ohne Ende und weicht danach nie mehr auf
/// GTK aus (gesehen 2026-12-03 in GNOME: 45 s nichts, dann eine Ausnahme, und ein zweiter Klick öffnete später einen zweiten Dialog).
/// Hier hat das Portal eine kurze Frist, die Anfrage anzunehmen; danach wählt GTK, und eine Annahme, die noch kommt, wird gleich wieder
/// geschlossen.
/// </summary>
internal static class PortalFiles
{
    private const string Service = "org.freedesktop.portal.Desktop";
    private const string Path = "/org/freedesktop/portal/desktop";
    private const string Interface = "org.freedesktop.portal.FileChooser";

    /// <summary>
    /// So lange darf das Portal brauchen, bis es die Anfrage angenommen hat (nicht, bis gewählt ist – das dauert, solange der Benutzer
    /// will). Ein Portal, das erst gestartet wird, braucht ein, zwei Sekunden.
    /// </summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>Fragt das Portal. <paramref name="parent"/>: das Fenster, über dem der Dialog steht (<c>x11:…</c>), oder leer.</summary>
    public static Task<PortalAnswer> PickAsync(PickAsk ask, string parent, CancellationToken giveUp)
        => RequestAsync<PortalAnswer>(
            (connection, token) => Request(connection, ask, parent, token),
            (request, expected) => AwaitAsync(request, expected, Patience, giveUp),
            new PortalAnswer.Failed());

    /// <summary>
    /// Stellt eine Anfrage an das Portal (<paramref name="build"/> mit dem <c>handle_token</c>) und lässt <paramref name="wait"/> sehen,
    /// was aus ihr wird – mit dem Pfad, an dem auf die Antwort gehört wird. Ohne Bus, oder lehnt er ab: <paramref name="failed"/>.
    /// </summary>
    internal static async Task<T> RequestAsync<T>(Func<DBusConnection, string, MessageBuffer> build, Func<IPortalRequest, string, Task<T>> wait, T failed)
    {
        try
        {
            if (await SessionBus.ConnectAsync().ConfigureAwait(false) is not { } connection || connection.UniqueName is not { Length: > 1 } unique)
            {
                return failed;
            }

            var token = "nexusssh" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            var expected = $"{Path}/request/{unique.TrimStart(':').Replace('.', '_')}/{token}";
            var answered = new TaskCompletionSource<(uint, IReadOnlyList<string>)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // Erst hören, dann fragen: Eine schnelle Antwort ginge sonst verloren.
            using var owner = await connection.WatchSignalAsync(
                "org.freedesktop.DBus",
                "/org/freedesktop/DBus",
                "org.freedesktop.DBus",
                "NameOwnerChanged",
                static (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    return (Name: reader.ReadString(), Old: reader.ReadString());
                },
                (Notification<(string Name, string Old)> change) =>
                {
                    // Ein Portal, das erst gestartet wird, hatte keinen Besitzer; eines, das geht oder neu beginnt, hatte einen.
                    if (change.HasValue && change.Value.Name == Service && change.Value.Old.Length > 0)
                    {
                        gone.TrySetResult();
                    }
                },
                ObserverFlags.None,
                emitOnCapturedContext: false).ConfigureAwait(false);
            using var response = await connection.WatchSignalAsync(
                Service,
                expected,
                "org.freedesktop.portal.Request",
                "Response",
                static (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    var code = reader.ReadUInt32();
                    var results = reader.ReadDictionaryOfStringToVariantValue();
                    IReadOnlyList<string> uris = results.TryGetValue("uris", out var value) ? value.GetArray<string>() : [];
                    return (code, uris);
                },
                (Notification<(uint, IReadOnlyList<string>)> notification) =>
                {
                    if (notification.HasValue)
                    {
                        answered.TrySetResult(notification.Value);
                    }
                },
                ObserverFlags.None,
                emitOnCapturedContext: false).ConfigureAwait(false);
            var accepted = connection.CallMethodAsync(build(connection, token), static (message, _) => message.GetBodyReader().ReadObjectPathAsString());
            var request = new BusRequest(accepted, answered.Task, gone.Task, handle => _ = CloseAsync(connection, handle));
            return await wait(request, expected).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Kein Bus oder einer, der ablehnt: dann GTK (beim Öffnen einer Adresse xdg-open).
            return failed;
        }
    }

    /// <summary>Wartet, was aus einer Anfrage wird. <paramref name="expected"/>: der Pfad, an dem auf die Antwort gehört wird.</summary>
    /// <param name="giveUp">
    /// Der Benutzer will nicht mehr warten (er klickte noch einmal): Ein Dialog, der schon aufging, wird geschlossen – auch einer, den ein
    /// hängendes Portal angenommen, aber nie gezeigt hat; sonst ließe sich in diesem Lauf keine Datei mehr wählen.
    /// </param>
    internal static async Task<PortalAnswer> AwaitAsync(IPortalRequest request, string expected, TimeSpan patience, CancellationToken giveUp = default)
    {
        var accepted = request.Accepted;
        if (await Task.WhenAny(accepted, request.Gone, Task.Delay(patience, giveUp)).ConfigureAwait(false) != accepted || !accepted.IsCompletedSuccessfully)
        {
            // Kommt die Annahme doch noch, ginge ein Dialog auf, auf den niemand mehr wartet – neben dem von GTK.
            // Lehnt es ab (kein Portal), ist der Fehler hier gesehen – sonst stünde er später als „nicht beobachtet“ im Protokoll.
            _ = accepted.ContinueWith(
                late =>
                {
                    if (late.IsCompletedSuccessfully)
                    {
                        request.Close(late.Result);
                    }
                    else
                    {
                        _ = late.Exception;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
            return new PortalAnswer.Failed();
        }

        if (accepted.Result != expected)
        {
            // Ein altes Portal, das handle_token nicht kennt: Seine Antwort käme anderswo an, wo niemand hört.
            request.Close(accepted.Result);
            return new PortalAnswer.Failed();
        }

        var answered = request.Answered;
        var givenUp = Task.Delay(Timeout.Infinite, giveUp);
        var first = await Task.WhenAny(answered, request.Gone, givenUp).ConfigureAwait(false);
        if (first == givenUp)
        {
            request.Close(accepted.Result);
            return new PortalAnswer.Failed();
        }

        if (first != answered || !answered.IsCompletedSuccessfully)
        {
            return new PortalAnswer.Failed();
        }

        return answered.Result.Code switch
        {
            0 => new PortalAnswer.Chosen(answered.Result.Uris),
            1 => new PortalAnswer.Cancelled(),
            _ => new PortalAnswer.Failed(),
        };
    }

    /// <summary>Was die Anfrage an Optionen mitgibt.</summary>
    internal static Dictionary<string, VariantValue> Options(PickAsk ask, string token)
    {
        var options = new Dictionary<string, VariantValue>(StringComparer.Ordinal) { ["handle_token"] = VariantValue.String(token) };
        if (ask.Kind != PickKind.Save)
        {
            options["multiple"] = VariantValue.Bool(ask.Many);
        }

        if (ask.Kind == PickKind.Folder)
        {
            options["directory"] = VariantValue.Bool(true);
        }

        if (ask.Kind == PickKind.Save && ask.Name is { Length: > 0 } name)
        {
            options["current_name"] = VariantValue.String(name);
        }

        if (ask.Folder is { Length: > 0 } folder)
        {
            options["current_folder"] = VariantValue.Array(Encoding.UTF8.GetBytes(folder + "\0"));
        }

        if (ask.Patterns is { Count: > 0 } patterns)
        {
            // [('Name', [(0, '*.json')])] – 0 heißt Muster.
            var filter = Struct.Create(ask.Filter ?? ask.Title, new Array<Struct<uint, string>>(patterns.Select(pattern => Struct.Create(0u, pattern))));
            options["filters"] = new Array<Struct<string, Array<Struct<uint, string>>>> { filter }.AsVariantValue();
        }

        return options;
    }

    private static MessageBuffer Request(DBusConnection connection, PickAsk ask, string parent, string token)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, Path, Interface, ask.Kind == PickKind.Save ? "SaveFile" : "OpenFile", "ssa{sv}");
        writer.WriteString(parent);
        writer.WriteString(ask.Title);
        writer.WriteDictionary(Options(ask, token));
        return writer.CreateMessage();
    }

    private static async Task CloseAsync(DBusConnection connection, string handle)
    {
        try
        {
            await connection.CallMethodAsync(CloseRequest(connection, handle)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Die Anfrage ist schon zu Ende, oder das Portal ist weg – dann steht auch kein Dialog mehr.
        }
    }

    private static MessageBuffer CloseRequest(DBusConnection connection, string handle)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, handle, "org.freedesktop.portal.Request", "Close");
        return writer.CreateMessage();
    }

    private sealed record BusRequest(Task<string> Accepted, Task<(uint Code, IReadOnlyList<string> Uris)> Answered, Task Gone, Action<string> CloseHandle)
        : IPortalRequest
    {
        public void Close(string handle) => CloseHandle(handle);
    }
}
