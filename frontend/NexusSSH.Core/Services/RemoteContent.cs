using System.Security.Cryptography;
using NexusSSH.Core.Models;

namespace NexusSSH.Core.Services;

/// <summary>
/// Was in einer Datei des Servers steht, zum Vergleichen: dort, wo ihre Zeit nicht sagt, ob sie sich geändert hat
/// (<see cref="NexusSSH.Core.Models.RemoteEntry.TimeTells"/>). Gelesen wird die ganze Datei – nur für kleine.
/// </summary>
internal static class RemoteContent
{
    /// <summary>SHA-256 der Datei; <c>null</c>, wenn sie nicht genau <paramref name="size"/> Bytes hat.</summary>
    public static async Task<byte[]?> HashAsync(IRemoteFileSystem files, string path, long size)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long offset = 0; offset < size;)
        {
            var part = await files.ReadAsync(path, offset, (int)Math.Min(FilePart.MaxLength, size - offset)).ConfigureAwait(false);
            if (part.Data.Length == 0 || part.TotalSize != size)
            {
                return null;
            }

            hash.AppendData(part.Data);
            offset += part.Data.Length;
        }

        return hash.GetHashAndReset();
    }
}
