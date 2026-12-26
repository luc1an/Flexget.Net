using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FlexGet.Development;

// Shared by the launcher and child API. The private directory prevents other users
// from replacing files between validation and SQLite/Data Protection opening them.
internal static class DevelopmentStorage
{
    internal static void RestrictProcessFileCreation()
    {
        if (OperatingSystem.IsLinux()) SetUmask(0x3f); // 0077, including SQLite sidecars and key files
        else if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("development-storage-platform-unsupported");
    }
    internal static void CreatePrivateDirectory(string path)
    {
        CheckPath(path);
        if (!Directory.Exists(path))
        {
            if (OperatingSystem.IsWindows())
            {
                var security = new DirectorySecurity();
                var owner = WindowsIdentity.GetCurrent().User!;
                security.SetOwner(owner);
                security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(path).Create(security);
            }
            else if (OperatingSystem.IsLinux())
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else throw new PlatformNotSupportedException("development-storage-platform-unsupported");
        }
        Validate(path, directory: true);
    }

    internal static void ValidateTree(string root)
    {
        Validate(root, directory: true);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            CheckPath(path);
            if (Directory.Exists(path)) ValidateTree(path);
            else Validate(path, directory: false);
        }
    }

    internal static void CheckPath(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if (new FileInfo(current).LinkTarget is not null ||
                ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0))
                throw new InvalidOperationException("development-storage-link-rejected");
    }

    private static void Validate(string path, bool directory)
    {
        CheckPath(path);
        if (OperatingSystem.IsWindows())
        {
            var owner = WindowsIdentity.GetCurrent().User!;
            FileSystemSecurity security = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
            if (!owner.Equals(security.GetOwner(typeof(SecurityIdentifier))) ||
                new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null)
                throw new InvalidOperationException("development-storage-permissions-unsafe");
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (rule.AccessControlType == AccessControlType.Allow && !owner.Equals(rule.IdentityReference))
                    throw new InvalidOperationException("development-storage-permissions-unsafe");
            if (!directory)
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (!GetFileInformationByHandle(handle, out var info))
                    throw new InvalidOperationException("development-storage-identity-unavailable");
                if (info.NumberOfLinks != 1) throw new InvalidOperationException("development-storage-hardlink-rejected");
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            // statx has a fixed, architecture-independent ABI. Unknown/unsupported
            // filesystems and missing identity fields fail closed.
            if (Statx(-100, path, 0x100, 0x7ff, out var info) != 0 || (info.Mask & 0x1e) != 0x1e)
                throw new InvalidOperationException("development-storage-identity-unavailable");
            if (info.UserId != GetEffectiveUserId() || (info.Mode & 0x3f) != 0)
                throw new InvalidOperationException("development-storage-permissions-unsafe");
            if (!directory && info.Links != 1) throw new InvalidOperationException("development-storage-hardlink-rejected");
        }
        else throw new PlatformNotSupportedException("development-storage-platform-unsupported");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint UserId;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsFileInformation info);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxStatx info);
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();
    [DllImport("libc", EntryPoint = "umask")]
    private static extern uint SetUmask(uint mask);
}
