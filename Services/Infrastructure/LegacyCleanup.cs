using System.IO;
using Zapret2UI.Services.Warp;

namespace Zapret2UI.Services.Infrastructure;

/// <summary>
/// Removes what earlier versions left in the profile and nothing reads any more: the programs from before
/// the move to Program Files (each only once its replacement is in place — until then it is the fallback),
/// the WireGuard folder from before WARP moved to MASQUE, and the whole pre-rename <c>ZapretUI</c> folder.
/// Best-effort throughout: a leftover that cannot be deleted does no harm.
/// </summary>
internal static class LegacyCleanup
{
    internal static void Run(UpdaterService updater)
    {
        // A portable or dev folder (see AppPaths.IsCustomRoot) is the user's own: whatever sits in it
        // stays. Only the standard %LOCALAPPDATA% folder is ours to tidy.
        if (AppPaths.IsCustomRoot) return;

        updater.DeleteLegacyEngine();
        MasqueRuntime.DeleteLegacyClient();
        TorRuntime.DeleteLegacyBundle();
        SafeDelete.Directory(Path.Combine(AppPaths.Root, "wireguard"));

        // The original project's pre-rename folder (%LOCALAPPDATA%\ZapretUI) is deliberately NOT deleted
        // here: this fork never used it, so whatever is in it belongs to another installation.
    }
}
