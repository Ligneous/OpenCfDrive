using System.Diagnostics;
using System.Reflection;
using OpenCfDrive.Core;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Core.Updates;
using Xunit;

public class IdentityTests
{
    [Fact]
    public void CustomNamesDoNotAddressTheInstalledProduct()
    {
        Assert.True(ProductIdentity.IsCustom);
        Assert.Equal("OpenCfDrive Custom", ProductIdentity.Name);
        Assert.Equal("OpenCfDriveCustom.Service.exe", ProductIdentity.ServiceExe);
        Assert.Equal(@"Software\OpenCfDriveCustom", ProductIdentity.InstallKey);
        Assert.Equal("OpenCfDriveCustom.App", ProductIdentity.AppId);
        Assert.NotEqual(new Guid("d022a580-8ff9-4d6f-9d87-2c0951d08246"), ProductIdentity.ProviderId);
        Assert.NotEqual(new Guid("6f2a1f1e-6a4b-4f5b-9c2a-0d5d5c1b9e10"), ProductIdentity.RootId);
        Assert.StartsWith("OpenCfDriveCustom!", SyncRootRegistrar.ShellSyncRootId(CustomLab.Drive));
        Assert.StartsWith("opencfdrivecustom-", ServiceControl.PipeName(CustomLab.Drive));
        Assert.StartsWith(@"Local\opencfdrivecustom-", ServiceControl.InstanceMutexName(CustomLab.Drive));
        Assert.Equal("OPENCFDRIVE_CUSTOM_SETTINGS", DriveSettingsFile.PathVariable);
        Assert.Equal(Path.Combine(CustomLab.Home, "settings.json"), DriveSettingsFile.Path);
        Assert.Equal(Path.Combine(CustomLab.Home, "state"), SyncStatePaths.StateRoot);
        Assert.Equal(Path.Combine(CustomLab.Home, "updates"), Updater.DefaultFolder);
        Assert.Equal(Path.Combine(CustomLab.Home, "rclone"), RcloneLocator.DownloadFolder);
        Assert.Equal(CustomLab.Drive, SyncStatePaths.DefaultSyncRoot);
        Assert.False(CustomLab.Overlaps(CustomLab.Drive, CustomLab.Server));
    }

    [Fact]
    public void NeitherSettingsNorEnvironmentCanRedirectTheLab()
    {
        var input = new DriveSettings
        {
            SyncRoot = @"C:\foreign", Remote = "private:", ManageRclone = false,
            RcUrl = "https://invalid.example", RcloneConfig = @"C:\foreign\config", RclonePath = "foreign.exe",
            CheckForUpdates = true
        };
        var effective = DriveSettingsFile.Resolve(input, _ => throw new Exception("Inherited environment"));
        Assert.False(effective.HasRemote);
        Assert.Equal(CustomLab.Drive, effective.SyncRoot.Value);
        Assert.True(effective.ManageRclone);
        Assert.Null(effective.RclonePath);
        Assert.Null(effective.RcUser);
        Assert.Equal("NUL", effective.RcloneConfig);
        Assert.False(CustomLab.Restrict(input).CheckForUpdates);
        Assert.False(CustomLab.Restrict(input).StartAtSignIn);
        Assert.False(DriveSettingsFile.Resolve(input with { Remote = "lab:" }).HasRemote);
        Assert.True(DriveSettingsFile.Resolve(new DriveSettings { Remote = "lab:", SyncRoot = CustomLab.Drive }).HasRemote);
    }

    [Fact]
    public void ChildEnvironmentContainsOnlyTheLabAlias()
    {
        var info = new ProcessStartInfo();
        info.Environment.Clear();
        info.Environment["RCLONE_CONFIG"] = "foreign";
        info.Environment["RCLONE_CONFIG_OTHER_TYPE"] = "alias";
        info.Environment["RCLONE_RC_NO_AUTH"] = "true";
        CustomLab.ConfigureRclone(info);
        Assert.Equal(new[] { "--config", "NUL" }, info.ArgumentList);
        Assert.Equal(3, info.Environment.Count);
        Assert.Equal("alias", info.Environment["RCLONE_CONFIG_LAB_TYPE"]);
        Assert.Equal(CustomLab.Server, info.Environment["RCLONE_CONFIG_LAB_REMOTE"]);
        Assert.Equal(Path.Combine(CustomLab.Home, "cache"), info.Environment["RCLONE_CACHE_DIR"]);
    }

    [Theory]
    [InlineData(false, false, false, false, true)]
    [InlineData(false, false, false, true, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, true, true, true)]
    [InlineData(true, true, true, false, true)]
    public void RegistrationRequiresProof(bool exists, bool owned, bool registered, bool unregister, bool allowed)
    {
        Assert.Equal(allowed, CustomLab.CanUseDrive(CustomLab.Drive, exists, owned, registered, unregister));
        Assert.False(CustomLab.CanUseDrive(@"C:\foreign", exists, owned, registered, unregister));
    }

    [Theory]
    [InlineData(@"C:\lab", @"c:\LAB\", true)]
    [InlineData(@"C:\lab\drive", @"C:\lab", true)]
    [InlineData(@"C:\lab", @"C:\lab\server", true)]
    [InlineData(@"C:\lab", @"C:\lab2", false)]
    public void RejectsParentAndChildRoots(string path, string other, bool result) =>
        Assert.Equal(result, CustomLab.Overlaps(path, other));

    [Fact]
    public void DevelopmentBuildCannotConsumeAnUpstreamInstaller()
    {
        var app = Assembly.Load("OpenCfDriveCustom");
        Assert.DoesNotContain(app.GetCustomAttributes<AssemblyMetadataAttribute>(), m => m.Key == "UpdateRepository");
        Assert.StartsWith("OpenCfDriveCustom-0.0.2-", GitHubReleases.InstallerName(new Version(0, 0, 2)));
    }
}
