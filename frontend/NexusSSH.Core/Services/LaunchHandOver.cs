using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace NexusSSH.Core.Services;

/// <summary>
/// Was ein zweiter Start der laufenden App schickt (unter Linux über einen Unix-Socket): die Länge (vier Bytes, Little
/// Endian), dann das Zeichen des Desktops für diesen Start und die Argumente in UTF-8, getrennt durch ein Nullbyte – das kann
/// in keinem Argument stehen. Ein
/// Zeilenumbruch kann es: Als Trenner machte er aus <c>"-x\n--open\nweb01"</c>, auf der Kommandozeile ein unbekannter
/// Schalter, drüben ein <c>--open</c>, das ohne Frage öffnet. Die laufende App antwortet mit einem Byte
/// (<see cref="Taken"/>), sobald ihre Oberfläche den Start angenommen hat. Was ankommt, ist fremde Eingabe wie jedes
/// Argument: Es geht durch <see cref="LaunchRequest.FromArguments"/>, und ein Ziel verbindet erst nach der Rückfrage.
/// </summary>
public static class LaunchHandOver
{
    /// <summary>Größer ist keine Nachricht.</summary>
    public const int MaxBytes = 4096;

    /// <summary>Die Antwort der laufenden App: Ihre Oberfläche hat den Start angenommen.</summary>
    public const byte Taken = 1;

    private const char Separator = '\0';

    private static readonly char[] WindowsSeparators = ['\\', '/'];
    private static readonly char[] LinuxSeparators = ['/'];

    /// <summary>
    /// Kennung des Datenordners für den Namen des Sockets. Nur unter Windows ohne Groß und Klein: Unter Linux sind
    /// <c>Data</c> und <c>data</c> zwei Ordner. Ein Trenner am Ende zählt nicht (<c>GetFullPath</c> lässt ihn stehen).
    /// </summary>
    public static string Key(string dataFolder, SystemKind system)
    {
        var trimmed = dataFolder.TrimEnd(system == SystemKind.Windows ? WindowsSeparators : LinuxSeparators);
        var name = trimmed.Length == 0 ? dataFolder : trimmed;
        name = system == SystemKind.Windows ? name.ToUpperInvariant() : name;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)), 0, 12);
    }

    /// <summary>So lang ist ein Zeichen des Desktops höchstens.</summary>
    public const int MaxTokenLength = 256;

    // Kaputtes UTF-8 ist keine Nachricht – ersetzt, ergäbe es ein Zeichen oder ein Argument, das niemand schickte.
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Das Zeichen, mit dem der Desktop einen Start verfolgt (<c>DESKTOP_STARTUP_ID</c>, <c>XDG_ACTIVATION_TOKEN</c>): Die laufende
    /// App schickt es dem X-Server (<c>remove: ID=…</c>), damit die Startanzeige endet. Nur sichtbares ASCII ohne Leerzeichen,
    /// Anführungszeichen und Rückstrich – die müssten dort maskiert werden –, und begrenzt; sonst <c>null</c>.
    /// </summary>
    public static string? StartupToken(string? value)
        => value is { Length: > 0 and <= MaxTokenLength } && value.All(character => character is > ' ' and < '\u007f' and not '"' and not '\\')
            ? value
            : null;

    /// <summary>
    /// Die Nachricht samt Länge; <c>null</c>, wenn sie zu groß würde. Vorneweg steht immer das Zeichen des Desktops für diesen
    /// Start (<see cref="StartupToken"/>, leer, wenn es keines gibt), danach die Argumente.
    /// </summary>
    public static byte[]? Encode(IReadOnlyList<string> arguments, string? startupToken = null)
    {
        var text = string.Join(Separator, arguments.Take(LaunchRequest.MaxArguments * 2).Prepend(StartupToken(startupToken) ?? string.Empty));
        var length = Encoding.UTF8.GetByteCount(text);
        if (length > MaxBytes)
        {
            return null;
        }

        var message = new byte[4 + length];
        BinaryPrimitives.WriteInt32LittleEndian(message, length);
        Encoding.UTF8.GetBytes(text, message.AsSpan(4));
        return message;
    }

    /// <summary>Die Länge aus den ersten vier Bytes; <c>null</c>, wenn keine Nachricht so lang sein darf.</summary>
    public static int? Length(ReadOnlySpan<byte> head)
        => BinaryPrimitives.ReadInt32LittleEndian(head) is var length and >= 0 and <= MaxBytes ? length : null;

    /// <summary>
    /// Liest die Argumente einer Nachricht. <c>false</c>: nichts zu tun (auch nach Argumenten, die kein Ziel ergeben, etwa
    /// nur <c>--no-activate</c>). <c>true</c> mit <paramref name="request"/> = <c>null</c>: ein Start ohne Argumente – der
    /// Benutzer hat die App geöffnet und will sie sehen.
    /// </summary>
    public static bool Read(ReadOnlySpan<byte> payload, out LaunchRequest? request) => Read(payload, out request, out _);

    /// <summary>
    /// Wie <see cref="Read(ReadOnlySpan{byte}, out LaunchRequest?)"/>, dazu das Zeichen des Desktops für diesen Start – auch, wenn
    /// die Argumente nichts verlangen; <c>null</c>, wenn keines kam oder es nicht taugt.
    /// </summary>
    public static bool Read(ReadOnlySpan<byte> payload, out LaunchRequest? request, out string? startupToken)
    {
        (request, startupToken) = (null, null);
        string[] parts;
        try
        {
            parts = Strict.GetString(payload).Split(Separator);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        startupToken = StartupToken(parts[0]);
        var arguments = parts[1..];
        if (arguments.Length == 0)
        {
            return true;
        }

        if (arguments.Length > LaunchRequest.MaxArguments * 2)
        {
            return false;
        }

        request = LaunchRequest.FromArguments(arguments);
        return request is not null;
    }
}
