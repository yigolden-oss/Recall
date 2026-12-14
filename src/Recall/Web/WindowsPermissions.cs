using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Recall.Web;

[SupportedOSPlatform("windows")]
internal static class WindowsPermissions
{
    public static FileStream CreateToken(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            4096, FileOptions.None, security);
    }

    public static void Check(DirectoryInfo home, FileInfo token)
    {
        using var identity = WindowsIdentity.GetCurrent();
        bool Trusted(SecurityIdentifier? sid) => sid != null && (sid == identity.User ||
            sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

        bool Safe(FileSystemSecurity security, FileSystemRights allowedForOthers)
        {
            var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
            if (!Trusted(descriptor.Owner) || descriptor.DiscretionaryAcl is not { } acl)
            {
                return false;
            }
            foreach (GenericAce entry in acl)
            {
                if ((entry.AceFlags & AceFlags.InheritOnly) != 0 || entry is QualifiedAce { AceQualifier: AceQualifier.AccessDenied })
                {
                    continue;
                }
                if (entry is not KnownAce rule || (!Trusted(rule.SecurityIdentifier) && (rule.AccessMask & ~(int)allowedForOthers) != 0))
                {
                    return false;
                }
            }
            return true;
        }

        const FileSystemRights ReadOnly = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;
        if (home.Attributes.HasFlag(FileAttributes.ReparsePoint) || !Safe(home.GetAccessControl(), ReadOnly))
        {
            throw new UnauthorizedAccessException("Use a private Recall home writable only by your account, SYSTEM and Administrators.");
        }
        if (token.LinkTarget != null || (token.Exists && (token.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            !Safe(token.GetAccessControl(), 0))))
        {
            throw new UnauthorizedAccessException("The workspace management token must be a private file.");
        }
    }
}
