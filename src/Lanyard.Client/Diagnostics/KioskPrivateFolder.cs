using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Lanyard.Client.Diagnostics;

/// <summary>
/// Makes a folder only the Windows user the kiosk runs as, administrators and Windows itself can
/// open, whatever the folder above it allows.
/// </summary>
public static class KioskPrivateFolder
{
    public static void Create(string path)
    {
        DirectorySecurity rights = new();
        rights.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        using WindowsIdentity kioskUser = WindowsIdentity.GetCurrent();

        foreach (SecurityIdentifier who in new[]
        {
            kioskUser.User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        })
        {
            rights.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }

        DirectoryInfo folder = new(path);

        if (folder.Exists)
        {
            folder.SetAccessControl(rights);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        folder.Create(rights);
    }
}
