namespace NexusSSH.Core.Services;

/// <summary>Der gemeinsame Arbeitsordner aller Prozesse (<see cref="AppDataLocation.EditRoot"/>) beim Start einer Oberfläche.</summary>
public static class WorkRoot
{
    /// <summary>
    /// Schließt den Ordner, bevor darin aufgeräumt wird, und entfernt dann, was Prozesse hinterließen, die es nicht mehr
    /// gibt. Die Reihenfolge zählt: In einem Ordner, in den andere schreiben dürfen, löschte die App womöglich, was ein
    /// anderer dort untergeschoben hat.
    /// </summary>
    /// <param name="isRunning">Ob ein Prozess mit dieser Nummer läuft.</param>
    /// <returns>Warum der Ordner nicht privat zu bekommen ist – dann bleibt alles, wie es ist; sonst <c>null</c>.</returns>
    public static WorkFolderException? Prepare(string root, Func<int, bool> isRunning)
    {
        try
        {
            WorkFolders.Ensure(root);
        }
        catch (WorkFolderException problem)
        {
            return problem;
        }

        RemoteEditor.RemoveStale(root, isRunning);
        DropFetcher.RemoveStale(root, isRunning);
        return null;
    }
}
