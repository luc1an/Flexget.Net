using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace FlexGet.ConfigurationPreview
{
    /// <summary>Shared local-copy CLI boundary. Not used by pure analyzers or production services.</summary>
    public static class LocalPreviewFiles
    {
        public static byte[] Read(string path, int maximumBytes = 1_048_576)
        {
            try
            {
                if (maximumBytes is < 1 or > 1_048_576) throw new InvalidDataException();
                var source = SafePath(path);
                CheckAncestors(source);
                using var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length > maximumBytes) throw new InvalidDataException();
                CheckAncestors(source);
                using var output = new MemoryStream();
                var buffer = new byte[8192]; int read;
                while ((read = file.Read(buffer)) != 0)
                {
                    if (output.Length + read > maximumBytes) throw new InvalidDataException();
                    output.Write(buffer, 0, read);
                }
                return output.ToArray();
            }
            catch { throw new InvalidDataException("Invalid local preview file."); }
        }

        public static string ReadText(string path)
        {
            try { return new UTF8Encoding(false, true).GetString(Read(path)).TrimStart('\uFEFF'); }
            catch { throw new InvalidDataException("Invalid local preview text."); }
        }

        public static void WriteReport(string path, string payload, params string[] sources)
        {
            try
            {
                var target = SafePath(path);
                if (File.Exists(target) || Directory.Exists(target) || sources.Any(source => string.Equals(SafePath(source), target,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) throw new InvalidDataException();
                CheckAncestors(Path.GetDirectoryName(target)!);
                CheckRepositoryOutput(target);
                using var output = CreatePrivateReport(target);
                using var writer = new StreamWriter(output, new UTF8Encoding(false)) { NewLine = "\n" };
                writer.WriteLine(payload);
            }
            catch { throw new InvalidDataException("Invalid local preview report destination."); }
        }

        private static FileStream CreatePrivateReport(string target)
        {
            if (OperatingSystem.IsWindows())
            {
                var owner = WindowsIdentity.GetCurrent().User ?? throw new InvalidDataException();
                var security = new FileSecurity();
                security.SetOwner(owner);
                security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
                return new FileInfo(target).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security);
            }
            return new FileStream(target, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
        }

        private static string SafePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("..")
                || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) throw new InvalidDataException();
            var full = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows() && (full[2..].Contains(':') || new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network))
                throw new InvalidDataException();
            return full;
        }

        private static void CheckAncestors(string path)
        {
            for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        }

        private static void CheckRepositoryOutput(string target)
        {
            for (var parent = Directory.GetParent(target); parent is not null; parent = parent.Parent)
                if (Directory.Exists(Path.Combine(parent.FullName, ".git")) || File.Exists(Path.Combine(parent.FullName, ".git")))
                {
                    var relative = Path.GetRelativePath(parent.FullName, target);
                    if (!relative.StartsWith(".artifacts" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidDataException();
                    return;
                }
        }
    }
}
