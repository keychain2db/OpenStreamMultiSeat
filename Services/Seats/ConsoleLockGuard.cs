using OpenStreamMS.Services;

namespace OpenStreamMS.Services.Seats;

/// <summary>Legacy console lock changes require administrator review. Never
/// apply a user-writable rollback record to a Windows user hive.</summary>
internal static class ConsoleLockGuard
{
    private static readonly string JournalPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenStreamMS", "console-lock.json");

    public static void Release()
    {
        try
        {
            _ = File.GetAttributes(JournalPath);
            Logger.Warning("[Seats] Legacy console-lock rollback evidence retained; review the original user policy manually.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) { Logger.Warning($"[Seats] Cannot inspect legacy console-lock evidence: {ex.Message}"); }
    }
}
