using System.Security.AccessControl;
using System.Security.Principal;
using AxBoost.Core;

namespace AxBoost.Tests;

public sealed class ProtectedDataTests
{
    [Fact]
    public void Rebranding_reuses_legacy_data_when_there_is_no_axboost_directory()
    {
        var root = Directory.CreateTempSubdirectory("AxBoost-paths-").FullName;
        var current = Path.Combine(root, "AxBoost");
        var legacy = Path.Combine(root, "Corelight");
        try
        {
            Assert.Equal(current, AppPaths.ResolveDataDirectory(root));
            Directory.CreateDirectory(legacy);
            Assert.Equal(legacy, AppPaths.ResolveDataDirectory(root));
            Directory.CreateDirectory(current);
            Assert.Equal(current, AppPaths.ResolveDataDirectory(root));
        }
        finally
        {
            if (Directory.Exists(current)) Directory.Delete(current);
            if (Directory.Exists(legacy)) Directory.Delete(legacy);
            Directory.Delete(root);
        }
    }

    [Theory]
    [InlineData(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.Read, true)]
    [InlineData(WellKnownSidType.LocalSystemSid, FileSystemRights.ReadAndExecute, true)]
    [InlineData(WellKnownSidType.BuiltinUsersSid, FileSystemRights.Read, false)]
    [InlineData(WellKnownSidType.LocalSystemSid, FileSystemRights.CreateFiles, false)]
    [InlineData(WellKnownSidType.LocalSystemSid, FileSystemRights.ChangePermissions, false)]
    public void Only_trusted_owners_and_writers_are_accepted(WellKnownSidType owner, FileSystemRights userRights, bool allowed)
    {
        var acl = new DirectorySecurity();
        acl.SetOwner(new SecurityIdentifier(owner, null));
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            userRights, AccessControlType.Allow));

        if (allowed) ProtectedDataDirectory.ValidateSecurity(acl);
        else Assert.Throws<UnauthorizedAccessException>(() => ProtectedDataDirectory.ValidateSecurity(acl));
    }
}
