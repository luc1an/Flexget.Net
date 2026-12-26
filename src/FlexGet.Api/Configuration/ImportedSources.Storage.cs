using FlexGet.Api.Authority;

namespace FlexGet.Api.Configuration;

internal sealed class SourceStorageException(string code) : InvalidOperationException(
    $"managed-source-storage-refused: {code}. Stop the application and restore coordinated storage or follow the offline source recovery procedure.")
{
    internal string Code { get; } = code;
}

public sealed partial class ImportedSources
{
    private const string Marker = ".flexget-sources", LegacyMarker = "FlexGet.NET copied sources v1";
    private static string Association(InstallationIdentity identity, bool activated = false) =>
        "FlexGet.NET copied sources v2\n" + identity.InstallationId + "\n" + (activated ? "activated\n" : "unused\n");
    private static SourceStorageException Refused(string code) => new(code);

    internal static string? StorageRoot(IConfiguration configuration)
    {
        // Host/mounted-only operation deliberately has no managed source expectation.
        if (configuration["DOTNET_RUNNING_IN_CONTAINER"] != "true" || string.IsNullOrEmpty(configuration["FLEXGET_SOURCE_UPLOAD_DIR"])) return null;
        var path = configuration["FLEXGET_SOURCE_UPLOAD_DIR"]!;
        if (!Path.IsPathFullyQualified(path) || path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p == ".."))
            throw Refused("source-path-invalid");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static string ReadMarker(string path)
    {
        CheckAncestors(path);
        if (!Directory.Exists(path)) throw Refused("source-root-missing");
        if (OperatingSystem.IsWindows()) ValidateWindowsPermissions(path, directory: true);
        var marker = Path.Combine(path, Marker); CheckAncestors(marker);
        if (!File.Exists(marker)) throw Refused("source-association-missing");
        if (OperatingSystem.IsWindows()) ValidateWindowsPermissions(marker, directory: false);
        if (new FileInfo(marker).Length > 128) throw Refused("source-association-invalid");
        return File.ReadAllText(marker);
    }

    private static bool RequireAssociation(string path, InstallationIdentity? identity)
    {
        if (identity is null) throw Refused("source-installation-identity-required");
        var marker = ReadMarker(path);
        if (marker == LegacyMarker) throw Refused("source-association-upgrade-required");
        if (marker == Association(identity)) return false;
        if (marker == Association(identity, activated: true)) return true;
        if (System.Text.RegularExpressions.Regex.IsMatch(marker, "\\AFlexGet\\.NET copied sources v2\nIN[0-9a-f]{24}\n(?:unused|activated)\n\\z"))
            throw Refused("source-installation-mismatch");
        throw Refused("source-association-invalid");
    }

    private static string? ReadPointer(string path)
    {
        var pointer = Path.Combine(path, "active"); CheckAncestors(pointer);
        if (Directory.Exists(pointer)) throw Refused("source-pointer-invalid");
        if (!File.Exists(pointer)) return null;
        if (new FileInfo(pointer).Length != 32) throw Refused("source-pointer-invalid");
        var id = File.ReadAllText(pointer);
        try { ValidateId(id); } catch (IOException) { throw Refused("source-pointer-invalid"); }
        return id;
    }

    private static void RequireGeneration(string path, string id)
    {
        try
        {
            ValidateId(id);
            var folder = Path.Combine(path, id); CheckAncestors(folder);
            if (!Directory.Exists(folder)) throw Refused("source-generation-missing");
            ValidatePair(folder);
        }
        catch (SourceStorageException) { throw; }
        catch { throw Refused("source-generation-invalid"); }
    }

    private static string? ReadActive(string path, bool activated)
    {
        var id = ReadPointer(path);
        if (id is null)
        {
            // Only a genuinely unused associated root can select the mounted files.
            if (activated || Directory.EnumerateFileSystemEntries(path).Any(p => Path.GetFileName(p) != Marker))
                throw Refused("source-pointer-missing");
        }
        else
        {
            if (!activated) throw Refused("source-activation-inconsistent");
            RequireGeneration(path, id);
        }
        return id;
    }

    /// <summary>Read-only preflight, before any application database can be opened writable.</summary>
    internal static void RequireEstablishedStorage(IConfiguration configuration, InstallationIdentity identity)
    {
        if (StorageRoot(configuration) is not { } path) return;
        try { var activated = RequireAssociation(path, identity); if (OperatingSystem.IsWindows()) ValidateWindowsTree(path); ReadActive(path, activated); }
        catch (SourceStorageException) { throw; }
        catch { throw Refused("source-storage-invalid"); }
    }

    internal static void RequireNewStorage(IConfiguration configuration)
    {
        if (StorageRoot(configuration) is not { } path) return;
        CheckAncestors(path);
        if (File.Exists(path) || Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
            throw Refused("source-storage-not-empty");
    }

    internal static void ProvisionStorage(IConfiguration configuration, InstallationIdentity identity)
    {
        if (StorageRoot(configuration) is not { } path) return;
        RequireNewStorage(configuration);
        CreatePrivateDirectory(path);
        MakePrivate(path);
        WritePrivate(Path.Combine(path, Marker), Association(identity));
    }

    /// <summary>The root may exist already, as a container volume does, with the mode its creator gave it.</summary>
    private static void MakePrivate(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Explicit operator association; never infers ownership from the v1 marker alone.</summary>
    internal static void AdoptStorage(IConfiguration configuration, InstallationIdentity identity, string? generation = null)
    {
        if (StorageRoot(configuration) is not { } path)
        {
            if (generation is not null) throw Refused("source-storage-disabled");
            return;
        }
        var marker = ReadMarker(path);
        if (OperatingSystem.IsWindows()) ValidateWindowsTree(path);
        var activated = marker == LegacyMarker ? ReadPointer(path) is not null : RequireAssociation(path, identity);
        if (generation is null) ReadActive(path, activated);
        else RequireGeneration(path, generation); // Explicit choice; validate before any publication.
        MakePrivate(path);
        if (marker == LegacyMarker || generation is not null && !activated)
            ReplaceMetadata(path, Marker, Association(identity, activated || generation is not null));
        if (generation is not null) ReplaceMetadata(path, "active", generation);
    }

    private static void ReplaceMetadata(string path, string name, string text)
    {
        var target = Path.Combine(path, name); CheckAncestors(target);
        var temporary = Path.Combine(path, ".source-" + Guid.NewGuid().ToString("N") + ".tmp");
        try { WritePrivate(temporary, text); File.Move(temporary, target, true); }
        finally { File.Delete(temporary); }
    }

    private void RequireCurrent()
    {
        var activated = RequireAssociation(root!, installation);
        if (ReadPointer(root!) != active) throw Refused("source-pointer-changed");
        if (activated != (active is not null)) throw Refused("source-activation-inconsistent");
    }

    private void RequireMutation()
    {
        RequireCurrent();
        // Before staging, absence of a pointer means unused storage, never an orphaned upload.
        if (ReadActive(root!, active is not null) != active) throw Refused("source-pointer-changed");
    }
}
